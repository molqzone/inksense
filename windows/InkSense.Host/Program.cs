using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using SkiaSharp;

namespace InkSense.Host;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
}

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var panel = new Studio();
            desktop.MainWindow = panel;
            bool quitting = false;
            panel.Closing += (_, e) => { if (!quitting) { e.Cancel = true; panel.Hide(); } };
            void Show() { panel.Show(); panel.WindowState = WindowState.Normal; panel.Activate(); }
            void Exit()
            {
                quitting = true;
                desktop.Shutdown();
            }
            NativeMenuItem ActionItem(string label, Action action)
            {
                var item = new NativeMenuItem(label);
                item.Click += (_, _) => action();
                return item;
            }
            var offline = Logo(false);
            var online = Logo(true);
            var tray = new TrayIcon
            {
                Icon = offline,
                ToolTipText = "InkSense",
                IsVisible = true,
                Menu = new NativeMenu
                {
                    Items =
                    {
                        ActionItem("打开工作室", Show),
                        ActionItem("切换镜像 / 扩展屏", panel.ToggleDisplay),
                        ActionItem("暂停 / 恢复输入", panel.TogglePause),
                        new NativeMenuItemSeparator(),
                        ActionItem("退出 InkSense", Exit)
                    }
                }
            };
            tray.Clicked += (_, _) => Show();
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            panel.Icon = offline;
            panel.OnlineChanged += connected => tray.Icon = connected ? online : offline;
            desktop.Exit += (_, _) =>
            {
                quitting = true;
                panel.Shutdown();
                tray.Dispose();
            };

            // A local render check never starts ADB or accepts network traffic.
            if (desktop.Args is ["--render", var file])
            {
                panel.WindowStartupLocation = WindowStartupLocation.Manual;
                panel.Position = new PixelPoint(-12000, -12000);
                panel.ShowActivated = false;
                panel.Show();
                DispatcherTimer.RunOnce(() =>
                {
                    using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(
                        new PixelSize((int)panel.Bounds.Width, (int)panel.Bounds.Height));
                    image.Render(panel);
                    image.Save(file);
                    Exit();
                }, TimeSpan.FromMilliseconds(700));
            }
            else
            {
                try { panel.Start(); }
                catch (Exception e) { panel.Warn("监听失败 · " + e.Message); }
                if (desktop.Args?.Contains("--tray") == true) desktop.MainWindow = null;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static WindowIcon Logo(bool connected)
    {
        using var image = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColors.Transparent);
        using var ink = new SKPaint { IsAntialias = true, Color = new SKColor(21, 25, 34) };
        canvas.DrawRoundRect(1, 1, 62, 62, 14, 14, ink);
        ink.Color = new SKColor(242, 244, 248);
        using var nib = SKPath.ParseSvgPathData("M10 54L18 28L36 12L52 28L36 46L10 54Z");
        canvas.DrawPath(nib, ink);
        ink.Color = new SKColor(21, 25, 34);
        canvas.DrawCircle(28, 36, 5, ink);
        ink.StrokeWidth = 3;
        canvas.DrawLine(28, 36, 10, 54, ink);
        if (connected)
        {
            ink.Color = new SKColor(88, 166, 255);
            canvas.DrawCircle(52, 52, 10, ink);
        }
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(new byte[] { 0,0,1,0,1,0,64,64,0,0,1,0,32,0 });
        w.Write((int)png.Size);
        w.Write(22);
        png.SaveTo(stream);
        stream.Position = 0;
        return new WindowIcon(stream);
    }
}
