using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using InkSense.Host;
using InkSense.Host.Input;
using InkSense.Host.Wire;
using static System.Buffers.Binary.BinaryPrimitives;

public static class LoopbackTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Loopback test failed · {message}");
    }

    public static async Task Run()
    {
        var sink = new InputTests.Recorder();
        using var input = new InputEngine(sink, new(null, false), () => Environment.TickCount64);
        var plan = new CapturePlan(new("Test", -1920, 0, 1920, 1080, 150, false), 60, 20_000_000, true, false);
        var settings = Path.Combine(Path.GetTempPath(), $"InkSense.Tests-{Guid.NewGuid():N}");
        using var host = new HostService(input, plan, settings);
        try { host.Start(adb: false); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Console.WriteLine("SKIP USB loopback (ports 19527/19528 unavailable)");
            return;
        }

        // Use only the local control channel. Never open a video stream or send real OS input.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var hello = new byte[23];
        WriteUInt16LittleEndian(hello, 2800);
        WriteUInt16LittleEndian(hello.AsSpan(2), 1840);
        WriteUInt16LittleEndian(hello.AsSpan(4), 120);
        WriteUInt32LittleEndian(hello.AsSpan(6), 130); // USB, H.264
        hello[18] = 4;
        "Test"u8.CopyTo(hello.AsSpan(19));
        var greeting = Iskp.Encode(new(Message.Hello, 1, 0, 1, 1, hello));
        uint previous = 0;
        foreach (bool corrupt in new[] { false, true })
        {
            using var tablet = new TcpClient { NoDelay = true };
            await tablet.ConnectAsync(IPAddress.Loopback, 19527, ct);
            var stream = tablet.GetStream();
            await stream.WriteAsync(greeting.AsMemory(0, 9), ct);
            await stream.WriteAsync(greeting.AsMemory(9), ct);
            var welcome = await Iskp.ReadAsync(stream, ct);
            var id = welcome.Session;
            Check(welcome.Type == Message.HelloAck && id != 0 && id != previous &&
                welcome.Payload.Span[0] == 0 && welcome.Payload.Span[1] == 1 &&
                ReadUInt32LittleEndian(welcome.Payload.Span[4..]) == id &&
                ReadUInt16LittleEndian(welcome.Payload.Span[14..]) == 19528 &&
                ReadUInt32LittleEndian(welcome.Payload.Span[20..]) == InputEngine.WatchdogMs, "HELLO_ACK");
            previous = id;
            async Task<Frame> Expect(Message type)
            {
                Frame frame;
                do { frame = await Iskp.ReadAsync(stream, ct); } while (frame.Type == Message.Ping);
                Check(frame.Session == id && frame.Type == type, $"expected {type}, received {frame.Type}");
                return frame;
            }
            var ack = await Expect(Message.Ack);
            Check(ReadUInt32LittleEndian(ack.Payload.Span) == 1, "HELLO acknowledgement");
            var profile = await Expect(Message.Profile);
            var display = await Expect(Message.DisplayState);
            Check(profile.Payload.Span.SequenceEqual(input.Profiles.EncodeCurrent()), "profile");
            Check(display.Payload.Span.SequenceEqual(plan.Display(1, false)), "display");

            using (var other = new TcpClient())
            {
                await other.ConnectAsync(IPAddress.Loopback, 19527, ct);
                await other.GetStream().WriteAsync(greeting, ct);
                var busy = await Iskp.ReadAsync(other.GetStream(), ct);
                Check(busy.Type == Message.HelloAck && busy.Payload.Span[0] == 3, "second client BUSY");
            }

            byte[] ping = BitConverter.GetBytes(0x1122334455667788UL);
            byte[] hold = [3, 0, 1, 0, 0, 0, 0, 0];
            var old = Iskp.Encode(new(Message.Key, 0, id ^ 1, 2, 2, new byte[] { 9, 0, 1, 0, 0, 0, 0, 0 }));
            var down = Iskp.Encode(new(Message.Key, 0, id, 2, 2, hold));
            var echo = Iskp.Encode(new(Message.Ping, 0, id, 3, 3, ping));
            byte[] batch = [.. old, .. down, .. echo];
            await stream.WriteAsync(batch, ct);
            var pong = await Expect(Message.Pong);
            Check(pong.Payload.Span.SequenceEqual(ping), "PING payload");
            if (corrupt)
            {
                var bad = Iskp.Encode(new(Message.Key, 0, id, 4, 4, new byte[] { 9, 0, 1, 0, 0, 0, 0, 0 }));
                bad[^1] ^= 0x80;
                await stream.WriteAsync(bad, ct);
            }
            else
            {
                var bye = Iskp.Encode(new(Message.Bye, 1, id, 4, 4, new byte[] { 0 }));
                await stream.WriteAsync(bye, ct);
                var end = await Expect(Message.Ack);
                Check(ReadUInt32LittleEndian(end.Payload.Span) == 4, "BYE acknowledgement");
            }
            var drain = new byte[256];
            while (await stream.ReadAsync(drain, ct) > 0) { }
            _ = host.Stats(); // Wait for the disconnect callback to exit its critical section.
            Check(host.Device == null && sink.Keys.SequenceEqual(["+32", "-32"]),
                corrupt ? "CRC rejection and key release" : "BYE and key release");
            sink.Keys.Clear();
        }
        Console.WriteLine("USB loopback OK");
        try
        {
            await Wireless(host, sink, hello, ct);
        }
        finally
        {
            host.EnableWifi(false);
            if (Directory.Exists(settings))
            {
                File.Delete(Path.Combine(settings, "paired-device.tmp"));
                File.Delete(Path.Combine(settings, "paired-device"));
                Directory.Delete(settings);
            }
        }
    }

    private static async Task Wireless(HostService host, InputTests.Recorder sink, byte[] hello, CancellationToken ct)
    {
        try { host.EnableWifi(true, loopbackOnly: true); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Console.WriteLine("SKIP Wi-Fi loopback (UDP ports unavailable)");
            return;
        }
        // Never broadcast, connect to external addresses or send the PING that would start media.
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Connect(IPAddress.Loopback, 19527);
        async Task Send(Frame frame) => await client.SendAsync(Iskp.Encode(frame).AsMemory(), ct);
        async Task<Frame> Read(Message type)
        {
            while (true)
            {
                var packet = await client.ReceiveAsync(ct);
                Check(Iskp.TryDecode(packet.Buffer, out var f), "invalid host UDP frame");
                if (f.Type == type) return f;
            }
        }
        async Task<uint> Hello(ulong token, byte status)
        {
            WriteUInt32LittleEndian(hello.AsSpan(6), 2);
            WriteUInt64LittleEndian(hello.AsSpan(10), token);
            await Send(new(Message.Hello, 1, 0, 1, 1, hello));
            var response = await Read(Message.HelloAck);
            Check(response.Payload.Span[0] == status && (response.Session == 0) == (status != 0),
                $"Wi-Fi HELLO status {status}");
            return response.Session;
        }
        async Task Ack(uint session, uint seq, uint target)
        {
            var payload = new byte[8];
            WriteUInt32LittleEndian(payload, target);
            await Send(new(Message.Ack, 0, session, seq, seq, payload));
        }
        async Task ExpectAck(uint target)
        {
            var ack = await Read(Message.Ack);
            Check(ReadUInt32LittleEndian(ack.Payload.Span) == target, $"Wi-Fi ACK {target}");
        }
        await Hello(0, 1);
        host.GenerateCode();
        ulong initial = 0x987654321ab00000UL | uint.Parse(host.Code!);
        await Hello(initial ^ 1, 2);
        uint id = await Hello(initial, 0);
        await ExpectAck(1);
        Check(host.Code == null, "one-time code consumption");
        var profile = await Read(Message.Profile);
        var state = await Read(Message.DisplayState);
        Check(profile.Reliable && state.Reliable, "reliable Wi-Fi setup");
        await Ack(id, 2, state.Seq);
        await Ack(id ^ 1, 3, profile.Seq); // Wrong session must not suppress retries.
        await Ack(id, 4, profile.Seq - 1);
        var retry = await Read(Message.Profile);
        Check(retry.Flags == 3 && retry.Seq == profile.Seq &&
            retry.Payload.Span.SequenceEqual(profile.Payload.Span), "retransmit after stale ACK");
        await Ack(id, 5, profile.Seq);

        byte[] hold = [3, 0, 1, 0, 0, 0, 0, 0];
        byte[] tap = [6, 0, 3, 0, 0, 0, 0, 0];
        await Send(new(Message.Key, 0, id ^ 1, 99, 1, hold));
        await Send(new(Message.Key, 1, id, 6, 6, tap));
        await ExpectAck(6);
        await Send(new(Message.Key, 3, id, 6, 6, tap));
        await ExpectAck(6);
        await Send(new(Message.Key, 1, id, 7, 7, hold));
        await ExpectAck(7);
        await Send(new(Message.Bye, 1, id, 8, 8, new byte[] { 0 }));
        await ExpectAck(8);
        Check(!host.Wireless && sink.Keys.SequenceEqual(["+27", "-27", "+32", "-32"]),
            "Wi-Fi deduplication, isolation and BYE release");

        var seed = new byte[12];
        WriteUInt64LittleEndian(seed, initial);
        WriteUInt32LittleEndian(seed.AsSpan(8), id);
        ulong token = ReadUInt64LittleEndian(SHA256.HashData(seed));
        await Hello(initial, 1);
        Check(await Hello(token, 0) != id, "remembered device reconnected with new session");
        host.Forget();
        await Hello(token, 1);
        Console.WriteLine("Wi-Fi loopback OK");
    }
}
