using System.Runtime.InteropServices;

namespace InkSense.Host;

public sealed record MonitorInfo(string Name, int Left, int Top, int Width, int Height,
    int DpiPercent, bool IsVirtual);

/// <summary>Only make temporary changes to confirmed VDD outputs. Preserve user-owned displays.</summary>
public sealed class Displays : IDisposable
{
    private const uint Attached = 1, Primary = 4, MirroringDriver = 8;
    private const uint TestOnly = 2;
    private const uint Position = 0x20, Orientation = 0x80, Width = 0x80000, Height = 0x100000;
    private const uint Bits = 0x40000, Frequency = 0x400000;
    internal sealed record Output(MonitorInfo Info, string Key, bool Primary, Mode Mode);
    // No Before value means that we attached a previously inactive output.
    private sealed record Change(Output? Before, Output Applied);
    private readonly object _gate = new();
    private Change? _change;
    public bool OwnsVirtual { get { lock (_gate) return _change is { Before: null }; } }

    internal static bool KnownDriver(string description, string id) =>
        description.Equals("Virtual Display Driver", StringComparison.OrdinalIgnoreCase) ||
        id.Split('\\').Contains("MttVDD", StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<Adapter> Adapters()
    {
        var adapter = new Adapter { Size = Marshal.SizeOf<Adapter>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref adapter, 0); i++)
            if ((adapter.Flags & MirroringDriver) == 0) yield return adapter;
    }

    private static IEnumerable<Output> Active()
    {
        foreach (var adapter in Adapters())
        {
            if ((adapter.Flags & Attached) == 0) continue;
            var mode = new Mode { Size = (ushort)Marshal.SizeOf<Mode>() };
            if (!EnumDisplaySettings(adapter.Name, -1, ref mode) || mode.Width <= 0 || mode.Height <= 0)
                continue;
            var center = new Point(mode.X + mode.Width / 2, mode.Y + mode.Height / 2);
            var monitor = MonitorFromPoint(center, 0);
            var scale = monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0
                ? (int)Math.Round(dpi * 100.0 / 96) : 100;
            var info = new MonitorInfo(adapter.Name, mode.X, mode.Y, mode.Width, mode.Height, scale,
                KnownDriver(adapter.Description, adapter.Id));
            yield return new(info, adapter.Key, (adapter.Flags & Primary) != 0, mode);
        }
    }

    public static MonitorInfo[] List() => Active().OrderByDescending(d => d.Primary).Select(d => d.Info).ToArray();

    private static IEnumerable<Mode> Advertised(string name)
    {
        for (int i = 0; ; i++)
        {
            var mode = new Mode { Size = (ushort)Marshal.SizeOf<Mode>() };
            if (!EnumDisplaySettings(name, i, ref mode)) yield break;
            yield return mode;
        }
    }

    internal static IEnumerable<Mode> CandidateModes(IEnumerable<Mode> modes, MonitorInfo[] desktop, ushort fps)
    {
        // Touch the outermost edge without overlapping any existing display, even on a staggered desktop.
        var edge = desktop.MaxBy(d => (long)d.Left + d.Width);
        if (edge == null || edge.Height <= 0 || edge.Width <= 0) yield break;
        long x = (long)edge.Left + edge.Width;
        var candidates = modes.Where(m => m.Orientation == 0 && m.BitsPerPixel == 32 &&
            (m.DisplayFlags & 2) == 0 && m.Hertz is >= 60 and <= 144 &&
            (m.Width, m.Height) is (2100, 1380) or (2800, 1840));
        foreach (var advertised in candidates.OrderBy(m => Math.Abs(m.Hertz - fps)).ThenBy(m => m.Width))
        {
            // Pointer/window coordinates must fit Windows' signed 16-bit virtual desktop bounds.
            if (x < short.MinValue || x + advertised.Width > short.MaxValue || edge.Top < short.MinValue ||
                (long)edge.Top + advertised.Height > short.MaxValue) continue;
            var next = advertised;
            next.X = (int)x;
            next.Y = edge.Top;
            yield return next;
        }
    }

    internal static bool InactiveVirtual(Adapter a) => (a.Flags & (Attached | Primary | MirroringDriver)) == 0 &&
        !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.Key) && KnownDriver(a.Description, a.Id);

    public MonitorInfo ActivateVirtual(ushort fps)
    {
        lock (_gate)
        {
            var active = Active().OrderBy(d => d.Primary).ToArray();
            if (active.FirstOrDefault(d => d.Info.IsVirtual) is { } existing) return existing.Info;
            if (!active.Any(d => d.Primary))
                throw new InvalidOperationException("请先连接并启用 Windows 主显示器");

            var adapters = Adapters().Where(InactiveVirtual).ToArray();
            if (adapters.Length == 0)
                throw new InvalidOperationException("未找到可用的 Virtual Display Driver，请安装驱动或在 Windows 中启用扩展屏");
            var desktop = active.Select(d => d.Info).ToArray();
            foreach (var adapter in adapters)
            foreach (var next in CandidateModes(Advertised(adapter.Name), desktop, fps))
            {
                // Check again after enumerating modes. A hot-plug can reassign a GDI display name.
                if (!Adapters().Any(a => InactiveVirtual(a) && a.Name == adapter.Name && a.Key == adapter.Key))
                    throw new InvalidOperationException("显示器列表已变化，请刷新后重试");
                if (!Apply(adapter.Name, next, Position | Orientation | Width | Height | Bits | Frequency))
                    continue;
                var expected = new MonitorInfo(adapter.Name, next.X, next.Y, next.Width, next.Height, 100, true);
                _change = new(null, new(expected, adapter.Key, false, next));
                var actual = Active().FirstOrDefault(d => !d.Primary && d.Info.IsVirtual &&
                    d.Info.Name == adapter.Name && d.Key == adapter.Key);
                if (actual == null) throw new InvalidOperationException("无法确认扩展屏状态，请在 Windows 显示设置中检查");
                _change = new(null, actual);
                if (actual.Mode.SameLayout(next)) return actual.Info;
                Restore();
                throw new InvalidOperationException("驱动未应用所选分辨率或排列，请检查 Windows 显示设置");
            }
            throw new InvalidOperationException("请在 VDD 中启用 2100×1380 或 2800×1840（60–144 Hz）并检查屏幕排列");
        }
    }

    internal static bool CanRestore(Output current, Output applied) =>
        current.Info.IsVirtual && !current.Primary && current.Info.Name == applied.Info.Name &&
        current.Key == applied.Key && current.Mode.SameLayout(applied.Mode) &&
        current.Mode.Hertz == applied.Mode.Hertz && current.Mode.BitsPerPixel == applied.Mode.BitsPerPixel &&
        current.Mode.DisplayFlags == applied.Mode.DisplayFlags;

    public MonitorInfo Rotate(MonitorInfo display, bool portrait)
    {
        lock (_gate)
        {
            if (!display.IsVirtual) throw new InvalidOperationException("仅支持旋转虚拟扩展屏");
            if (_change != null && _change.Applied.Info.Name != display.Name)
            {
                Restore();
                if (_change != null) throw new InvalidOperationException("请先在 Windows 中检查上一个扩展屏的状态");
            }
            var active = Active().ToArray();
            var target = active.FirstOrDefault(d => d.Info.Name == display.Name && d.Info.IsVirtual)
                ?? throw new InvalidOperationException("未找到已启用的 Virtual Display Driver 扩展屏");
            if (target.Primary) throw new InvalidOperationException("请先将物理屏设为 Windows 主屏幕");
            if ((target.Info.Height > target.Info.Width) == portrait) return target.Info;

            var next = Rotated(target.Mode, active.Where(d => d != target).Select(d => d.Info));
            if (!Apply(display.Name, next))
                throw new InvalidOperationException("驱动未接受旋转，请检查扩展屏支持的分辨率与排列");

            var before = _change != null && CanRestore(target, _change.Applied) ? _change.Before : target;
            var updated = Active().FirstOrDefault(d => d.Info.Name == display.Name && d.Info.IsVirtual &&
                d.Key == target.Key);
            _change = new(before, updated ?? target with { Mode = next });
            if (updated != null && (updated.Info.Height > updated.Info.Width) == portrait)
                return updated.Info;
            Restore();
            throw new InvalidOperationException("扩展屏方向未更新，请刷新显示器列表");
        }
    }

    internal static Mode Rotated(Mode mode, IEnumerable<MonitorInfo> others)
    {
        // Keep the shared edge fixed for a display on the left or above another screen.
        int x = mode.X, y = mode.Y;
        foreach (var other in others)
        {
            if (mode.X + mode.Width == other.Left && mode.Y < other.Top + other.Height &&
                mode.Y + mode.Height > other.Top) x = other.Left - mode.Height;
            if (mode.Y + mode.Height == other.Top && mode.X < other.Left + other.Width &&
                mode.X + mode.Width > other.Left) y = other.Top - mode.Width;
        }
        mode.X = x;
        mode.Y = y;
        mode.Orientation ^= 1;
        (mode.Width, mode.Height) = (mode.Height, mode.Width);
        return mode;
    }

    private static bool Apply(string name, Mode mode, uint fields = Position | Orientation | Width | Height)
    {
        mode.Fields = fields;
        // CDS_TEST followed by a dynamic change, without CDS_UPDATEREGISTRY.
        return ChangeDisplaySettingsEx(name, ref mode, 0, TestOnly, 0) == 0 &&
               ChangeDisplaySettingsEx(name, ref mode, 0, 0, 0) == 0;
    }

    public void Restore()
    {
        lock (_gate)
        {
            if (_change is not { } change) return;
            // The device path can be reassigned after hot-plug. Respect subsequent user changes.
            var active = Active().ToArray();
            var current = active.FirstOrDefault(d => CanRestore(d, change.Applied));
            if (current == null)
            {
                // A mode read can fail transiently during WM_DISPLAYCHANGE. Keep an outstanding
                // restore only for a still-attached adapter that could not be enumerated yet.
                var last = change.Applied;
                if (active.Any(d => d.Info.Name == last.Info.Name) || !Adapters().Any(a =>
                    a.Name == last.Info.Name && a.Key == last.Key && (a.Flags & (Attached | Primary)) == Attached &&
                    KnownDriver(a.Description, a.Id))) _change = null;
                return;
            }
            if (change.Before is { } before)
            {
                if (Apply(current.Info.Name, before.Mode)) _change = null;
            }
            else if (active.Any(d => d.Primary && !d.Info.IsVirtual))
            {
                var detach = new Mode { Size = (ushort)Marshal.SizeOf<Mode>() };
                if (Apply(current.Info.Name, detach, Position | Width | Height)) _change = null;
            }
        }
    }

    public void Dispose() => Restore();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Adapter
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    // DEVMODEW with its display union. Retain the fields supplied by EnumDisplaySettingsW.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    internal struct Mode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(76)] public int X;
        [FieldOffset(80)] public int Y;
        [FieldOffset(84)] public uint Orientation;
        [FieldOffset(168)] public int BitsPerPixel;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
        [FieldOffset(180)] public uint DisplayFlags;
        [FieldOffset(184)] public int Hertz;
        public readonly bool SameLayout(Mode m) => X == m.X && Y == m.Y && Orientation == m.Orientation &&
            Width == m.Width && Height == m.Height;
    }
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(
        string? name, uint index, ref Adapter adapter, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(
        string name, int mode, ref Mode settings);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsEx(
        string name, ref Mode settings, nint hwnd, uint flags, nint param);
    [DllImport("user32")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int kind,
        out uint dpiX, out uint dpiY);
}
