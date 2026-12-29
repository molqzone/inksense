using System.IO.Hashing;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace InkSense.Host.Wire;

public enum Message : byte
{
    Hello = 1, HelloAck, Ack, Ping, Pong, Bye,
    Pen = 10, Touch, Key, Profile, DisplayRequest, DisplayState,
    Video = 20, Feedback
}

public readonly record struct Frame(
    Message Type, ushort Flags, uint Session, uint Seq, ulong Timestamp, ReadOnlyMemory<byte> Payload)
{
    public bool Reliable => (Flags & 1) != 0;
}

public static class Iskp
{
    public const int MaxPayload = 65536, Header = 28, Overhead = Header + 4;
    private static readonly UTF8Encoding Strict = new(false, true);

    public static byte[] Encode(Frame frame)
    {
        if (frame.Payload.Length > MaxPayload || frame.Flags > 3 || !Valid(frame.Type, frame.Payload.Span))
            throw new InvalidDataException($"Invalid {frame.Type} payload");
        var data = new byte[Overhead + frame.Payload.Length];
        var b = data.AsSpan();
        "ISKP"u8.CopyTo(b);
        b[4] = 1;
        b[5] = (byte)frame.Type;
        WriteUInt16LittleEndian(b[6..], frame.Flags);
        WriteUInt32LittleEndian(b[8..], frame.Session);
        WriteUInt32LittleEndian(b[12..], frame.Seq);
        WriteInt32LittleEndian(b[16..], frame.Payload.Length);
        WriteUInt64LittleEndian(b[20..], frame.Timestamp);
        frame.Payload.Span.CopyTo(b[Header..]);
        WriteUInt32LittleEndian(b[^4..], Crc32.HashToUInt32(b[..^4]));
        return data;
    }

    public static bool TryDecode(ReadOnlyMemory<byte> data, out Frame frame)
    {
        frame = default;
        var b = data.Span;
        if (b.Length is < Overhead or > MaxPayload + Overhead ||
            !b[..4].SequenceEqual("ISKP"u8) || b[4] != 1 ||
            ReadUInt16LittleEndian(b[6..]) > 3 || ReadInt32LittleEndian(b[16..]) != b.Length - Overhead ||
            Crc32.HashToUInt32(b[..^4]) != ReadUInt32LittleEndian(b[^4..]) ||
            !Valid((Message)b[5], b[Header..^4])) return false;
        frame = new((Message)b[5], ReadUInt16LittleEndian(b[6..]), ReadUInt32LittleEndian(b[8..]),
            ReadUInt32LittleEndian(b[12..]), ReadUInt64LittleEndian(b[20..]), data[Header..^4]);
        return true;
    }

    public static async ValueTask<Frame> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[Header];
        await stream.ReadExactlyAsync(header, ct);
        var size = ReadUInt32LittleEndian(header.AsSpan(16));
        if (size > MaxPayload) throw new InvalidDataException("Frame too large");
        var data = new byte[Overhead + size];
        header.CopyTo(data, 0);
        await stream.ReadExactlyAsync(data.AsMemory(Header), ct);
        return TryDecode(data, out var frame) ? frame : throw new InvalidDataException("Invalid ISKP frame");
    }

    private static bool Utf8(ReadOnlySpan<byte> b)
    {
        try { Strict.GetCharCount(b); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    private static bool Normal(ReadOnlySpan<byte> b) => ReadSingleLittleEndian(b) is >= 0 and <= 1;

    private static bool Valid(Message type, ReadOnlySpan<byte> p)
    {
        switch (type)
        {
            case Message.Hello:
                return p.Length >= 19 && p[18] <= 64 && p.Length == 19 + p[18] && Utf8(p[19..]);
            case Message.HelloAck:
                return p.Length == 24 && p[0] <= 4 && p[1] <= 3 && p[2] <= 1 && p[3] == 0 &&
                    (p[0] != 0 || ReadUInt32LittleEndian(p[4..]) != 0);
            case Message.Ack or Message.Ping or Message.Pong:
                return p.Length == 8;
            case Message.Bye:
                return p.Length == 1 && p[0] <= 4;
            case Message.Pen:
                if (p.Length < 10 || ReadUInt16LittleEndian(p) is < 1 or > 48 ||
                    p[2] > 4 || p[3] > 7 || ReadUInt16LittleEndian(p[8..]) != 0 ||
                    p.Length != 10 + 24 * p[0]) return false;
                for (var i = 10; i < p.Length; i += 24)
                {
                    if (!Normal(p[i..]) || !Normal(p[(i + 4)..]) || !Normal(p[(i + 8)..]) ||
                        !(MathF.Abs(ReadSingleLittleEndian(p[(i + 12)..])) <= 1.571f) ||
                        !(MathF.Abs(ReadSingleLittleEndian(p[(i + 16)..])) <= 1.571f)) return false;
                }
                return true;
            case Message.Touch:
                if (p.Length < 4 || p[0] is < 1 or > 10 || p[1] > 1 ||
                    ReadUInt16LittleEndian(p[2..]) != 0 || p.Length != 4 + 16 * p[0]) return false;
                for (var i = 4; i < p.Length; i += 16)
                {
                    if (p[i+2] > 3 || p[i+3] != 0 || !Normal(p[(i+4)..]) ||
                        !Normal(p[(i+8)..]) || !Normal(p[(i+12)..])) return false;
                }
                return true;
            case Message.Key:
                return p.Length == 8 && ReadUInt16LittleEndian(p) is >= 1 and <= 255 &&
                    p[2] is >= 1 and <= 3 && p[3] <= 7;
            case Message.Profile:
                if (p.Length < 5 || p[1] > 2 || p[2] is < 1 or > 48 || p.Length < 4 + p[2] ||
                    !Utf8(p.Slice(3, p[2]))) return false;
                var count = p[3 + p[2]];
                if (count > 12) return false;
                p = p[(4 + p[2])..];
                for (var i = 0; i < count; ++i)
                {
                    if (p.Length < 4 || ReadUInt16LittleEndian(p) is < 1 or > 255 || p[2] > 3 ||
                        p[3] is < 1 or > 24 || p.Length < 4 + p[3] || !Utf8(p.Slice(4, p[3]))) return false;
                    p = p[(4 + p[3])..];
                }
                return p.IsEmpty;
            case Message.DisplayRequest:
                return p.Length == 4 && p[0] is >= 1 and <= 3 && p[1] <= 1 && ReadUInt16LittleEndian(p[2..]) == 0;
            case Message.DisplayState:
                return p.Length == 12 && p[0] <= 1 && p[1] <= 1 && p[2] <= 3 && p[3] <= 3 &&
                    ReadUInt16LittleEndian(p[4..]) != 0 && ReadUInt16LittleEndian(p[6..]) != 0 &&
                    ReadUInt16LittleEndian(p[8..]) != 0;
            case Message.Video:
                return p.Length >= 21 && ReadUInt16LittleEndian(p[4..]) < ReadUInt16LittleEndian(p[6..]) &&
                    p[8] is 1 or 2 or 3 or 10 && p[9] <= 7 && ReadUInt16LittleEndian(p[10..]) != 0 &&
                    ReadUInt16LittleEndian(p[12..]) != 0 && ReadUInt16LittleEndian(p[18..]) == 0;
            case Message.Feedback:
                return p.Length == 12 && p[0] is >= 1 and <= 3 && p[1] == 0 && ReadUInt16LittleEndian(p[2..]) == 0;
            default:
                return false;
        }
    }
}
