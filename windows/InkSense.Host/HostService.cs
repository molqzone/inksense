using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using InkSense.Host.Input;
using InkSense.Host.Wire;
using static System.Buffers.Binary.BinaryPrimitives;

namespace InkSense.Host;

internal sealed class HostService : IDisposable
{
    private sealed class Connection(Session link, Frame hello, TcpClient? tcp, IPEndPoint? remote, uint caps)
    {
        public readonly Session Link = link;
        public readonly Frame Hello = hello;
        public readonly TcpClient? Tcp = tcp;
        public readonly IPEndPoint? Remote = remote;
        public readonly uint Caps = caps;
        public readonly CancellationTokenSource Stop = new();
        public TcpClient? Media;
        public Video? Stream;
        public byte Codec = (byte)((caps & 1) != 0 ? 2 : (caps & 2) != 0 ? 1 : 0);
        public bool Hdr;
        public int Rtt;
        public long Samples;
        public readonly long Started = Environment.TickCount64;
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _quit = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly TcpListener _control = new(IPAddress.Loopback, 19527);
    private readonly TcpListener _media = new(IPAddress.Loopback, 19528);
    private readonly Displays _displays = new();
    private readonly Pairing _pair;
    private readonly InputEngine _input;
    private UdpClient? _udp, _video;
    private Connection? _active;
    private volatile CapturePlan _plan;
    public bool ResumeVirtual { get; set; }
    private long _bad;
    private long _nextPing;
    private CancellationTokenSource? _wifi;
    public string AdbStatus { get; private set; } = "查找 ADB";
    public string? DisplayError { get; private set; }
    public bool Wifi { get { lock (_gate) return _wifi != null; } }
    public string? Code { get { lock (_gate) return _pair.Code; } }
    public CapturePlan Plan => _plan;
    public string Logs => string.Join(Environment.NewLine, _log);
    public string? Device { get; private set; }
    public bool Wireless { get { lock (_gate) return _active?.Remote != null; } }

    public HostService(InputEngine input, CapturePlan plan, string settingsPath)
    {
        _input = input;
        _pair = new(Path.Combine(settingsPath, "paired-device"));
        _plan = plan;
        SetPlan(plan);
        input.Profiles.Changed += SyncProfile;
        input.Error += Log;
        if (input.Profiles.StartupError is { } error) Log(error);
    }

    public void Start(bool adb = true)
    {
        _control.Start();
        _media.Start();
        Run(() => Accept(_control, Control));
        Run(() => Accept(_media, Media));
        Run(Timer);
        if (adb) Run(() => Discovery.Adb(text => AdbStatus = text, _quit.Token));
    }

    public void Log(string text)
    {
        _log.Enqueue($"{DateTime.Now:HH:mm:ss}  {text}");
        while (_log.Count > 60) _log.TryDequeue(out _);
    }

    public (long Bytes, long Frames, long Samples, int Rtt, string Details) Stats()
    {
        lock (_gate)
        {
            var c = _active;
            var codec = c?.Codec switch { 1 => "H.264", 2 => "HEVC", 0 => "PNG", _ => "—" };
            return (c?.Stream?.Bytes ?? 0, c?.Stream?.Frames ?? 0, c?.Samples ?? 0, c?.Rtt ?? 0,
                $"{codec}{(c?.Hdr == true ? " · HDR → SDR" : "")}   重传 {c?.Link.Retries ?? 0}   未确认 {c?.Link.Unconfirmed ?? 0}   坏帧 {_bad}");
        }
    }

    public void SetPlan(CapturePlan plan)
    {
        lock (_gate)
        {
            _input.ReleaseAll();
            if (_plan.Extended && (!plan.Extended || _plan.Monitor.Name != plan.Monitor.Name))
                _displays.Restore();
            var m = plan.Monitor;
            _input.SetDisplay(m.Left, m.Top, m.Width, m.Height, m.DpiPercent * .96f);
            _plan = plan;
            if (!ResumeVirtual || plan.Extended) DisplayError = null;
            if (_active is { } c) State(c);
        }
    }

    public void Display(byte request, byte value)
    {
        lock (_gate)
        {
            var p = _plan;
            if (request == 3) SetPlan(p with { Still = value == 1 });
            else if (request == 2)
            {
                MonitorInfo m;
                try
                {
                    m = value == 1 ? _displays.ActivateVirtual(p.Fps)
                        : Displays.List().FirstOrDefault(d => !d.IsVirtual)
                            ?? throw new InvalidOperationException("未找到可镜像的物理显示器");
                }
                catch
                {
                    if (!p.Extended) _displays.Restore();
                    throw;
                }
                ResumeVirtual = value == 1;
                SetPlan(p with { Monitor = m, Extended = value == 1 });
            }
            else
            {
                if (!p.Extended) throw new InvalidOperationException("横竖屏切换仅适用于虚拟副屏");
                _input.ReleaseAll();
                SetPlan(p with { Monitor = _displays.Rotate(p.Monitor, value == 1) });
            }
        }
    }

    public void EnableWifi(bool enable, bool loopbackOnly = false)
    {
        lock (_gate)
        {
            if (enable == (_wifi != null)) return;
            if (!enable)
            {
                if (_active?.Remote != null) Disconnect(2);
                _wifi?.Cancel();
                _wifi = null;
                _udp?.Dispose();
                _video?.Dispose();
                _udp = _video = null;
                return;
            }
            var address = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
            var udp = new UdpClient(new IPEndPoint(address, 19527));
            try { _video = new UdpClient(new IPEndPoint(address, 19528)); }
            catch { udp.Dispose(); throw; }
            _udp = udp;
            _wifi = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
            var ct = _wifi.Token;
            Run(() => ReceiveWifi(udp, ct));
            if (!loopbackOnly) Run(() => Discovery.Broadcast(ct));
        }
    }

    public void GenerateCode() { lock (_gate) _pair.Generate(); }
    public void Forget() { lock (_gate) { if (Wireless) Disconnect(2); _pair.Revoke(); } }

    private void Run(Func<Task> work) => _ = Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { if (!_quit.IsCancellationRequested) Log(e.Message); }
    });

    private async Task Accept(TcpListener listener, Func<TcpClient, Task> handle)
    {
        while (!_quit.IsCancellationRequested)
        {
            var tcp = await listener.AcceptTcpClientAsync(_quit.Token);
            tcp.NoDelay = true;
            tcp.SendTimeout = 1000;
            Run(() => handle(tcp));
        }
    }

    private async Task Control(TcpClient client)
    {
        using var tcp = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        timeout.CancelAfter(3000);
        var stream = tcp.GetStream();
        var hello = await Iskp.ReadAsync(stream, timeout.Token);
        Connection? c = null;
        try
        {
            lock (_gate)
            {
                c = Handshake(hello, tcp, null, bytes => stream.Write(bytes));
                if (c == null) return;
            }
            while (!_quit.IsCancellationRequested)
            {
                var f = await Iskp.ReadAsync(stream, _quit.Token);
                lock (_gate)
                {
                    if (_active != c) return;
                    Receive(c, f);
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (InvalidDataException) { Interlocked.Increment(ref _bad); }
        finally { lock (_gate) if (c != null && c == _active) Disconnect(); }
    }

    private async Task Media(TcpClient tcp)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
            timeout.CancelAfter(3000);
            var id = new byte[4];
            var stream = tcp.GetStream();
            await stream.ReadExactlyAsync(id, timeout.Token);
            lock (_gate)
            {
                if (_active is not { Tcp: not null, Media: null } c || c.Link.Id != ReadUInt32LittleEndian(id))
                {
                    tcp.Dispose();
                    return;
                }
                c.Media = tcp;
                StartVideo(c, bytes => stream.Write(bytes));
            }
        }
        catch { tcp.Dispose(); throw; }
    }

    private async Task ReceiveWifi(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var packet = await socket.ReceiveAsync(ct);
                if (!Iskp.TryDecode(packet.Buffer, out var f)) { Interlocked.Increment(ref _bad); continue; }
                lock (_gate)
                {
                    if (_udp != socket) return;
                    if (f.Type == Message.Hello)
                        Handshake(f, null, packet.RemoteEndPoint, b => socket.Send(b, packet.RemoteEndPoint));
                    else if (_active is { } c && c.Remote?.Equals(packet.RemoteEndPoint) == true && f.Session == c.Link.Id)
                    {
                        if (c.Stream == null && f.Type == Message.Ping)
                        {
                            var video = _video!;
                            StartVideo(c, b => video.Send(b, c.Remote));
                        }
                        if (c == _active) Receive(c, f);
                    }
                }
            }
            catch (SocketException) when (!ct.IsCancellationRequested) { await Task.Delay(50, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(e.Message); }
        }
    }

    private Connection? Handshake(Frame f, TcpClient? tcp, IPEndPoint? remote, Action<byte[]> send)
    {
        if (f.Type != Message.Hello || f.Session != 0 || f.Seq == 0 || _quit.IsCancellationRequested) return null;
        var p = f.Payload.Span;
        if (remote != null && _active is { } existing && remote.Equals(existing.Remote) &&
            f.Timestamp == existing.Hello.Timestamp && p.SequenceEqual(existing.Hello.Payload.Span))
        {
            Welcome(existing, 0);
            return existing;
        }
        uint id;
        do { id = ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4)); } while (id == 0);
        var status = _active != null ? (byte)3 : remote == null ? (byte)0 :
            _pair.Authorize(ReadUInt64LittleEndian(p[10..]), id);
        var link = new Session(status == 0 ? id : 0, remote != null, send);
        var c = new Connection(link, f, tcp, remote, ReadUInt32LittleEndian(p[6..]));
        Welcome(c, status);
        if (status != 0) return null;
        _active = c;
        Device = p[18] == 0 ? "平板" : Encoding.UTF8.GetString(p[19..]);
        Log(remote == null ? "USB 会话已建立" : "Wi-Fi 会话已建立");
        return c;
    }

    private void Welcome(Connection c, byte status)
    {
        var b = new byte[24];
        b[0] = status;
        b[1] = c.Codec;
        b[2] = (byte)(_plan.Extended ? 1 : 0);
        WriteUInt32LittleEndian(b.AsSpan(4), c.Link.Id);
        _plan.Display(c.Codec, false).AsSpan(4, 6).CopyTo(b.AsSpan(8));
        WriteUInt16LittleEndian(b.AsSpan(14), 19528);
        WriteUInt32LittleEndian(b.AsSpan(16), (uint)(_plan.Extended ? 15 : 13));
        WriteUInt32LittleEndian(b.AsSpan(20), InputEngine.WatchdogMs);
        c.Link.Send(Message.HelloAck, b);
        if (status != 0) return;
        if (c.Hello.Reliable) c.Link.Acknowledge(c.Hello.Seq);
        c.Link.Send(Message.Profile, _input.Profiles.EncodeCurrent(), true);
        State(c);
    }

    private void State(Connection c) => c.Link.Send(Message.DisplayState, _plan.Display(c.Codec, c.Hdr), true);

    private void SyncProfile()
    {
        lock (_gate)
        {
            try { _active?.Link.Send(Message.Profile, _input.Profiles.EncodeCurrent(), true); }
            catch (Exception e) { Log(e.Message); Disconnect(); }
        }
    }

    private void Receive(Connection c, Frame f)
    {
        if (!c.Link.Receive(f)) return;
        var p = f.Payload.Span;
        switch (f.Type)
        {
            case Message.Pong:
                c.Rtt = (int)Math.Min(9999, (Session.Micros - ReadUInt64LittleEndian(p)) / 1000);
                break;
            case Message.Bye:
                Disconnect();
                break;
            case Message.Feedback:
                c.Stream?.Request(p[0]);
                break;
            case Message.DisplayRequest:
                try { Display(p[0], p[1]); }
                catch (Exception e) { Log(e.Message); State(c); }
                break;
            case Message.Pen or Message.Key or Message.Touch:
                if (f.Type == Message.Pen) c.Samples += p[0];
                _input.Handle((byte)f.Type, p, f.Timestamp);
                break;
        }
    }

    private void StartVideo(Connection c, Action<byte[]> send)
    {
        if (ResumeVirtual && !_plan.Extended)
        {
            try { Display(2, 1); }
            catch (InvalidOperationException e)
            {
                // Never silently switch to sharing the primary display.
                Log(e.Message);
                DisplayError = "副屏不可用 · 请检查驱动或手动选择镜像";
                Disconnect(3);
                return;
            }
        }
        c.Stream = new Video(c.Link, c.Caps, send, (plan, codec, hdr) =>
        {
            lock (_gate)
            {
                if (c != _active || plan != _plan) return;
                c.Codec = codec;
                c.Hdr = hdr;
                State(c);
            }
        }, Log);
        var worker = new Thread(() =>
        {
            try { c.Stream.Run(() => _plan, c.Stop.Token); }
            catch (Exception e) { if (!c.Stop.IsCancellationRequested) Log($"视频通道 · {e.Message}"); }
            finally { lock (_gate) if (_active == c) Disconnect(3); }
        }) { Name = "InkSense.Video", IsBackground = true };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    private async Task Timer()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        while (await timer.WaitForNextTickAsync(_quit.Token))
        {
            lock (_gate)
            {
                if (_active is not { } c) continue;
                long now = Environment.TickCount64;
                if (now - c.Link.LastSeen > 3000 || (c.Stream == null && now - c.Started > 5000))
                {
                    Disconnect(3);
                    continue;
                }
                try
                {
                    if (c.Link.Wireless) c.Link.Tick(now);
                    if (now >= _nextPing)
                    {
                        _nextPing = now + 1000;
                        c.Link.Send(Message.Ping, BitConverter.GetBytes(Session.Micros));
                    }
                }
                catch (Exception e) { Log(e.Message); Disconnect(); }
            }
        }
    }

    public void Disconnect(byte? reason = null)
    {
        lock (_gate)
        {
            if (_active is not { } c) return;
            _active = null;
            Device = null;
            _input.ReleaseAll();
            c.Stop.Cancel();
            if (reason.HasValue)
            {
                try { c.Link.Send(Message.Bye, new byte[] { reason.Value }, true); }
                catch (Exception e) { Log(e.Message); }
            }
            c.Tcp?.Dispose();
            c.Media?.Dispose();
            Log("会话已断开");
            if (_plan.Extended)
            {
                try
                {
                    _displays.Restore();
                    if (_displays.OwnsVirtual) Log("Windows 未能停用临时副屏，请检查显示设置");
                    var screens = Displays.List();
                    var m = screens.FirstOrDefault(d => d.IsVirtual && d.Name == _plan.Monitor.Name)
                        ?? screens.FirstOrDefault();
                    if (m != null) SetPlan(_plan with { Monitor = m, Extended = m.IsVirtual });
                }
                catch (Exception e) { Log(e.Message); }
            }
        }
    }

    public void Dispose()
    {
        _input.Profiles.Changed -= SyncProfile;
        _input.Error -= Log;
        _quit.Cancel();
        Disconnect(2);
        EnableWifi(false);
        _control.Stop();
        _media.Stop();
        _displays.Dispose();
    }
}
