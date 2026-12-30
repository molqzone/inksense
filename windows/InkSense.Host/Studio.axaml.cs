using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using InkSense.Host.Input;
using Microsoft.Win32;
using QRCoder;

namespace InkSense.Host;

public partial class Studio : Window
{
    private readonly HostService _host;
    private readonly InputEngine _input;
    private readonly string _file;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ProfileRouter Router => _input.Profiles;
    private MonitorInfo[] _screens = [];
    private bool _sync, _online;
    private long _bytes, _frames, _samples;
    private CapturePlan? _shown;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public event Action<bool>? OnlineChanged;
    private sealed record Settings(int Theme, float[] Curve, int Smooth, int Quality, bool Still, string Monitor,
        bool ResumeVirtual = false);

    public Studio()
    {
        InitializeComponent();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InkSense");
        _input = new InputEngine();
        var first = Displays.List().FirstOrDefault() ?? throw new InvalidOperationException("未找到活动显示器");
        _host = new HostService(_input, new(first, 60, 40_000_000, true, false), folder);
        _file = Path.Combine(folder, "studio.json");
        Computer.Text = Environment.MachineName;
        Generate.IsEnabled = false;
        ThemeChoice.ItemsSource = new[] { "Linear Obsidian", "Pure Black", "Crisp Paper" };
        Smoothing.ItemsSource = new[] { "关闭", "轻度", "中度" };
        Quality.ItemsSource = new[] { "自动平衡 · 60 fps", "清晰优先 · 60 fps", "流畅 · 120 fps" };
        Touch.ItemsSource = new[] { "原生多指触控", "手势快捷键", "仅笔防误触" };
        var config = new Settings(0, [0, .25f, .5f, .75f, 1], 1, 0, true, "");
        if (File.Exists(_file))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file));
                if (saved is { Theme: >= 0 and <= 2, Curve.Length: 5, Smooth: >= 0 and <= 2, Quality: >= 0 and <= 2 })
                {
                    _input.ConfigurePen(saved.Curve, saved.Smooth);
                    config = saved;
                }
            }
            catch (Exception e) { Warn(e.Message); }
        }
        ThemeChoice.SelectedIndex = config.Theme;
        ApplyTheme();
        Smoothing.SelectedIndex = _input.NativePen ? config.Smooth : 0;
        Smoothing.IsEnabled = _input.NativePen;
        Quality.SelectedIndex = config.Quality;
        Refine.IsChecked = config.Still;
        Curve.Set(config.Curve);
        ApplyPen();
        LoadScreens();
        var monitor = _screens.FirstOrDefault(s => s.Name == config.Monitor) ?? _host.Plan.Monitor;
        _host.SetPlan(_host.Plan with { Monitor = monitor, Extended = monitor.IsVirtual });
        _host.ResumeVirtual = config.ResumeVirtual || monitor.IsVirtual;
        ApplyVideo();
        SyncDisplay();
        SyncProfile();
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            Startup.IsChecked = key?.GetValue("InkSense") != null;

        Curve.Adjusted += ApplyPen;
        Smoothing.SelectionChanged += (_, _) => ApplyPen();
        Preview.IsCheckedChanged += (_, _) =>
        {
            _input.Preview = Preview.IsChecked == true;
            PadTip.IsVisible = !_input.Preview;
            Pad.Clear();
        };
        ThemeChoice.SelectionChanged += (_, _) => ApplyTheme();
        Startup.IsCheckedChanged += (_, _) => Try(() =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (Startup.IsChecked == true) key.SetValue("InkSense", $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue("InkSense", false);
        });
        Quality.SelectionChanged += (_, _) => Try(ApplyVideo);
        Refine.IsCheckedChanged += (_, _) => { if (!_sync) Try(ApplyVideo); };
        ScreensList.SelectionChanged += (_, _) =>
        {
            if (_sync || ScreensList.SelectedIndex < 0) return;
            var target = _screens[ScreensList.SelectedIndex];
            _host.ResumeVirtual = target.IsVirtual;
            Try(() => _host.SetPlan(_host.Plan with { Monitor = target, Extended = target.IsVirtual }));
            SyncDisplay();
        };
        Wifi.IsCheckedChanged += (_, _) =>
        {
            Try(() => _host.EnableWifi(Wifi.IsChecked == true));
            Wifi.IsChecked = _host.Wifi;
            Generate.IsEnabled = _host.Wifi;
            if (_host.Wifi && _host.Code == null) _host.GenerateCode();
            UpdateCode();
        };
        Router.Changed += () => Dispatcher.UIThread.Post(SyncProfile);
        Profiles.SelectionChanged += (_, _) =>
        {
            if (!_sync && Profiles.SelectedItem is string name) Router.Select(name);
        };
        Follow.IsCheckedChanged += (_, _) => { if (!_sync) Router.Locked = Follow.IsChecked != true; };
        Touch.SelectionChanged += (_, _) =>
        {
            if (!_sync && Touch.SelectedIndex >= 0)
                Try(() => Router.Save(Router.Current with { TouchPolicy = (byte)Touch.SelectedIndex }));
        };
        _input.Sampled += point =>
        {
            if (!_input.Preview) return;
            Dispatcher.UIThread.Post(() =>
            {
                Pressure.Text = $"{point.TiltX}°  {point.TiltY}°    {point.Pressure:P0}";
                Pad.Draw(point);
            });
        };
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        Update();
    }

    internal void Start()
    {
        _save = true;
        _host.Start();
    }

    private bool _save;
    internal void Shutdown()
    {
        _timer.Stop();
        if (_save) Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(new Settings(ThemeChoice.SelectedIndex, Curve.Values,
                Smoothing.SelectedIndex, Quality.SelectedIndex, _host.Plan.Still, _host.Plan.Monitor.Name,
                _host.ResumeVirtual)));
        });
        _host.Dispose();
        _input.Dispose();
    }

    private void ApplyTheme()
    {
        bool light = ThemeChoice.SelectedIndex == 2, black = ThemeChoice.SelectedIndex == 1;
        var app = Application.Current!;
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        void Set(string key, string color) => app.Resources[key] = Brush.Parse(color);
        Set("CanvasBrush", light ? "#FFFFFF" : black ? "#000000" : "#0B0D11");
        Set("WellBrush", light ? "#F3F5F8" : black ? "#0A0A0D" : "#11151C");
        Set("SubBrush", light ? "#475569" : "#949BA6");
        Set("LineBrush", light ? "#200F172A" : "#16FFFFFF");
        Set("AccentBrush", light ? "#1E66D0" : "#58A6FF");
        Curve.InvalidateVisual();
    }

    private void Update()
    {
        var info = _host.Stats();
        string? name = _host.Device;
        var now = name != null;
        if (_online != now) { _online = now; OnlineChanged?.Invoke(now); }
        Dot.Fill = Brush.Parse(now ? _host.Wireless ? "#58A6FF" : "#3FB950" : "#828B9A");
        var fps = Math.Max(0, info.Frames - _frames);
        Status.Text = now ? $"{(_host.Wireless ? "Wi-Fi" : "USB")} · {name} · {fps} fps · {info.Rtt} ms" : "等待 MatePad 连接";
        Hint.Text = $"{_host.DisplayError ?? _host.AdbStatus}    ·    {_input.State}" + (_input.NativePen ? "" : "    ·    未载入 Rust 核心");
        if (_shown != _host.Plan) SyncDisplay();
        if (Pair.IsVisible) UpdateCode();
        if (Telemetry.IsVisible)
        {
            Metrics.Text = $"{fps} fps    {info.Rtt} ms    {Math.Max(0, info.Bytes-_bytes)*.000008:F1} Mbps    " +
                $"{Math.Max(0, info.Samples-_samples)} Hz    {_input.State}\n{info.Details}";
            Logs.Text = _host.Logs;
        }
        (_bytes, _frames, _samples) = (info.Bytes, info.Frames, info.Samples);
    }

    private void ApplyPen() => _input.ConfigurePen(Curve.Values, Smoothing.SelectedIndex);
    private void ApplyVideo()
    {
        int q = Quality.SelectedIndex;
        _host.SetPlan(_host.Plan with
        {
            Fps = (ushort)(q == 2 ? 120 : 60),
            Bitrate = q switch { 1 => 80_000_000u, 2 => 60_000_000u, _ => 40_000_000u },
            Still = Refine.IsChecked == true
        });
    }

    private void LoadScreens()
    {
        _sync = true;
        _screens = Displays.List();
        ScreensList.ItemsSource = _screens.Select((m, i) =>
            $"{(m.IsVirtual ? "虚拟屏" : "显示器")} {i+1}    ·    {m.Width} × {m.Height}    ·    {m.DpiPercent}%").ToArray();
        _sync = false;
    }

    private void SyncDisplay()
    {
        var p = _host.Plan;
        if (_shown?.Extended != p.Extended || !_screens.Contains(p.Monitor)) LoadScreens();
        _shown = p;
        _sync = true;
        ScreensList.SelectedIndex = Array.IndexOf(_screens, p.Monitor);
        Mirror.Classes.Set("selected", !p.Extended);
        Extended.Classes.Set("selected", p.Extended);
        Vdd.IsVisible = p.Extended;
        Refine.IsChecked = p.Still;
        _sync = false;
    }

    private void SyncProfile()
    {
        _sync = true;
        var profile = Router.Current;
        Profiles.ItemsSource = Router.All.Select(x => x.Name).ToArray();
        Profiles.SelectedItem = profile.Name;
        Follow.IsChecked = !Router.Locked;
        Touch.SelectedIndex = profile.TouchPolicy;
        DoubleTap.Text = profile.DoubleTap;
        Slots.Children.Clear();
        foreach (var slot in profile.Slots)
        {
            var grid = new Grid { ColumnDefinitions = new("*,Auto,66") };
            grid.Children.Add(new TextBlock { Text = slot.Label, TextTrimming = TextTrimming.CharacterEllipsis });
            var keys = new TextBlock { Text = slot.Keys, Classes = { "mono", "sub" } };
            var kind = new TextBlock { Text = slot.Hold ? "按住" : slot.Toggle ? "切换" : "点按",
                Classes = { "sub" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            Grid.SetColumn(keys, 1);
            Grid.SetColumn(kind, 2);
            grid.Children.Add(keys);
            grid.Children.Add(kind);
            var button = new Button
            {
                Content = grid, Background = Brushes.Transparent, Padding = new Thickness(0, 6),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
            };
            button.Click += (_, _) => Edit(profile, slot);
            Slots.Children.Add(button);
        }
        _sync = false;
    }

    public void Warn(string text) { Warning.Text = text; Warning.IsVisible = true; _host.Log(text); }
    private void Try(Action action)
    {
        try { Warning.IsVisible = false; action(); }
        catch (Exception e) { Warn(e.Message); }
    }

    private void UpdateCode()
    {
        var code = _host.Wifi ? _host.Code : null;
        if (Code.Text == (code ?? "------")) return;
        Code.Text = code ?? "------";
        (Qr.Source as IDisposable)?.Dispose();
        Qr.Source = null;
        if (code == null) return;
        using var stream = new MemoryStream(PngByteQRCodeHelper.GetQRCode(code, QRCodeGenerator.ECCLevel.M, 6));
        Qr.Source = new Bitmap(stream);
    }

    public void TogglePause()
    {
        _input.Paused = !_input.Paused;
        Pause.Content = _input.Paused ? "恢复输入" : "暂停输入";
    }
    public void ToggleDisplay() => Mode(!_host.Plan.Extended);
    private void Mode(bool extended)
    {
        Try(() => _host.Display(2, extended ? (byte)1 : (byte)0));
        SyncDisplay();
        Vdd.IsVisible = extended;
    }
    private void OnPause(object? s, RoutedEventArgs e) => TogglePause();
    private void ShowPair(object? s, RoutedEventArgs e) => Pair.IsVisible = !Pair.IsVisible;
    private void OnCode(object? s, RoutedEventArgs e) { _host.GenerateCode(); UpdateCode(); }
    private void OnForget(object? s, RoutedEventArgs e) => Try(() => { _host.Forget(); UpdateCode(); });
    private void OnMirror(object? s, RoutedEventArgs e) => Mode(false);
    private void OnExtended(object? s, RoutedEventArgs e) => Mode(true);
    private void Landscape(object? s, RoutedEventArgs e) => Try(() => _host.Display(1, 0));
    private void Portrait(object? s, RoutedEventArgs e) => Try(() => _host.Display(1, 1));
    private void Driver(object? s, RoutedEventArgs e) => Open("https://github.com/VirtualDrivers/Virtual-Display-Driver/releases");
    private void DisplaySettings(object? s, RoutedEventArgs e) => Open("ms-settings:display");
    private void Open(string url) => Try(() => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }));
    private void RefreshScreens(object? s, RoutedEventArgs e) => Try(() =>
    {
        LoadScreens();
        var m = _screens.FirstOrDefault(x => x.Name == _host.Plan.Monitor.Name) ?? _screens.First();
        _host.SetPlan(_host.Plan with { Monitor = m, Extended = m.IsVirtual });
        SyncDisplay();
    });
    private void Light(object? s, RoutedEventArgs e) => Curve.Set([0, .45f, .70f, .87f, 1]);
    private void Normal(object? s, RoutedEventArgs e) => Curve.Set([0, .25f, .5f, .75f, 1]);
    private void Heavy(object? s, RoutedEventArgs e) => Curve.Set([0, .1f, .3f, .6f, 1]);
    private void Clear(object? s, RoutedEventArgs e) => Pad.Clear();
    private void SaveDoubleTap(object? s, RoutedEventArgs e) => Try(() => Router.Save(Router.Current with { DoubleTap = DoubleTap.Text ?? "" }));
    private void ShowPreferences(object? s, RoutedEventArgs e) => Preferences.IsVisible = !Preferences.IsVisible;
    private void Diagnostics(object? s, RoutedEventArgs e)
    {
        Telemetry.IsVisible = !Telemetry.IsVisible;
        if (Telemetry.IsVisible) Dispatcher.UIThread.Post(() => Telemetry.BringIntoView(), DispatcherPriority.Background);
    }
}
