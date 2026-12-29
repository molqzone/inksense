using static System.Buffers.Binary.BinaryPrimitives;

namespace InkSense.Host.Input;

public readonly record struct PreviewPoint(float X, float Y, float Pressure, int TiltX, int TiltY, bool Contact);

/// <summary>Serializes the input stream, profile changes, display changes and the independent safety timer.</summary>
public sealed class InputEngine : IDisposable
{
    public const int WatchdogMs = 800;
    private readonly object _gate = new();
    private readonly IInputSink _sink;
    private readonly ShortcutEngine _keys;
    private readonly PenPipeline _pen;
    private readonly Dictionary<ushort, Contact> _contacts = [];
    private readonly Timer? _timer;
    private readonly Func<long> _millis;
    private Surface _screen;
    private PenPoint _last;
    private long _lastInput, _blockTouchUntil;
    private bool _paused, _preview, _disposed;
    private PenPhase _phase = PenPhase.Leave;
    private bool Contact => _phase is PenPhase.Down or PenPhase.Move;
    private bool InRange => _phase != PenPhase.Leave;

    public InputEngine() : this(new WindowsInk(), new ProfileRouter(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InkSense", "profiles.json"),
        follow: true), () => Environment.TickCount64, true) { }

    internal InputEngine(IInputSink sink, ProfileRouter profiles, Func<long> millis, bool live = false)
    {
        _sink = sink;
        _millis = millis;
        _keys = new(sink);
        _pen = new(live);
        Profiles = profiles;
        Profiles.Changed += ProfileChanged;
        if (live) _timer = new(_ => CheckWatchdog(), null, 40, 40);
    }

    public ProfileRouter Profiles { get; }
    public bool NativePen => _pen.Native;
    public event Action<PreviewPoint>? Sampled;
    public event Action<string>? Error;
    public bool Paused
    {
        get { lock (_gate) return _paused; }
        set { lock (_gate) { if (_paused != value) { ReleaseAll(); _paused = value; } } }
    }

    public bool Preview
    {
        get { lock (_gate) return _preview; }
        set { lock (_gate) { if (_preview != value) { ReleaseAll(); _preview = value; } } }
    }

    public string State
    {
        get
        {
            lock (_gate)
                return _preview ? "安全试笔" : _paused ? "已暂停" : Contact ? "落笔" :
                    InRange ? "悬停" : _contacts.Count != 0 ? $"触控 × {_contacts.Count}" :
                    _keys.Active ? "按住" : "空闲";
        }
    }

    public void SetDisplay(int x, int y, int width, int height, float dpi = 96)
    {
        if (width <= 0 || height <= 0 || !float.IsFinite(dpi) || dpi <= 0)
            throw new ArgumentException("显示器尺寸或 DPI 无效");
        lock (_gate)
        {
            var target = new Surface(x, y, width, height, dpi);
            if (_screen == target) return;
            ReleaseAll();
            _screen = target;
        }
    }

    public void ConfigurePen(float[] pressureCurve, int smoothing)
    {
        lock (_gate) _pen.Configure(pressureCurve, smoothing);
    }

    /// <summary>Call only for accepted, validated ISKP input payloads after session and sequence checks.</summary>
    public void Handle(byte type, ReadOnlySpan<byte> payload, ulong timestampUs)
    {
        lock (_gate)
        {
            if (_disposed || _screen.Width == 0 || _paused && !_preview || _preview && type != 10) return;
            var now = _millis();
            try
            {
                switch (type)
                {
                    case 10:
                        PenBatch(payload, timestampUs, now);
                        break;
                    case 11:
                        if (Contact || _phase == PenPhase.Hover || now < _blockTouchUntil ||
                            Profiles.Current.TouchPolicy != 0) return;
                        // Styluses without hover support can send UP without a subsequent LEAVE.
                        if (_phase == PenPhase.Up) EndPen();
                        TouchFrame(payload);
                        break;
                    case 12:
                        _keys.Execute(Profiles.Current, ReadUInt16LittleEndian(payload),
                            payload[2], payload[3], ReadInt32LittleEndian(payload[4..]));
                        break;
                    default:
                        return; // Heartbeats must never revive a stuck input.
                }
                _lastInput = now;
            }
            catch (Exception e)
            {
                ReleaseAll();
                Report(e);
            }
        }
    }

    private static int Angle(ReadOnlySpan<byte> radians) =>
        Math.Clamp((int)MathF.Round(ReadSingleLittleEndian(radians) * 180 / MathF.PI), -90, 90);

    private void PenBatch(ReadOnlySpan<byte> payload, ulong timestampUs, long now)
    {
        int count = ReadUInt16LittleEndian(payload);
        byte action = payload[2], flags = payload[3];
        if (!_preview && (flags & 4) != 0) _keys.Execute(Profiles.Current, 15, 3);
        if (action == 4)
        {
            EndPen();
            _blockTouchUntil = now + 150;
            return;
        }
        if (action is 0 or 2 && !Contact) return; // Lost or late MOVE cannot start a stroke.
        CancelTouches();
        if (action == 1)
        {
            if (Contact) EndPen();
            _pen.Reset();
        }
        if (action == 3 && Contact) Pen(PenPhase.Up, _last);

        for (int i = 0; i < count; i++)
        {
            var sample = payload.Slice(10 + i * 24, 24);
            var phase = action switch
            {
                1 when i == 0 => PenPhase.Down,
                2 when i == count - 1 => PenPhase.Up,
                3 => PenPhase.Hover,
                _ => PenPhase.Move
            };
            float pressure = phase is PenPhase.Hover or PenPhase.Up ? 0 : ReadSingleLittleEndian(sample[8..]);
            var position = _pen.Map(_screen, ReadSingleLittleEndian(sample), ReadSingleLittleEndian(sample[4..]),
                pressure, timestampUs + ReadUInt32LittleEndian(sample[20..]));
            var point = new PenPoint(position, Angle(sample[12..]), Angle(sample[16..]), flags);
            if (phase == PenPhase.Down && !InRange) Pen(PenPhase.Hover, point);
            Pen(phase, point);
            if (phase == PenPhase.Up) _blockTouchUntil = now + 150;
            Sampled?.Invoke(new((float)(position.X - _screen.Left) / Math.Max(1, _screen.Width - 1),
                (float)(position.Y - _screen.Top) / Math.Max(1, _screen.Height - 1), position.Pressure,
                point.TiltX, point.TiltY, Contact));
        }
    }

    private void Pen(PenPhase phase, PenPoint point)
    {
        if (!_preview) _sink.Pen(phase, point);
        _phase = phase;
        _last = point;
    }

    private void EndPen()
    {
        if (Contact) Pen(PenPhase.Up, _last);
        if (InRange) Pen(PenPhase.Leave, _last);
        _pen.Reset();
    }

    private void TouchFrame(ReadOnlySpan<byte> payload)
    {
        if (payload[1] == 1)
        {
            CancelTouches();
            return;
        }
        // Every OS frame must contain every existing contact, including stationary fingers.
        Span<Contact> frame = stackalloc Contact[10];
        Span<ushort> seen = stackalloc ushort[10];
        var n = 0;
        foreach (var c in _contacts.Values) frame[n++] = c;
        for (int i = 0; i < payload[0]; i++)
        {
            var item = payload.Slice(4 + i * 16, 16);
            var id = ReadUInt16LittleEndian(item);
            if (seen[..i].Contains(id)) return; // Ambiguous transitions must not reach Windows.
            seen[i] = id;
            var phase = (TouchPhase)item[2];
            int j = 0;
            while (j < n && frame[j].Id != id) j++;
            if (j == n)
            {
                if (phase != TouchPhase.Down) continue;
                if (n == frame.Length) { CancelTouches(); return; }
                n++;
            }
            else if (phase == TouchPhase.Down) phase = TouchPhase.Move;
            if (phase is TouchPhase.Up or TouchPhase.Cancel)
            {
                // Windows requires the last injected location on UP, including CANCEL.
                frame[j] = frame[j] with { Phase = phase };
                continue;
            }
            int radius = (int)MathF.Round(ReadSingleLittleEndian(item[12..]) *
                Math.Min(_screen.Width, _screen.Height));
            frame[j] = new(id, _screen.PixelX(ReadSingleLittleEndian(item[4..])),
                _screen.PixelY(ReadSingleLittleEndian(item[8..])), Math.Clamp(radius, 1, 128), phase);
        }
        if (n == 0) return;
        _sink.Touch(frame[..n]);
        _contacts.Clear();
        foreach (var c in frame[..n])
            if (c.Phase is TouchPhase.Down or TouchPhase.Move)
                _contacts.Add(c.Id, c with { Phase = TouchPhase.Move });
    }

    private void CancelTouches()
    {
        if (_contacts.Count == 0) return;
        Span<Contact> canceled = stackalloc Contact[_contacts.Count];
        int i = 0;
        foreach (var c in _contacts.Values) canceled[i++] = c with { Phase = TouchPhase.Cancel };
        _sink.Touch(canceled);
        _contacts.Clear();
    }

    internal void CheckWatchdog()
    {
        lock (_gate)
        {
            if (_disposed || !InRange && _contacts.Count == 0 && !_keys.Active) return;
            if (_millis() - _lastInput >= WatchdogMs) ReleaseAll();
        }
    }

    private void Report(Exception e) => Error?.Invoke(e.Message);

    private void ProfileChanged()
    {
        lock (_gate)
        {
            if (_disposed) return;
            // The first pen DOWN can itself foreground a drawing app. Do not split that stroke.
            _keys.ReleaseAll(Report);
            if (Profiles.Current.TouchPolicy == 0) return;
            try { CancelTouches(); }
            catch (Exception e) { _contacts.Clear(); Report(e); }
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { EndPen(); }
            catch (Exception e) { _phase = PenPhase.Leave; Report(e); }
            try { CancelTouches(); }
            catch (Exception e) { _contacts.Clear(); Report(e); }
            _keys.ReleaseAll(Report);
            _blockTouchUntil = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer?.Dispose();
            Profiles.Changed -= ProfileChanged;
            Profiles.Dispose();
            ReleaseAll();
            _sink.Dispose();
            _pen.Dispose();
            _disposed = true;
        }
    }
}
