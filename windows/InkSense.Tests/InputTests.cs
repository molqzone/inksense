using System.Runtime.InteropServices;
using InkSense.Host;
using InkSense.Host.Input;
using static System.Buffers.Binary.BinaryPrimitives;

// These tests never create pointer devices, press keys, rotate screens or subscribe to desktop events.
public static class InputTests
{
    internal sealed class Recorder : IInputSink
    {
        public readonly List<(PenPhase Phase, PenPoint Point)> Pens = [];
        public readonly List<Contact[]> Frames = [];
        public readonly List<string> Keys = [];
        public bool FailRelease;
        public void Pen(PenPhase phase, PenPoint point) => Pens.Add((phase, point));
        public void Touch(ReadOnlySpan<Contact> contacts) => Frames.Add(contacts.ToArray());
        public void Key(ushort key, bool down)
        {
            if (!down && FailRelease)
            {
                FailRelease = false;
                throw new IOException("test release failure");
            }
            Keys.Add($"{(down ? "+" : "-")}{key}");
        }
        public void Wheel(int ticks) => Keys.Add($"wheel {ticks}");
        public void Dispose() { }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException($"Input test failed · {message}");
    }

    private static byte[] Pen(byte action, int count = 1, byte flags = 0)
    {
        byte[] data = new byte[10 + count * 24];
        WriteUInt16LittleEndian(data, (ushort)count);
        data[2] = action;
        data[3] = flags;
        for (int i = 0; i < count; i++)
        {
            var sample = data.AsSpan(10 + 24 * i);
            WriteSingleLittleEndian(sample, .5f);
            WriteSingleLittleEndian(sample[4..], 1);
            WriteSingleLittleEndian(sample[8..], .25f);
            WriteSingleLittleEndian(sample[12..], 1.571f);
            WriteSingleLittleEndian(sample[16..], -.7854f);
            WriteUInt32LittleEndian(sample[20..], (uint)i * 4167);
        }
        return data;
    }

    private static byte[] Finger(ushort id, byte action, float x = 0)
    {
        byte[] data = new byte[20];
        data[0] = 1;
        WriteUInt16LittleEndian(data.AsSpan(4), id);
        data[6] = action;
        WriteSingleLittleEndian(data.AsSpan(8), x);
        WriteSingleLittleEndian(data.AsSpan(16), .01f);
        return data;
    }

    private static void StrokeAndTouch()
    {
        var sink = new Recorder();
        long now = 1234;
        using var engine = new InputEngine(sink, new(null, false), () => now);
        engine.SetDisplay(-201, -100, 201, 101);
        engine.ConfigurePen([.45f, .7f, .87f], 0);
        engine.Handle(10, Pen(0), 0);
        Check(sink.Pens.Count == 0, "stray MOVE");
        engine.Handle(10, Pen(1, 3, 3), 1);
        engine.Handle(10, Pen(2, 2), 2);
        engine.Handle(10, Pen(4), 3);
        Check(sink.Pens.Select(p => p.Phase).SequenceEqual(
            [PenPhase.Hover, PenPhase.Down, PenPhase.Move, PenPhase.Move, PenPhase.Move,
             PenPhase.Up, PenPhase.Leave]), "historical batch edges");
        var down = sink.Pens[1].Point;
        Check(down.Position is { X: -101, Y: 0, Pressure: .45f } && down is { TiltX: 90, TiltY: -45, Flags: 3 },
            "negative origin, curve, tilt and eraser");
        Check(sink.Pens[^2].Point.Position.Pressure == 0, "UP pressure");

        engine.Handle(11, Finger(0, 1), 3);
        Check(sink.Frames.Count == 0, "cooldown");
        now += 150;
        engine.Handle(11, Finger(0, 1), 4);
        engine.Handle(11, Finger(9, 1, 1), 5);
        Check(sink.Frames[^1] is [{ Phase: TouchPhase.Move }, { Phase: TouchPhase.Down, X: -1 }],
            "full two-finger frame");
        engine.Handle(11, Finger(9, 2, .25f), 6);
        Check(sink.Frames[^1][1] is { X: -1, Phase: TouchPhase.Up }, "UP reuses last touch location");
        engine.Handle(10, Pen(3), 7);
        Check(sink.Frames[^1] is [{ Phase: TouchPhase.Cancel }], "hover cancels fingers");
        engine.Handle(11, Finger(3, 1), 8);
        Check(sink.Frames.Count == 4, "hover suppresses new touch");
        engine.Handle(10, Pen(1), 9);
        engine.Handle(12, [3, 0, 1, 0, 0, 0, 0, 0], 10);
        now += 799;
        engine.Handle(4, new byte[8], 11);
        engine.CheckWatchdog();
        Check(sink.Pens[^1].Phase == PenPhase.Down, "watchdog threshold");
        now++;
        engine.CheckWatchdog();
        Check(sink.Pens[^2].Phase == PenPhase.Up && sink.Pens[^1].Phase == PenPhase.Leave &&
            sink.Keys.SequenceEqual(["+32", "-32"]), "watchdog releases stroke and keys despite PING");
        int before = sink.Pens.Count;
        engine.Paused = true;
        engine.Handle(10, Pen(1), 12);
        engine.Preview = true;
        PreviewPoint? preview = null;
        engine.Sampled += p => preview = p;
        engine.Handle(10, Pen(1, flags: 4), 13);
        engine.Handle(12, [3, 0, 1, 0, 0, 0, 0, 0], 14);
        engine.Handle(11, Finger(1, 1), 15);
        engine.Preview = false;
        Check(preview is { Contact: true, Pressure: .45f, X: .5f } && sink.Pens.Count == before &&
            sink.Keys.Count == 2 && sink.Frames.Count == 4, "safe preview");
    }

    private static void Shortcuts()
    {
        var sink = new Recorder();
        long now = 0;
        using var engine = new InputEngine(sink, new(null, false), () => now);
        engine.SetDisplay(0, 0, 100, 100);
        void Key(byte command, byte action) => engine.Handle(12, [command, 0, action, 0, 0, 0, 0, 0], 1);
        Key(10, 1);
        Key(10, 1);
        Key(1, 3);
        Key(10, 2);
        engine.Handle(12, [14, 0, 3, 0, 255, 255, 255, 255], 2);
        Check(sink.Keys.SequenceEqual(["+17", "+90", "-90", "-17", "+17", "wheel -1", "-17"]),
            "shared modifiers, duplicate DOWN and signed wheel");
        sink.Keys.Clear();
        engine.Profiles.Follow("blender");
        engine.Handle(11, Finger(0, 1), 0);
        Key(3, 1);
        engine.Profiles.Follow("Photoshop");
        Key(2, 3);
        Check(sink.Frames.Count == 0 && sink.Keys.SequenceEqual(
            ["+4", "-4", "+17", "+16", "+90", "-90", "-16", "-17"]), "profile change releases MMB");
        engine.Profiles.Select("Affinity");
        engine.Profiles.Follow("blender");
        Check(engine.Profiles.Current.Name == "Affinity", "profile lock");
        engine.Profiles.Locked = false;
        Check(engine.Profiles.Current.Name == "Blender", "return to foreground");

        engine.Profiles.Save(new("测试", 5, 0, ["paint.exe"], [new(100, "画", "Alt+B", true)], "F3"));
        var json = engine.Profiles.Export();
        engine.Profiles.Import(json);
        byte[] profile = engine.Profiles.EncodeCurrent();
        Check(profile.Length == 17 && profile[2] == 6 && profile[9] == 1 && profile[10] == 100 &&
            profile[12] == 1 && profile[13] == 3, "UTF-8 labels and slot flags");
        try
        {
            engine.Profiles.Save(engine.Profiles.Current with { Slots = [new(101, new string('界', 9), "Ctrl")] });
            throw new Exception("long profile label accepted");
        }
        catch (InvalidDataException) { }
        Check(engine.Profiles.Export() == json, "invalid import is atomic");
        sink.Keys.Clear();
        Key(15, 3);
        Key(100, 1);
        sink.FailRelease = true;
        engine.SetDisplay(-20, 0, 20, 20);
        now += 800;
        engine.CheckWatchdog();
        Check(sink.Keys.SequenceEqual(["+114", "-114", "+18", "+66", "-18", "-66"]),
            "double tap, slot and retry of failed release");
    }

    private static void Transitions()
    {
        var sink = new Recorder();
        long now = 0;
        using var engine = new InputEngine(sink, new(null, false), () => now);
        engine.SetDisplay(0, 0, 100, 100);
        engine.Handle(10, Pen(1), 0);
        engine.Profiles.Follow("Photoshop");
        engine.Handle(10, Pen(0), 1);
        Check(sink.Pens[^1].Phase == PenPhase.Move, "foreground change preserves stroke");
        engine.Handle(10, Pen(2), 2);
        now = 149;
        engine.Handle(11, Finger(0, 1), 3);
        Check(sink.Frames.Count == 0, "UP cooldown");
        now++;
        engine.Handle(11, Finger(0, 1), 4);
        Check(sink.Pens[^1].Phase == PenPhase.Leave && sink.Frames.Count == 1,
            "touch after UP without hover support");
        var duplicate = Finger(2, 1);
        duplicate[0] = 2;
        engine.Handle(11, [.. duplicate, .. Finger(2, 2)[4..]], 5);
        Check(sink.Frames.Count == 1, "ambiguous touch ID dropped atomically");
        engine.Handle(11, Finger(1, 1), 6);
        now += InputEngine.WatchdogMs;
        engine.CheckWatchdog();
        Check(sink.Frames[^1] is [{ Phase: TouchPhase.Cancel }, { Phase: TouchPhase.Cancel }],
            "watchdog cancels all contacts");
        engine.Handle(11, Finger(2, 1), 7);
        engine.Profiles.Follow("blender");
        Check(sink.Frames[^1] is [{ Phase: TouchPhase.Cancel }], "touch policy change");
    }

    private static void NativeFrames()
    {
        var desktop = new WindowsInk.Rect(-1920, -1200, 1920, 1080);
        var point = new PenPoint(new(-1920, -1200, -50000, -30000, .75f), 90, -45, 3);
        var down = WindowsInk.BuildPen(PenPhase.Down, point, desktop);
        Check(down.Type == 3 && down.Info is { Type: 3, Flags: 0x10006, Pixel: { X: 0, Y: 0 } } &&
            down.Extra.Pen is { Mask: 13, Pressure: 768, Flags: 7, TiltX: 90, TiltY: -45 },
            "PT_PEN virtual origin, masks and pressure");
        var up = WindowsInk.BuildPen(PenPhase.Up, point, desktop);
        Check(up.Info.Flags == 0x40002 && up.Extra.Pen.Pressure == 0, "PT_PEN up into hover");
        var touch = WindowsInk.BuildTouch(new(0, 1919, 1079, 10, TouchPhase.Cancel), desktop);
        Check(touch.Type == 2 && touch.Info is { Type: 2, Id: 1, Flags: 0x48000, Pixel: { X: 3839, Y: 2279 } } &&
            touch.Extra.Touch is { Mask: 1, Contact: { Right: 3840, Bottom: 2280 } }, "PT_TOUCH bounds");
    }

    private static void VirtualModes()
    {
        var vdd = new Displays.Adapter
        {
            Name = @"\\.\DISPLAY2", Key = "VDD-key", Id = @"Root\MttVDD\0001", Description = "MttVDD"
        };
        Check(Displays.InactiveVirtual(vdd), "inactive MttVDD");
        Check(!Displays.InactiveVirtual(vdd with { Flags = 1 }) &&
            !Displays.InactiveVirtual(vdd with { Flags = 4 }) &&
            !Displays.InactiveVirtual(vdd with { Flags = 8 }) &&
            !Displays.InactiveVirtual(vdd with { Key = "" }) &&
            !Displays.InactiveVirtual(vdd with { Id = "PCI-physical" }), "do not claim other adapters");

        MonitorInfo[] staggered =
        [
            new("secondary", 1920, -240, 1600, 900, 125, false),
            new("primary", 0, 0, 1920, 1080, 100, false)
        ];
        var low = new Displays.Mode { Width = 2100, Height = 1380, BitsPerPixel = 32, Hertz = 60 };
        var high = low with { Width = 2800, Height = 1840, Hertz = 120 };
        var modes = new[] { high, low, high with { Hertz = 60 } };
        var selected = Displays.CandidateModes(modes, staggered, 60).First();
        Check(selected is { X: 3520, Y: -240, Width: 2100, Height: 1380, Hertz: 60 },
            "advertised MatePad landscape placement");
        var info = new MonitorInfo(vdd.Name, selected.X, selected.Y, selected.Width, selected.Height, 100, true);
        var applied = new Displays.Output(info, vdd.Key, false, selected);
        Check(Displays.CanRestore(applied, applied) &&
            !Displays.CanRestore(applied with { Key = "reassigned" }, applied) &&
            !Displays.CanRestore(applied with { Primary = true }, applied) &&
            !Displays.CanRestore(applied with { Info = info with { IsVirtual = false } }, applied) &&
            !Displays.CanRestore(applied with { Mode = selected with { Hertz = 120 } }, applied) &&
            !Displays.CanRestore(applied with { Mode = selected with { Y = 0 } }, applied),
            "leave reassigned, promoted and manually reconfigured displays unchanged");
        Check(Displays.CandidateModes(modes, staggered, 120).First() is { Width: 2800, Hertz: 120 },
            "honor requested refresh");
        Check(!Displays.CandidateModes(
            [low with { Width = 1920 }, high with { Orientation = 1 }, low with { BitsPerPixel = 16 },
             low with { DisplayFlags = 2 }, low with { Hertz = 0 }],
            staggered, 60).Any(), "refuse unsupported and interlaced modes");
        Check(!Displays.CandidateModes(modes, [], 60).Any() &&
            !Displays.CandidateModes(modes, [staggered[0] with { Left = 30000 }], 60).Any(),
            "refuse missing or unsafe geometry");
    }

    public static void Run()
    {
        Check(Marshal.SizeOf<WindowsInk.PointerInfo>() == 96 && Marshal.SizeOf<WindowsInk.Pointer>() == 152 &&
            Marshal.OffsetOf<WindowsInk.Pointer>("Info") == 8 && Marshal.OffsetOf<WindowsInk.Pointer>("Extra") == 104 &&
            Marshal.SizeOf<WindowsInk.Input>() == 40 && Marshal.SizeOf<PenResult>() == 20, "x64 ABI");
        NativeFrames();
        using var pen = new PenPipeline(true);
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "inksense_core.dll")))
            Check(pen.Native, "native exports");
        pen.Configure([0, .1f, .3f, .6f, 1], 1);
        Check(pen.Map(new(-101, 0, 101, 100, 96), 1, 1, .5f, 123) is { X: -1, Y: 99, Pressure: .3f },
            "pen pipeline");
        StrokeAndTouch();
        Transitions();
        Shortcuts();
        VirtualModes();
        Check(Displays.KnownDriver("custom", @"Root\MttVDD\0001") && !Displays.KnownDriver("physical", ""),
            "driver identification");
        var mode = new Displays.Mode { X = -2100, Width = 2100, Height = 1380 };
        MonitorInfo[] physical = [new("primary", 0, 0, 1920, 1080, 100, false)];
        var rotated = Displays.Rotated(mode, physical);
        Check(rotated is { X: -1380, Width: 1380, Height: 2100, Orientation: 1 } &&
            Displays.Rotated(rotated, physical).SameLayout(mode), "virtual screen rotation");
    }
}
