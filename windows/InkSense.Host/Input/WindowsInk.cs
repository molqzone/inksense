using System.ComponentModel;
using System.Runtime.InteropServices;

namespace InkSense.Host.Input;

internal enum PenPhase { Hover, Down, Move, Up, Leave }
internal enum TouchPhase { Move, Down, Up, Cancel }
internal readonly record struct PenPoint(PenResult Position, int TiltX, int TiltY, byte Flags);
internal readonly record struct Contact(ushort Id, int X, int Y, int Radius, TouchPhase Phase);

internal interface IInputSink : IDisposable
{
    void Pen(PenPhase phase, PenPoint point);
    void Touch(ReadOnlySpan<Contact> contacts);
    void Key(ushort key, bool down);
    void Wheel(int ticks);
}

/// <summary>Win32 pointer devices are created lazily. Preview and tests need no desktop access.</summary>
internal sealed class WindowsInk : IInputSink
{
    private const uint TouchType = 2, PenType = 3;
    private const uint InRange = 2, InContact = 4, Canceled = 0x8000,
        Down = 0x10000, Update = 0x20000, Up = 0x40000;
    private nint _pen, _touch;

    // SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, SM_CXVIRTUALSCREEN and SM_CYVIRTUALSCREEN.
    private static Rect Desktop()
    {
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77);
        return new(x, y, x + GetSystemMetrics(78), y + GetSystemMetrics(79));
    }

    public void Pen(PenPhase phase, PenPoint point)
    {
        var pointer = BuildPen(phase, point, Desktop());
        Inject(ref _pen, PenType, ref pointer, 1);
    }

    internal static Pointer BuildPen(PenPhase phase, PenPoint point, Rect desktop)
    {
        uint flags = phase switch
        {
            PenPhase.Down => Down | InRange | InContact,
            PenPhase.Move => Update | InRange | InContact,
            PenPhase.Up => Up | InRange,
            PenPhase.Hover => Update | InRange,
            PenPhase.Leave => Update,
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
        var p = point.Position;
        var pointer = Pointer.Create(PenType, 1, flags, p.X, p.Y, desktop);
        pointer.Info.Himetric = pointer.Info.RawHimetric = new Point(p.HiX, p.HiY);
        pointer.Extra.Pen = new()
        {
            Flags = (uint)((point.Flags & 1) | ((point.Flags & 2) != 0 ? 6 : 0)),
            Mask = 1 | 4 | 8, // PRESSURE, TILT_X, TILT_Y
            Pressure = (flags & InContact) == 0 ? 0u : (uint)MathF.Round(1024 * p.Pressure),
            TiltX = point.TiltX, TiltY = point.TiltY
        };
        return pointer;
    }

    public void Touch(ReadOnlySpan<Contact> contacts)
    {
        Span<Pointer> pointers = stackalloc Pointer[contacts.Length];
        var desktop = Desktop();
        for (int i = 0; i < contacts.Length; i++)
            pointers[i] = BuildTouch(contacts[i], desktop);
        Inject(ref _touch, TouchType, ref pointers[0], (uint)pointers.Length);
    }

    internal static Pointer BuildTouch(Contact c, Rect desktop)
    {
        uint flags = c.Phase switch
        {
            TouchPhase.Down => Down | InRange | InContact,
            TouchPhase.Move => Update | InRange | InContact,
            TouchPhase.Up => Up,
            TouchPhase.Cancel => Up | Canceled,
            _ => throw new ArgumentOutOfRangeException(nameof(c))
        };
        var p = Pointer.Create(TouchType, c.Id + 1u, flags, c.X, c.Y, desktop);
        var (x, y) = p.Info.Pixel;
        var bounds = new Rect(Math.Max(0, x - c.Radius), Math.Max(0, y - c.Radius),
            Math.Min(desktop.Right - desktop.Left, x + c.Radius),
            Math.Min(desktop.Bottom - desktop.Top, y + c.Radius));
        p.Extra.Touch = new() { Mask = 1, Contact = bounds, RawContact = bounds };
        return p;
    }

    private static void Inject(ref nint device, uint type, ref Pointer pointer, uint count)
    {
        if (device == 0)
        {
            device = CreateSyntheticPointerDevice(type, type == PenType ? 1u : 10u, 3); // FEEDBACK_NONE
            if (device == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        for (var attempt = 0; ; attempt++)
        {
            if (InjectSyntheticPointerInput(device, ref pointer, count)) return;
            var error = Marshal.GetLastWin32Error();
            // History batches can land in the same 0.1 ms timestamp slot (ERROR_NOT_READY).
            if (error != 21 || attempt >= 3)
            {
                DestroySyntheticPointerDevice(device);
                device = 0;
                throw new Win32Exception(error);
            }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks < 1000) Thread.SpinWait(20);
        }
    }

    public void Key(ushort key, bool down)
    {
        uint mouseFlag = key switch
        {
            1 => 2, 2 => 8, 4 => 32, 5 or 6 => 128, _ => 0
        };
        if (mouseFlag != 0)
        {
            Mouse(down ? mouseFlag : mouseFlag << 1, key is 5 or 6 ? key - 4 : 0);
            return;
        }
        bool extended = key is >= 33 and <= 40 or 45 or 46 or 91 or 92 or 111 or 163 or 165;
        var input = new Input { Type = 1 };
        input.Data.Keyboard = new() { Key = key, Flags = (extended ? 1u : 0) | (down ? 0u : 2) };
        Send(ref input);
    }

    public void Wheel(int ticks) => Mouse(0x800, ticks * 120);

    private static void Mouse(uint flags, int data)
    {
        var input = new Input();
        input.Data.Mouse = new() { Flags = flags, Data = data };
        Send(ref input);
    }

    private static void Send(ref Input input)
    {
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法发送快捷键，请检查目标程序权限");
    }

    public void Dispose()
    {
        if (_pen != 0) DestroySyntheticPointerDevice(_pen);
        if (_touch != 0) DestroySyntheticPointerDevice(_touch);
        _pen = _touch = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerInfo
    {
        public uint Type, Id, FrameId, Flags;
        public nint Device, Target;
        public Point Pixel, Himetric, RawPixel, RawHimetric;
        public uint Time, HistoryCount, InputData, KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChange;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PenData
    {
        public uint Flags, Mask, Pressure, Rotation;
        public int TiltX, TiltY;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TouchData
    {
        public uint Flags, Mask;
        public Rect Contact, RawContact;
        public uint Orientation, Pressure;
    }
    [StructLayout(LayoutKind.Explicit)]
    internal struct PointerExtra
    {
        [FieldOffset(0)] public PenData Pen;
        [FieldOffset(0)] public TouchData Touch;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Pointer
    {
        public uint Type;
        public PointerInfo Info;
        public PointerExtra Extra;
        public static Pointer Create(uint type, uint id, uint flags, int x, int y, Rect desktop)
        {
            // ptPixelLocation is relative to the top left of the virtual desktop, not the primary screen.
            Point pixel = new(x - desktop.Left, y - desktop.Top);
            return new()
            {
                Type = type,
                Info = new() { Type = type, Id = id, Flags = flags, Pixel = pixel, RawPixel = pixel }
            };
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X, Y, Data;
        public uint Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Explicit)]
    internal struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [DllImport("user32", SetLastError = true)] private static extern nint CreateSyntheticPointerDevice(
        uint type, uint maxCount, uint feedback);
    [DllImport("user32", SetLastError = true)] private static extern bool InjectSyntheticPointerInput(
        nint device, ref Pointer pointers, uint count);
    [DllImport("user32")] private static extern void DestroySyntheticPointerDevice(nint device);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, ref Input input, int size);
}
