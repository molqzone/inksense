using System.Security.Cryptography;
using System.Diagnostics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace InkSense.Host.Wire;

// Per-session state, owned by HostService under its control-channel lock.
internal sealed class Session(uint id, bool wireless, Action<byte[]> write)
{
    private uint _sequence;
    private readonly Dictionary<uint, (Frame Frame, long Due, int Attempt)> _pending = [];
    private readonly Dictionary<int, uint> _last = [];
    private static readonly int[] Backoff = [20, 40, 80, 80];
    public readonly uint Id = id;
    public readonly bool Wireless = wireless;
    public long LastSeen = Environment.TickCount64;
    public long Retries, Unconfirmed;

    public static ulong Micros => (ulong)Stopwatch.GetElapsedTime(0).Ticks / 10;

    public Frame Make(Message type, ReadOnlyMemory<byte> data, bool reliable = false) =>
        new(type, (ushort)(Wireless && reliable ? 1 : 0), Id, Interlocked.Increment(ref _sequence), Micros, data);

    public void Send(Message type, ReadOnlyMemory<byte> payload, bool reliable = false)
    {
        var frame = Make(type, payload, reliable);
        write(Iskp.Encode(frame));
        if (frame.Reliable)
        {
            // Only the latest display/profile state is useful.
            foreach (var prior in _pending.Values.Where(v => v.Frame.Type == type).ToArray())
                _pending.Remove(prior.Frame.Seq);
            _pending[frame.Seq] = (frame, Environment.TickCount64 + Backoff[0], 0);
        }
    }

    public void Tick(long now)
    {
        if (_pending.Count == 0) return;
        foreach (var (seq, entry) in _pending.ToArray())
        {
            if (entry.Due > now) continue;
            if (entry.Attempt >= Backoff.Length)
            {
                Unconfirmed++;
                _pending.Remove(seq);
                continue;
            }
            Retries++;
            write(Iskp.Encode(entry.Frame with { Flags = 3 }));
            int n = entry.Attempt + 1;
            _pending[seq] = (entry.Frame, now + Backoff[Math.Min(n, Backoff.Length - 1)], n);
        }
    }

    public void Acknowledge(uint seq)
    {
        var payload = new byte[8];
        WriteUInt32LittleEndian(payload, seq);
        Send(Message.Ack, payload);
    }

    public bool Receive(Frame frame)
    {
        if (frame.Session != Id || frame.Seq == 0) return false;
        var p = frame.Payload.Span;
        // Always ACK duplicate edges. Never let a reordered MOVE suppress a different command.
        if (frame.Reliable) Acknowledge(frame.Seq);
        if (frame.Type == Message.Ack)
        {
            if (ReadUInt32LittleEndian(p[4..]) == 0) _pending.Remove(ReadUInt32LittleEndian(p));
            return false;
        }
        bool move = (frame.Type == Message.Pen && p[2] == 0) ||
            (frame.Type == Message.Touch && p[1] == 0 && AllMoves(p));
        int stream = frame.Type switch
        {
            _ when move => 768 + (int)frame.Type,
            Message.Key => 256 + ReadUInt16LittleEndian(p),
            Message.DisplayRequest => 512 + p[0],
            _ => (int)frame.Type
        };
        if (move && _last.TryGetValue((int)frame.Type, out var edge) &&
            unchecked((int)(frame.Seq - edge)) <= 0) return false;
        if (_last.TryGetValue(stream, out var prior) && unchecked((int)(frame.Seq - prior)) <= 0) return false;
        _last[stream] = frame.Seq;
        LastSeen = Environment.TickCount64;
        if (frame.Type == Message.Ping)
        {
            Send(Message.Pong, frame.Payload);
            return false;
        }
        return true;
    }

    private static bool AllMoves(ReadOnlySpan<byte> p)
    {
        for (int i = 6; i < p.Length; i += 16)
            if (p[i] != 0) return false;
        return true;
    }
}

internal sealed class Pairing(string path)
{
    private string? _code;
    private long _expires;
    private int _attempts;
    public string? Code => Environment.TickCount64 < _expires ? _code : null;

    public void Generate()
    {
        _code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        _attempts = 0;
        _expires = Environment.TickCount64 + 120000;
    }

    public void Revoke()
    {
        _code = null;
        if (File.Exists(path)) File.Delete(path);
    }

    // One paired tablet. v1 provides identification on a trusted LAN, no channel encryption.
    public byte Authorize(ulong supplied, uint session)
    {
        if (supplied == 0) return 1;
        if (File.Exists(path) && ulong.TryParse(File.ReadAllText(path), out var saved) && saved == supplied)
            return 0;
        if (Code is not { } code) return 1;
        if (++_attempts > 5) { _code = null; return 1; }
        if ((supplied & 0xfffff) != uint.Parse(code)) return 2;
        Span<byte> seed = stackalloc byte[12];
        WriteUInt64LittleEndian(seed, supplied);
        WriteUInt32LittleEndian(seed[8..], session);
        var token = ReadUInt64LittleEndian(SHA256.HashData(seed));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", token.ToString());
        File.Move(path + ".tmp", path, true);
        _code = null;
        return 0;
    }
}
