using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InkSense.Host.Input;

public sealed record Shortcut(byte Command, string Label, string Keys, bool Hold = false, bool Toggle = false);

public sealed record AppProfile(string Name, byte Id, byte TouchPolicy, string[] ProcessNames,
    Shortcut[] Slots, string DoubleTap = "B/E");

/// <summary>Maps foreground process names to local key bindings. Only labels and command IDs leave the PC.</summary>
public sealed class ProfileRouter : IDisposable
{
    private readonly string? _path;
    private readonly WinEventProc _listener;
    private readonly Dictionary<byte, AppProfile> _profiles = [];
    private readonly object _gate = new();
    private nint _hook;
    private bool _locked;
    private AppProfile _current;
    private string _process = "";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    internal ProfileRouter(string? path, bool follow)
    {
        _path = path;
        foreach (var profile in Defaults()) _profiles[profile.Id] = profile;
        if (_path != null && File.Exists(_path))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<AppProfile[]>(File.ReadAllText(_path), JsonOptions)
                    ?? throw new InvalidDataException("预设列表为空");
                foreach (var profile in saved) Validate(profile);
                foreach (var profile in saved) _profiles[profile.Id] = profile;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                StartupError = $"预设读取失败，已使用默认预设 · {e.Message}";
            }
        }
        _current = _profiles[0];
        _listener = OnForeground;
        if (!follow) return;
        // EVENT_SYSTEM_FOREGROUND, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS
        _hook = SetWinEventHook(3, 3, 0, _listener, 0, 0, 2);
        if (_hook == 0) StartupError = "无法自动跟随前台软件，请手动选择预设";
        OnForeground(_hook, 3, GetForegroundWindow(), 0, 0, 0, 0);
    }

    public string? StartupError { get; }
    public AppProfile Current { get { lock (_gate) return _current; } }
    public IReadOnlyList<AppProfile> All { get { lock (_gate) return _profiles.Values.ToArray(); } }
    public event Action? Changed;

    public bool Locked
    {
        get { lock (_gate) return _locked; }
        set
        {
            lock (_gate)
            {
                if (_locked == value) return;
                _locked = value;
                if (!value) _current = Match();
            }
            Changed?.Invoke();
        }
    }

    public void Select(string name)
    {
        lock (_gate)
        {
            _current = _profiles.Values.First(p => p.Name == name);
            _locked = true;
        }
        Changed?.Invoke();
    }

    private AppProfile Match() => _profiles.Values.LastOrDefault(p =>
        p.ProcessNames.Any(n => string.Equals(Path.GetFileNameWithoutExtension(n), _process,
            StringComparison.OrdinalIgnoreCase) || string.Equals(n, _process, StringComparison.OrdinalIgnoreCase)))
        ?? _profiles[0];

    internal void Follow(string process)
    {
        lock (_gate)
        {
            _process = process;
            if (_locked || Match() is not { } next || next.Id == _current.Id) return;
            _current = next;
        }
        Changed?.Invoke();
    }

    public string Export() => JsonSerializer.Serialize(Current, JsonOptions);

    public void Import(string json) => Save(JsonSerializer.Deserialize<AppProfile>(json, JsonOptions)
        ?? throw new InvalidDataException("预设为空"));

    public void Save(AppProfile profile)
    {
        Validate(profile);
        lock (_gate)
        {
            if (_profiles.Values.Any(p => p.Id != profile.Id && p.Name == profile.Name))
                throw new InvalidDataException("预设名称重复");
            if (_path != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var profiles = new Dictionary<byte, AppProfile>(_profiles) { [profile.Id] = profile };
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(profiles.Values, JsonOptions));
                File.Move(temp, _path, true);
            }
            _current = _profiles[profile.Id] = profile;
            _locked = true;
        }
        Changed?.Invoke();
    }

    private static void Validate(AppProfile profile)
    {
        if (profile == null || string.IsNullOrWhiteSpace(profile.Name) ||
            Encoding.UTF8.GetByteCount(profile.Name) > 48 || profile.TouchPolicy > 2 ||
            profile.Slots is not { Length: <= 12 } || profile.ProcessNames == null ||
            profile.ProcessNames.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(profile.DoubleTap))
            throw new InvalidDataException("检查预设名称、进程、触控策略、双击映射与快捷键数量（最多 12 项）");
        if (profile.DoubleTap != "B/E") Chord.Parse(profile.DoubleTap);
        var commands = new HashSet<byte>();
        foreach (var slot in profile.Slots)
        {
            if (slot == null || slot.Command == 0 || !commands.Add(slot.Command) ||
                slot.Hold && slot.Toggle || string.IsNullOrWhiteSpace(slot.Label) ||
                Encoding.UTF8.GetByteCount(slot.Label) > 24)
                throw new InvalidDataException("检查快捷键编号、模式与短标签（最多 24 个 UTF-8 字节）");
            Chord.Parse(slot.Keys);
        }
    }

    public byte[] EncodeCurrent()
    {
        var profile = Current;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        void WriteLabel(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }
        writer.Write(profile.Id);
        writer.Write(profile.TouchPolicy);
        WriteLabel(profile.Name);
        writer.Write((byte)profile.Slots.Length);
        foreach (var slot in profile.Slots)
        {
            writer.Write((ushort)slot.Command);
            writer.Write((byte)(slot.Hold ? 1 : slot.Toggle ? 2 : 0));
            WriteLabel(slot.Label);
        }
        return stream.ToArray();
    }

    private static IEnumerable<AppProfile> Defaults()
    {
        static Shortcut[] Drawing(string redo) =>
        [
            new(1, "撤销", "Ctrl+Z"), new(2, "重做", redo), new(3, "平移", "Space", true),
            new(9, "Shift", "Shift", true), new(10, "Ctrl", "Ctrl", true), new(11, "吸色", "Alt", true),
            new(12, "笔刷 −", "["), new(13, "笔刷 +", "]")
        ];
        yield return new("通用", 0, 0, [], Drawing("Ctrl+Y"));
        yield return new("Photoshop", 1, 0, ["Photoshop"], Drawing("Ctrl+Shift+Z"));
        yield return new("Affinity", 2, 0, ["Affinity", "Photo", "Designer", "Publisher", "AffinityPhoto",
            "AffinityDesigner", "AffinityPublisher"], Drawing("Ctrl+Y"));
        yield return new("Blender", 3, 2, ["blender"],
        [
            new(1, "撤销", "Ctrl+Z"), new(2, "重做", "Ctrl+Shift+Z"), new(3, "旋转", "MouseMiddle", true),
            new(9, "平滑", "Shift", true), new(10, "反向", "Ctrl", true), new(7, "右键", "MouseRight"),
            new(6, "取消", "Esc")
        ], "Ctrl+Z");
    }

    private void OnForeground(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == Environment.ProcessId) return;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            Follow(p.ProcessName);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException)
        {
            // The foreground process may have exited or changed before the callback ran.
        }
    }

    public void Dispose()
    {
        if (_hook != 0) UnhookWinEvent(_hook);
        _hook = 0;
    }

    private delegate void WinEventProc(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] private static extern nint SetWinEventHook(uint min, uint max, nint module,
        WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
}
