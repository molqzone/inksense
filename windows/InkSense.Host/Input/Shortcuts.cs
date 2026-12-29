using System.Globalization;

namespace InkSense.Host.Input;

internal readonly record struct Chord(ushort[] Keys, bool Wheel)
{
    private static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MouseLeft"] = 1, ["MouseRight"] = 2, ["MouseMiddle"] = 4, ["MouseX1"] = 5, ["MouseX2"] = 6,
        ["Backspace"] = 8, ["Tab"] = 9, ["Enter"] = 13, ["Shift"] = 16, ["Ctrl"] = 17, ["Alt"] = 18,
        ["Esc"] = 27, ["Space"] = 32, ["PageUp"] = 33, ["PageDown"] = 34, ["End"] = 35, ["Home"] = 36,
        ["Left"] = 37, ["Up"] = 38, ["Right"] = 39, ["Down"] = 40, ["Insert"] = 45, ["Delete"] = 46,
        ["Win"] = 91, [";"] = 186, ["="] = 187, [","] = 188, ["-"] = 189, ["."] = 190, ["/"] = 191,
        ["["] = 219, ["\\"] = 220, ["]"] = 221, ["'"] = 222
    };

    private static ushort VirtualKey(string token)
    {
        if (Named.TryGetValue(token, out var vk)) return vk;
        if (token.Length == 1 && char.IsAsciiLetterOrDigit(token[0])) return char.ToUpperInvariant(token[0]);
        if (token.StartsWith("F", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(token.AsSpan(1), out var fn) && fn is >= 1 and <= 24) return (ushort)(111 + fn);
        if (token.StartsWith("VK_", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(token.AsSpan(3), NumberStyles.HexNumber, null, out vk) && vk is > 0 and < 255)
            return vk;
        throw new InvalidDataException($"无法识别按键 {token}");
    }

    public static Chord Parse(string value, byte modifiers = 0)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) throw new InvalidDataException("快捷键无效");
        var keys = new List<ushort>();
        if ((modifiers & 1) != 0) keys.Add(17);
        if ((modifiers & 2) != 0) keys.Add(16);
        if ((modifiers & 4) != 0) keys.Add(18);
        var tokens = value.Split('+', StringSplitOptions.TrimEntries);
        var wheel = tokens[^1].Equals("Wheel", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < tokens.Length - (wheel ? 1 : 0); i++)
        {
            var vk = VirtualKey(tokens[i]);
            if (!keys.Contains(vk)) keys.Add(vk);
        }
        return new(keys.ToArray(), wheel);
    }
}

internal sealed class ShortcutEngine(IInputSink sink)
{
    private readonly Dictionary<ushort, ushort[]> _held = [];
    private readonly Dictionary<ushort, int> _references = [];
    private bool _eraser;
    internal bool Active => _references.Count != 0;

    private string? DefaultKeys(ushort command, AppProfile profile)
    {
        bool blender = profile.Id == 3;
        return command switch
        {
            1 => "Ctrl+Z",
            2 => blender || profile.Id == 1 ? "Ctrl+Shift+Z" : "Ctrl+Y",
            3 => blender ? "MouseMiddle" : "Space",
            4 => "B",
            5 => blender ? "Shift" : "E",
            6 => "Esc",
            7 => "MouseRight",
            8 => "Enter",
            9 => "Shift",
            10 => "Ctrl",
            11 => "Alt",
            12 => "[",
            13 => "]",
            14 => blender ? "Wheel" : "Ctrl+Wheel",
            15 => profile.DoubleTap != "B/E" ? profile.DoubleTap : (_eraser = !_eraser) ? "E" : "B",
            _ => null
        };
    }

    public void Execute(AppProfile profile, ushort command, byte action, byte modifiers = 0, int param = 0)
    {
        var slot = profile.Slots.FirstOrDefault(s => s.Command == command);
        bool toggle = action == 3 && slot is { Toggle: true };
        if (action == 2 || toggle && _held.ContainsKey(command))
        {
            if (_held.Remove(command, out var held)) Release(held);
            return;
        }
        if (_held.ContainsKey(command)) return;
        var binding = slot?.Keys ?? DefaultKeys(command, profile);
        if (binding == null) return;
        var chord = Chord.Parse(binding, modifiers);
        foreach (var key in chord.Keys)
        {
            int count = _references.GetValueOrDefault(key);
            if (count == 0) sink.Key(key, true);
            _references[key] = count + 1;
        }
        if (chord.Wheel) sink.Wheel(Math.Clamp(param == 0 ? 1 : param, -120, 120));
        if (action == 1 || toggle) _held.Add(command, chord.Keys);
        else Release(chord.Keys);
    }

    private void Release(ushort[] keys)
    {
        for (int i = keys.Length - 1; i >= 0; i--)
        {
            ushort key = keys[i];
            if (_references[key] > 1) _references[key]--;
            else
            {
                sink.Key(key, false);
                _references.Remove(key);
            }
        }
    }

    public void ReleaseAll(Action<Exception> report)
    {
        _held.Clear();
        _eraser = false;
        // Keep failed releases in the table so the watchdog can retry independently.
        foreach (ushort key in _references.Keys.Reverse().ToArray())
        {
            try
            {
                sink.Key(key, false);
                _references.Remove(key);
            }
            catch (Exception e) { report(e); }
        }
    }
}
