using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using InkSense.Host.Input;

namespace InkSense.Host;

public partial class Studio
{
    private void Form(string title, Control[] fields, Action save, Action? remove = null)
    {
        var dialog = new Window
        {
            Title = title, Width = 400, CanResize = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = new StackPanel { Margin = new Thickness(22), Spacing = 12 };
        foreach (var field in fields) body.Children.Add(field);
        var error = new TextBlock { Foreground = Brush.Parse("#D29922"), TextWrapping = TextWrapping.Wrap };
        body.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        void Add(string label, Action apply)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) =>
            {
                try { apply(); dialog.Close(); }
                catch (Exception e) { error.Text = e.Message; }
            };
            buttons.Children.Add(button);
        }
        Add("保存并锁定预设", save);
        Add("取消", () => { });
        if (remove != null) Add("移除", remove);
        body.Children.Add(buttons);
        dialog.Content = body;
        _ = dialog.ShowDialog(this);
    }

    private void Edit(AppProfile profile, Shortcut? old)
    {
        var label = new TextBox { Text = old?.Label, Watermark = "按键短标签" };
        var keys = new TextBox { Text = old?.Keys, Watermark = "例如 Ctrl+Shift+Z 或 MouseMiddle" };
        var mode = new ComboBox { ItemsSource = new[] { "点按", "按住", "切换" },
            SelectedIndex = old?.Hold == true ? 1 : old?.Toggle == true ? 2 : 0 };
        Form("编辑快捷键 · " + profile.Name,
            [new TextBlock { Text = "平板标签" }, label, new TextBlock { Text = "按键组合" }, keys, mode],
            () =>
            {
                var slots = profile.Slots.ToList();
                byte id = old?.Command ?? (byte)Enumerable.Range(100, 156).First(i => slots.All(x => x.Command != i));
                var slot = new Shortcut(id, label.Text?.Trim() ?? "", keys.Text?.Trim() ?? "",
                    mode.SelectedIndex == 1, mode.SelectedIndex == 2);
                if (old == null) slots.Add(slot); else slots[slots.IndexOf(old)] = slot;
                Router.Save(profile with { Slots = slots.ToArray() });
            }, old == null ? null : () => Router.Save(profile with { Slots = profile.Slots.Where(s => s != old).ToArray() }));
    }

    private void AddShortcut(object? s, RoutedEventArgs e)
    {
        if (Router.Current.Slots.Length >= 12) { Warn("每个预设最多显示 12 个按钮"); return; }
        Edit(Router.Current, null);
    }

    private void NewProfile(object? s, RoutedEventArgs e)
    {
        var baseProfile = Router.Current;
        var name = new TextBox { Watermark = "预设名称" };
        var exe = new TextBox { Watermark = "例如 krita.exe" };
        Form("从当前预设创建", [name, new TextBlock { Text = "自动匹配的进程名，以逗号分隔" }, exe], () =>
        {
            int id = Enumerable.Range(4, 252).First(n => Router.All.All(p => p.Id != n));
            Router.Save(baseProfile with
            {
                Name = name.Text?.Trim() ?? "", Id = (byte)id,
                ProcessNames = (exe.Text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            });
        });
    }

    private async void Import(object? s, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "导入预设 · 相同编号将被替换", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (files.Count == 0) return;
            await using var data = await files[0].OpenReadAsync();
            if (data.Length > 64 * 1024) throw new InvalidDataException("文件超过 64 KB");
            using var reader = new StreamReader(data);
            Router.Import(await reader.ReadToEndAsync());
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    private async Task SaveFile(string name, string text)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = name });
            if (file == null) return;
            await using var data = await file.OpenWriteAsync();
            data.SetLength(0);
            await using var writer = new StreamWriter(data);
            await writer.WriteAsync(text);
        }
        catch (Exception ex) { Warn(ex.Message); }
    }
    private async void Export(object? s, RoutedEventArgs e) => await SaveFile("InkSense.json", Router.Export());
    private async void ExportLog(object? s, RoutedEventArgs e) => await SaveFile("InkSense.log", Metrics.Text + "\n" + _host.Logs);
}
