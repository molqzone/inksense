using System.IO.Hashing;
using InkSense.Host;
using InkSense.Host.Wire;
using static System.Buffers.Binary.BinaryPrimitives;

static void Check(bool value, string name)
{
    if (!value) throw new InvalidOperationException(name);
}

static string Summary(Frame frame)
{
    var p = frame.Payload.ToArray();
    ushort U16(int index) => ReadUInt16LittleEndian(p.AsSpan(index));
    uint U32(int index) => ReadUInt32LittleEndian(p.AsSpan(index));
    ulong U64(int index) => ReadUInt64LittleEndian(p.AsSpan(index));
    return frame.Type switch
    {
        Message.Hello => $"w={U16(0)};h={U16(2)};hz={U16(4)};caps={U32(6)};token={U64(10)};nameHex={Convert.ToHexStringLower(p[19..])}",
        Message.HelloAck => $"status={p[0]};codec={p[1]};displayMode={p[2]};assignedSession={U32(4)};" +
            $"streamW={U16(8)};streamH={U16(10)};fps={U16(12)};videoPort={U16(14)};hostCaps={U32(16)};watchdogMs={U32(20)}",
        Message.Ack => $"ackedSeq={U32(0)};status={U32(4)}",
        Message.Ping or Message.Pong => $"clientTs={U64(0)}",
        Message.Bye => $"reason={p[0]}",
        Message.Pen => $"count={U16(0)};action={p[2]};flags={p[3]};batchId={U32(4)}",
        Message.Touch => $"count={p[0]};touchFlags={p[1]}",
        Message.Key => $"cmdId={U16(0)};action={p[2]};mods={p[3]};param={ReadInt32LittleEndian(p.AsSpan(4))}",
        Message.Profile => $"profileId={p[0]};touchPolicy={p[1]};nameHex={Convert.ToHexStringLower(p,3,p[2])};slotCount={p[3+p[2]]}",
        Message.DisplayRequest => $"reqType={p[0]};value={p[1]}",
        Message.DisplayState => $"displayMode={p[0]};orientation={p[1]};codec={p[2]};stateFlags={p[3]};" +
            $"streamW={U16(4)};streamH={U16(6)};fps={U16(8)};dpi={U16(10)}",
        Message.Video => $"frameId={U32(0)};chunk={U16(4)}/{U16(6)};codec={p[8]};flags={p[9]};w={U16(10)};h={U16(12)};dataLen={p.Length-20}",
        Message.Feedback => $"type={p[0]};lastFrame={U32(4)};decodeUs={U32(8)}",
        _ => throw new InvalidDataException()
    };
}

static void GoldenVectors()
{
    int good = 0, bad = 0;
    var types = new HashSet<Message>();
    foreach (var row in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "vectors.txt")))
    {
        var fields = row.Split('|');
        var original = Convert.FromHexString(fields[2]);
        bool ok = fields[0] == "OK";
        Check(Iskp.TryDecode(original, out var f) == ok, fields[1]);
        if (!ok) { bad++; continue; }
        types.Add(f.Type);
        good++;
        Check((byte)f.Type == byte.Parse(fields[3]) &&
            fields[5] == $"session={f.Session};seq={f.Seq};ts={f.Timestamp};flags={f.Flags}", fields[1]);
        Check(Summary(f) == fields[4], fields[1] + " scalar fields");
        Check(Iskp.Encode(f).SequenceEqual(original), fields[1] + " round trip");
        for (int n = 0; n < original.Length; n++)
            Check(!Iskp.TryDecode(original.AsMemory(0,n), out _), fields[1] + " truncated");
        if (f.Type == Message.Profile)
        {
            original[31] = 0xff;
            WriteUInt32LittleEndian(original.AsSpan(original.Length - 4), Crc32.HashToUInt32(original.AsSpan()[..^4]));
            Check(!Iskp.TryDecode(original, out _), "malformed UTF-8");
        }
    }
    Check(good == 27 && bad == 21 && types.Count == 14, "vector coverage");
    Console.WriteLine($"ISKP v1 · {good} OK / {bad} BAD · {types.Count} message types");
}

static void VideoChunks(bool wireless)
{
    var sent = new List<byte[]>();
    var link = new Session(34, wireless, _ => throw new Exception());
    var stream = new Video(link, 3, sent.Add, (_,_,_) => { }, _ => { });
    var src = new byte[65516*2+1];
    new Random(1).NextBytes(src);
    stream.Transmit(new(new("mock", 0, 0, 1920, 1080, 100, false),60,40_000_000,true,false),
        2, 1, src, CancellationToken.None);
    int index = 0;
    using var output = new MemoryStream();
    foreach (var bytes in sent)
    {
        Check(bytes.Length <= (wireless ? 1150 : 65536) + 32, "media packet size");
        Check(Iskp.TryDecode(bytes, out var f) && f.Type == Message.Video && f.Session == 34, "video frame");
        var b = f.Payload.Span;
        Check(ReadUInt32LittleEndian(b) == 1 && ReadUInt16LittleEndian(b[4..]) == index++ &&
              ReadUInt16LittleEndian(b[6..]) == sent.Count && b[8] == 2 && b[9] == 1, "video ordering");
        output.Write(b[20..]);
    }
    Check(output.ToArray().SequenceEqual(src), "video reassembly");
}

static void Reliability()
{
    var packets = new List<byte[]>();
    var s = new Session(55, true, packets.Add);
    var pen = new byte[34];
    pen[0] = 1;
    Frame Pen(byte action, uint seq)
    {
        pen[2] = action;
        return new(Message.Pen, 1, 55, seq, 1, pen.ToArray());
    }
    Check(s.Receive(Pen(0, 11)) && s.Receive(Pen(1, 10)), "late down");
    Check(!s.Receive(Pen(1, 10)) && s.Receive(Pen(2, 14)) && !s.Receive(Pen(0, 13)), "stale stroke");
    Check(packets.Count == 5, "ack duplicates");
    s.Send(Message.Bye, new byte[] { 0 }, true);
    for (int i = 0; i < 8; ++i) s.Tick(Environment.TickCount64 + 1000 * (1+i));
    Check(s.Retries == 4 && s.Unconfirmed == 1, "bounded retries");
}

GoldenVectors();
Reliability();
VideoChunks(true);
VideoChunks(false);
InputTests.Run();
Console.WriteLine("Input, watchdog, profiles, video packetization and reliability OK");
await LoopbackTests.Run();
