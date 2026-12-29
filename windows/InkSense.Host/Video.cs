using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using InkSense.Host.Wire;
using static System.Buffers.Binary.BinaryPrimitives;

namespace InkSense.Host;

internal record CapturePlan(MonitorInfo Monitor, ushort Fps, uint Bitrate, bool Still, bool Extended)
{
    public byte[] Display(byte codec, bool hdr)
    {
        var d = new byte[12];
        d[0] = (byte)(Extended ? 1 : 0);
        d[1] = (byte)(Monitor.Width < Monitor.Height ? 1 : 0);
        d[2] = codec;
        d[3] = (byte)((hdr ? 1 : 0) | (Still ? 2 : 0));
        WriteUInt16LittleEndian(d.AsSpan(4), checked((ushort)Monitor.Width));
        WriteUInt16LittleEndian(d.AsSpan(6), checked((ushort)Monitor.Height));
        WriteUInt16LittleEndian(d.AsSpan(8), codec == 0 ? (ushort)5 : Fps);
        WriteUInt16LittleEndian(d.AsSpan(10), (ushort)Monitor.DpiPercent);
        return d;
    }
}

internal sealed class Video(Session session, uint caps, Action<byte[]> send,
    Action<CapturePlan, byte, bool> report, Action<string> log)
{
    private const string Core = "inksense_core";
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint isk_video_open(int x, int y, uint width, uint height, uint fps,
        uint bitrate, uint codec, out uint hdr);
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    private static extern int isk_video_next(nint handle, uint idr, [Out] byte[] buffer, uint size, out uint flags);
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    private static extern void isk_video_close(nint handle);
    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    private static extern int isk_video_error();

    private int _idr, _still;
    private uint _frame;
    public long Bytes, Frames;
    public void Request(byte mode)
    {
        if (mode == 1) Interlocked.Exchange(ref _idr, 1);
        if (mode == 3) Interlocked.Exchange(ref _still, 1);
    }

    // All native operations for one stream stay on a dedicated MTA thread.
    public void Run(Func<CapturePlan> current, CancellationToken ct)
    {
        var data = new byte[16 * 1024 * 1024];
        while (!ct.IsCancellationRequested)
        {
            var plan = current();
            bool Changed() => ct.IsCancellationRequested || !ReferenceEquals(plan, current());
            foreach (byte codec in new byte[] { 2, 1 })
            {
                if (Changed()) break;
                if ((caps & (codec == 2 ? 1u : 2u)) == 0) continue;
                try { Native(plan, codec, data, Changed, ct); }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    log("原生视频模块不可用，切换到兼容画面");
                    break;
                }
            }
            if (Changed()) continue;
            report(plan, 0, false);
            log("硬件编码不可用，使用低帧率 PNG 画面");
            while (!Changed())
            {
                long start = Environment.TickCount64;
                var png = Snapshot(plan.Monitor);
                if (!Changed()) Transmit(plan, 10, 2, png, ct);
                ct.WaitHandle.WaitOne((int)Math.Max(1, 200 - (Environment.TickCount64 - start)));
            }
        }
    }

    private void Native(CapturePlan plan, byte codec, byte[] data, Func<bool> changed, CancellationToken ct)
    {
        var m = plan.Monitor;
        var handle = isk_video_open(m.Left, m.Top, (uint)m.Width, (uint)m.Height, plan.Fps, plan.Bitrate, codec, out uint hdr);
        if (handle == 0)
        {
            log($"硬编 {codec} 初始化失败 · 0x{isk_video_error():X8}");
            return;
        }
        try
        {
            bool gotFrame = false, refined = false;
            long last = Environment.TickCount64;
            while (!changed())
            {
                int n = isk_video_next(handle, (uint)Interlocked.Exchange(ref _idr, 0), data, (uint)data.Length, out uint flags);
                if (n < 0 || (!gotFrame && Environment.TickCount64 - last > 3000))
                {
                    log($"硬编 {codec} 无输出 · 0x{isk_video_error():X8}");
                    return;
                }
                if (changed()) return;
                if (n > 0)
                {
                    if (!gotFrame) report(plan, codec, hdr != 0);
                    gotFrame = true;
                    Transmit(plan, codec, (byte)flags, data.AsSpan(0, n), ct);
                    last = Environment.TickCount64;
                    refined = false;
                    continue;
                }
                if (gotFrame && plan.Still && hdr == 0 &&
                    ((!refined && Environment.TickCount64 - last >= 200) || Interlocked.Exchange(ref _still, 0) == 1))
                {
                    var png = Snapshot(m);
                    if (!changed()) Transmit(plan, 10, 2, png, ct);
                    refined = true;
                }
                Thread.Sleep(1);
            }
        }
        finally { isk_video_close(handle); }
    }

    private static byte[] Snapshot(MonitorInfo m)
    {
        using var bitmap = new Bitmap(m.Width, m.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bitmap))
            g.CopyFromScreen(m.Left, m.Top, 0, 0, bitmap.Size);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    internal void Transmit(CapturePlan plan, byte codec, byte flags, ReadOnlySpan<byte> data, CancellationToken ct)
    {
        int size = session.Wireless ? 1130 : Iskp.MaxPayload - 20;
        ushort count = checked((ushort)((data.Length + size - 1) / size));
        var buffer = new byte[size + 20];
        var b = buffer.AsSpan();
        WriteUInt32LittleEndian(b, ++_frame);
        WriteUInt16LittleEndian(b[6..], count);
        b[8] = codec;
        b[9] = flags;
        WriteUInt16LittleEndian(b[10..], (ushort)plan.Monitor.Width);
        WriteUInt16LittleEndian(b[12..], (ushort)plan.Monitor.Height);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var part = data[..Math.Min(data.Length, size)];
            WriteUInt16LittleEndian(b[4..], (ushort)i);
            part.CopyTo(b[20..]);
            var packet = Iskp.Encode(session.Make(Message.Video, buffer.AsMemory(0, 20 + part.Length)));
            send(packet);
            Interlocked.Add(ref Bytes, packet.Length);
            data = data[part.Length..];
            // Yield between UDP bursts without imposing the system timer quantum on every 18 KB.
            if (session.Wireless && (i & 15) == 15) Thread.Yield();
        }
        Interlocked.Increment(ref Frames);
    }
}
