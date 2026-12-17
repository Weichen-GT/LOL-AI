using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using LolAi.Core;

namespace LolAi.Windows;

internal sealed class Overlay : Window
{
    const int GwlExStyle = -20, WsExTransparent = 0x20, WsExNoActivate = 0x08000000;
    const int WmHotkey = 0x0312, HotkeyId = 1;
    readonly CancellationTokenSource stop = new();
    readonly StackPanel content = new();
    readonly AssetCatalog assets = new();
    HwndSource? source;
    bool hotkeyRegistered;

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    public Overlay()
    {
        Title = "LOL-AI — offline demo";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        var border = new Border {
            Background = new SolidColorBrush(Color.FromArgb(225, 18, 25, 34)),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = content
        };
        Content = border;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = area.Top + 70;
        SourceInitialized += (_, _) => {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExTransparent | WsExNoActivate);
            source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(Hook);
            hotkeyRegistered = RegisterHotKey(hwnd, HotkeyId, 0x0001 | 0x0004 | 0x4000, 0x79);
        };
        Loaded += async (_, _) => await ShowDemoAsync();
        Closed += (_, _) => {
            stop.Cancel();
            if (source != null) {
                if (hotkeyRegistered) UnregisterHotKey(source.Handle, HotkeyId);
                source.RemoveHook(Hook);
            }
        };
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId) { handled = true; Close(); }
        return IntPtr.Zero;
    }

    TextBlock Text(string text, bool heading = false) => new() {
        Text = text, Foreground = heading ? Brushes.Wheat : Brushes.WhiteSmoke,
        FontSize = heading ? 15 : 13, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 3, 0, 3)
    };

    async Task ShowDemoAsync()
    {
        content.Children.Add(Text("LOL-AI · 离线演示", true));
        content.Children.Add(Text("演示数据，未连接游戏。"));
        content.Children.Add(Text(hotkeyRegistered ? "Alt + Shift + F10 关闭" : "从任务栏关闭窗口"));
        var status = Text("正在加载游戏资料…");
        content.Children.Add(status);
        var session = Demo.Session;
        try {
            await assets.LoadAsync(stop.Token);
            status.Text = $"NA 资料版本: {assets.Version}";
        } catch (OperationCanceledException) { return; }
          catch (Exception) { status.Text = "资料加载失败；显示基础文本。"; }
        if (stop.IsCancellationRequested) return;

        content.Children.Add(Text("海克斯 · 演示比较", true));
        content.Children.Add(Text("Escape Plan / Leg Day / Infernal Soul"));
        content.Children.Add(Text("护盾 / 移速 / 额外伤害（示例分类）"));
        content.Children.Add(Text("装备 · 示例已购", true));
        foreach (var id in session.Self?.ItemIds ?? Array.Empty<int>()) {
            var (name, file) = assets.Item(id);
            await AddRowAsync(name, "item", file);
        }
        content.Children.Add(Text("敌方英雄 · 示例阵容", true));
        foreach (var player in session.Enemies) {
            var (name, file) = assets.Champion(player.RawChampion, player.Champion);
            await AddRowAsync(name, "champion", file);
        }
    }

    async Task AddRowAsync(string name, string kind, string file)
    {
        if (stop.IsCancellationRequested) return;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        var image = new Image { Width = 28, Height = 28, Margin = new Thickness(0, 0, 8, 0) };
        row.Children.Add(image);
        row.Children.Add(Text(name));
        content.Children.Add(row);
        try { image.Source = await assets.IconAsync(kind, file, stop.Token); }
        catch (Exception) { /* Text remains available if icon is missing. */ }
    }
}
