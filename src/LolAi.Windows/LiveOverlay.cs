using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Windows;

// Click-through, non-activating, topmost overlay pinned to the top-right of the game client area.
// Excluded from screen capture where supported so it never feeds back into recognition.
// Hotkeys: Alt+Shift+1..4 record the picked card, Alt+Shift+S save the current frame, Alt+Shift+F10 close.
internal sealed class LiveOverlay : Window, ILiveView
{
    const int GwlExStyle = -20, WsExTransparent = 0x20, WsExNoActivate = 0x08000000, WsExToolWindow = 0x80;
    const int WmHotkey = 0x0312, ModAltShift = 0x0001 | 0x0004 | 0x4000;
    const int HotkeyClose = 10, HotkeySave = 11, HotkeyItems = 12, HotkeyHide = 13, HotkeyPick = 1;   // pick ids 1..4
    public const byte BackgroundAlpha = 150;
    // Alt+Shift+H: hide/show the panel (opacity only, so hotkeys and updates keep working).
    public bool UserHidden { get; private set; }
    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(235, 236, 240));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(165, 172, 182));
    static readonly Brush Gold = new SolidColorBrush(Color.FromRgb(240, 200, 100));
    static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(240, 170, 80));

    readonly StackPanel content = new();
    readonly Func<string, Task<BitmapImage?>> icon;
    readonly Func<int, Task<BitmapImage?>> itemIcon;
    HwndSource? source;
    readonly List<int> hotkeys = [];
    LiveViewState? lastState;

    public event Action<int>? PickRequested;
    public event Action<int, int>? ManualPickRequested;   // round, 1-based card index (overlay button)
    bool clickable;
    public event Action? SaveFrameRequested;
    public event Action? ItemsRequested;
    public IntPtr Handle { get; private set; }

    public LiveOverlay(Func<string, Task<BitmapImage?>> icon, Func<int, Task<BitmapImage?>> itemIcon)
    {
        this.icon = icon;
        this.itemIcon = itemIcon;
        Title = "LOL-AI 实时悬浮框";
        Width = 330;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        Visibility = Visibility.Hidden;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(BackgroundAlpha, 14, 20, 30)),   // ~60% opaque: game stays visible
            BorderBrush = new SolidColorBrush(Color.FromArgb(160, 200, 170, 90)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Child = content
        };
        SourceInitialized += (_, _) =>
        {
            Handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(Handle, GwlExStyle, GetWindowLong(Handle, GwlExStyle) | WsExTransparent | WsExNoActivate | WsExToolWindow);
            // WDA_EXCLUDEFROMCAPTURE (Windows 10 2004+), best effort; LOLAI_OVERLAY_CAPTURABLE=1 disables it for screenshots/tests.
            if (Environment.GetEnvironmentVariable("LOLAI_OVERLAY_CAPTURABLE") != "1") SetWindowDisplayAffinity(Handle, 0x11);
            source = HwndSource.FromHwnd(Handle);
            source?.AddHook(Hook);
            Register(HotkeyClose, 0x79);              // F10
            Register(HotkeySave, 0x53);               // S
            Register(HotkeyItems, 0x49);              // I
            Register(HotkeyHide, 0x48);               // H
            for (var i = 0; i < AugmentSession.MaxOptions; i++) Register(HotkeyPick + i, (uint)(0x31 + i));   // 1..4
        };
        Closed += (_, _) =>
        {
            foreach (var id in hotkeys) UnregisterHotKey(Handle, id);
            source?.RemoveHook(Hook);
        };
    }

    public void EnsureCreated() => new WindowInteropHelper(this).EnsureHandle();

    void Register(int id, uint key)
    {
        if (RegisterHotKey(Handle, id, ModAltShift, key)) hotkeys.Add(id);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;
        var id = wParam.ToInt32();
        handled = true;
        if (id == HotkeyClose) Close();
        else if (id == HotkeySave) SaveFrameRequested?.Invoke();
        else if (id == HotkeyItems) ItemsRequested?.Invoke();
        else if (id == HotkeyHide) { UserHidden = !UserHidden; Opacity = UserHidden ? 0 : 1; SetClickable(!UserHidden && lastState?.Manual is not null); }
        else if (id >= HotkeyPick && id < HotkeyPick + AugmentSession.MaxOptions) PickRequested?.Invoke(id - HotkeyPick + 1);
        return IntPtr.Zero;
    }

    public void Update(LiveViewState state)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Update(state)); return; }
        if (state == lastState) return;
        lastState = state;
        if (!state.Visible || state.GameRect is not { } game)
        {
            if (IsVisible) Hide();
            return;
        }
        Render(state);
        // Click-through except while record buttons are shown (still non-activating: the game keeps focus).
        SetClickable(state.Manual is not null && !UserHidden);
        if (!IsVisible) Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Place(game));
    }

    // Development: render the panel for `state` over a background (a screenshot, or a synthetic bright scene)
    // at the live position, and save a PNG to check readability and how much of the view it covers.
    public static void RenderPreview(LiveViewState state, string? background, string output)
    {
        var overlay = new LiveOverlay(_ => Task.FromResult<BitmapImage?>(null), _ => Task.FromResult<BitmapImage?>(null));
        overlay.Render(state);
        var panel = (Border)overlay.Content;
        overlay.Content = null;
        panel.Width = overlay.Width;
        int w = 1920, h = 1080;
        var canvas = new Canvas();
        if (background is not null)
        {
            var img = new BitmapImage(new Uri(Path.GetFullPath(background)));
            w = img.PixelWidth; h = img.PixelHeight;
            canvas.Children.Add(new Image { Source = img, Width = w, Height = h });
        }
        else
        {
            // Bright, busy synthetic scene: the worst case for a translucent panel.
            canvas.Background = new LinearGradientBrush(Color.FromRgb(120, 170, 90), Color.FromRgb(235, 225, 190), 30);
            var rng = new Random(7);
            for (var i = 0; i < 400; i++)
                canvas.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = rng.Next(10, 60), Height = rng.Next(10, 60),
                    Fill = new SolidColorBrush(Color.FromRgb((byte)rng.Next(150, 256), (byte)rng.Next(150, 256), (byte)rng.Next(100, 256))),
                    RenderTransform = new TranslateTransform(rng.Next(w), rng.Next(h))
                });
        }
        canvas.Width = w; canvas.Height = h;
        panel.Measure(new Size(overlay.Width, double.PositiveInfinity));
        Canvas.SetLeft(panel, w - overlay.Width - Math.Max(12, w / 100));
        Canvas.SetTop(panel, (int)(h * 0.12));
        canvas.Children.Add(panel);
        canvas.Measure(new Size(w, h));
        canvas.Arrange(new Rect(0, 0, w, h));
        canvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(output);
        encoder.Save(file);
    }

    void SetClickable(bool on)
    {
        if (Handle == IntPtr.Zero || on == clickable) return;
        clickable = on;
        var style = GetWindowLong(Handle, GwlExStyle);
        SetWindowLong(Handle, GwlExStyle, on ? style & ~WsExTransparent : style | WsExTransparent);
    }

    void Place(PixelRect game)
    {
        if (Handle == IntPtr.Zero || !GetWindowRect(Handle, out var r)) return;
        var width = r.Right - r.Left;
        var x = game.Right - width - Math.Max(12, game.Width / 100);
        var y = game.Y + (int)(game.Height * 0.12);
        SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, x, y, 0, 0, 0x0001 | 0x0010 /* NOSIZE | NOACTIVATE */);
    }

    // Glanceable layout (owner: "游戏当中没时间读"): the pick with its icon, one short reason, the other
    // cards on one line, items as one row of icons. Hotkeys are documented, not shown.
    void Render(LiveViewState s)
    {
        content.Children.Clear();
        var top = s.Cards.FirstOrDefault(c => c.Rank == 1);
        if (s.Recommendation is not null && top is not null)
        {
            var row = new DockPanel();
            var image = new Image { Width = 40, Height = 40, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(image, Dock.Left);
            row.Children.Add(image);
            _ = LoadIconAsync(image, top.Id);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Text("选 " + s.Recommendation + (s.Busy ? " ⏳" : ""), 20, Gold, bold: true, top: 0));
            if (!string.IsNullOrWhiteSpace(s.Basis)) text.Children.Add(Text(Clip(s.Basis!, 24), 13, Ink));
            row.Children.Add(text);
            content.Children.Add(row);
            var others = s.Cards.Where(c => c != top).OrderBy(c => c.Rank ?? 99).Select(c => c.Name).ToArray();
            if (others.Length > 0) content.Children.Add(Text("其次 " + string.Join(" › ", others), 11.5, Muted, top: 4));
            if (s.Reroll is { } reroll) content.Children.Add(Text("↻ 都不理想，可重随 " + reroll, 12.5, Warn, bold: true, top: 3));
        }
        else if (s.Cards.Length > 0 || s.Busy)
            content.Children.Add(Text((s.Busy ? "分析中 ⏳ " : "") + string.Join(" · ", s.Cards.Select(c => c.Name)), 13, Ink, top: 0));
        if (s.Warnings.FirstOrDefault() is { } w) content.Children.Add(Text("⚠ " + Clip(w, 24), 11.5, Warn));
        if (s.Items is { Length: > 0 } items)
        {
            var bar = new WrapPanel { Margin = new Thickness(0, s.Recommendation is null ? 0 : 8, 0, 0) };
            bar.Children.Add(Text("出装", 12, Brushes.Wheat, bold: true, top: 4));
            var rank = 0;
            foreach (var item in items)
            {
                var cell = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
                var image = new Image { Width = 24, Height = 24, Margin = new Thickness(0, 0, 4, 0) };
                cell.Children.Add(image);
                _ = LoadItemIconAsync(image, item.Id);
                cell.Children.Add(Text(item.Name, 12, ++rank == 1 ? Gold : Ink, bold: rank == 1, top: 3));
                bar.Children.Add(cell);
            }
            content.Children.Add(bar);
            if (!string.IsNullOrWhiteSpace(s.ItemBasis)) content.Children.Add(Text("↳ " + Clip(s.ItemBasis!, 34), 11.5, Muted, top: 2));
        }
        if (s.Boots is { } boots)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(Text("鞋", 12, Brushes.Wheat, bold: true, top: 3));
            var image = new Image { Width = 20, Height = 20, Margin = new Thickness(8, 0, 4, 0) };
            row.Children.Add(image);
            _ = LoadItemIconAsync(image, boots.Id);
            row.Children.Add(Text(boots.Name + (string.IsNullOrWhiteSpace(boots.Reason) ? "" : " · " + Clip(boots.Reason, 12)), 12, Ink, top: 2));
            content.Children.Add(row);
        }
        else if (s.BootsNote is { } note) content.Children.Add(Text("鞋 暂不出 · " + Clip(note, 20), 12, Muted, top: 4));
        if (s.Tactics is { } tactics) content.Children.Add(Text("⚔ " + Clip(tactics, 34), 12.5, Ink, bold: true, top: 5));
        if (s.Manual is { } manual)
        {
            content.Children.Add(Text(manual.Correction ? $"已记录 {manual.Recorded} · 记错了？点实际所选：" : $"第 {manual.Round} 轮选了哪个？点一下记录：",
                12, Warn, bold: true, top: 6));
            var buttons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            for (var i = 0; i < manual.Names.Length; i++)
            {
                var index = i + 1;
                var chosen = manual.Correction && manual.Names[i] == manual.Recorded;
                var button = new Border
                {
                    Background = new SolidColorBrush(chosen ? Color.FromArgb(220, 120, 95, 40) : Color.FromArgb(220, 40, 55, 75)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(200, 200, 170, 90)), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(0, 3, 6, 0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Child = new TextBlock { Text = $"{index} {manual.Names[i]}", FontSize = 12.5, Foreground = Ink }
                };
                var round = manual.Round;
                button.MouseLeftButtonUp += (_, e) => { e.Handled = true; ManualPickRequested?.Invoke(round, index); };
                buttons.Children.Add(button);
            }
            content.Children.Add(buttons);
        }
        if (content.Children.Count == 0) content.Children.Add(Text(s.Busy ? s.Status + " ⏳" : s.Header, 12, Muted, top: 0));
    }

    static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    async Task LoadItemIconAsync(Image image, int id)
    {
        try { image.Source = await itemIcon(id); } catch (Exception) { /* text remains */ }
    }

    async Task LoadIconAsync(Image image, string id)
    {
        try { image.Source = await icon(id); } catch (Exception) { /* text remains */ }
    }

    static string Short(string s) => s.Length <= 48 ? s : s[..48] + "…";

    static TextBlock Text(string s, double size, Brush brush, bool bold = false, double top = 1) => new()
    {
        Text = s, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Margin = new Thickness(0, top, 0, 1),
        // Dark outline keeps text readable over bright scenes through the translucent panel.
        Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 3, ShadowDepth = 0, Opacity = 0.9 }
    };

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
