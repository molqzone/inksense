using System.Runtime.InteropServices;

namespace InkSense.Host.Input;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PenResult(int X, int Y, int HiX, int HiY, float Pressure);
internal readonly record struct Surface(int Left, int Top, int Width, int Height, float Dpi)
{
    public int PixelX(float x) => (int)Math.Round(Left + (double)x * (Width - 1), MidpointRounding.AwayFromZero);
    public int PixelY(float y) => (int)Math.Round(Top + (double)y * (Height - 1), MidpointRounding.AwayFromZero);
}

internal sealed class PenPipeline : IDisposable
{
    private nint _handle;
    private float[] _curve = [0, .25f, .5f, .75f, 1];
    private uint _smoothing;
    public bool Native => _handle != 0;

    public PenPipeline(bool native)
    {
        if (!native) return;
        try { _handle = isk_pen_new(); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            // Portable builds of just the host can still use basic pen mapping without smoothing.
        }
    }

    public void Configure(float[] curve, int smoothing)
    {
        float[] values = curve.Length == 3 ? [0, .. curve, 1] : [.. curve];
        if (values.Length != 5 || values[0] != 0 || values[4] != 1 ||
            !values.Zip(values.Skip(1), (a, b) => a <= b).All(ok => ok))
            throw new ArgumentException("压感曲线必须从 0 单调递增至 1", nameof(curve));
        if (smoothing is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(smoothing));
        _smoothing = (uint)smoothing;
        _curve = values;
        Reset();
    }

    public PenResult Map(Surface screen, float x, float y, float pressure, ulong time)
    {
        if (Native)
        {
            if (isk_pen_process(_handle, x, y, pressure, time, _curve[1], _curve[2], _curve[3],
                _smoothing, screen.Left, screen.Top, (uint)screen.Width, (uint)screen.Height,
                screen.Dpi, out var position) != 0) throw new InvalidDataException("压感处理失败");
            return position;
        }
        int i = Math.Min(3, (int)(pressure * 4));
        float mapped = _curve[i] + (_curve[i + 1] - _curve[i]) * (pressure * 4 - i);
        int px = screen.PixelX(x), py = screen.PixelY(y);
        return new(px, py, (int)MathF.Round(px * 2540f / screen.Dpi),
            (int)MathF.Round(py * 2540f / screen.Dpi), mapped);
    }

    public void Reset()
    {
        if (Native) isk_pen_reset(_handle);
    }

    public void Dispose()
    {
        if (Native) isk_pen_free(_handle);
        _handle = 0;
    }

    private const string Library = "inksense_core";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint isk_pen_new();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isk_pen_free(nint pen);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isk_pen_reset(nint pen);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int isk_pen_process(nint pen, float x, float y, float pressure, ulong timestampUs,
        float y25, float y50, float y75, uint smoothing, int left, int top, uint width, uint height,
        float dpi, out PenResult result);
}
