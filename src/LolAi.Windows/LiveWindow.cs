using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LolAi.Windows;

// Default app window: loads data, then starts the live overlay automatically. Uses OpenAI when
// OPENAI_API_KEY is set (launching the app is the opt-in), otherwise the free rule-based mode.
// The screenshot/offline analysis UI is only opened with --offline.
internal sealed class LiveWindow : Window
{
    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(230, 232, 236));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(150, 160, 172));
    static readonly Brush Good = new SolidColorBrush(Color.FromRgb(110, 200, 130));
    static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(240, 190, 90));

    readonly AppServices services = new();
    readonly CancellationTokenSource life = new();
    readonly TextBlock setup = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock status = new() { Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock notice = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly Button toggle = new() { Content = "暂停", Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
    LiveHost? live;

    public LiveWindow()
    {
        Title = "LOL-AI 海克斯助手";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        Background = new SolidColorBrush(Color.FromRgb(14, 20, 28));
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "LOL-AI 海克斯助手", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brushes.Wheat });
        panel.Children.Add(setup);
        panel.Children.Add(status);
        panel.Children.Add(notice);
        panel.Children.Add(toggle);
        panel.Children.Add(new TextBlock
        {
            Text = "进入海克斯大乱斗（无边框模式）。选牌时右上角显示推荐与出装。\n" +
                   "点击海克斯牌后会自动记录；如有误按 Alt+Shift+1/2/3/4 更正（从左数） · Alt+Shift+I 刷新出装 · Alt+Shift+S 保存截图 · Alt+Shift+F10 关闭悬浮框",
            Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), FontSize = 12
        });
        Content = panel;
        toggle.Click += (_, _) => { if (live is null) Start(); else live.Stop(); };
        Loaded += async (_, _) => await InitializeAsync();
        Closed += (_, _) =>
        {
            live?.Stop();
            life.Cancel();
            services.Dispose();
        };
    }

    async Task InitializeAsync()
    {
        status.Text = "正在准备 OCR 和海克斯资料（首次约需 1 分钟）…";
        await Task.Run(services.InitRecognizer);
        try
        {
            var warnings = await services.LoadCatalogAsync(new Progress<string>(m => status.Text = m), life.Token);
            if (warnings.Length > 0) notice.Text = string.Join(" ", warnings);
        }
        catch (OperationCanceledException) { return; }
        var c = services.Catalog!;
        setup.Text = $"版本 {c.Data.Patch} · {c.Augments.Count} 个海克斯 · " +
            (services.Recognizer is null ? "OCR 不可用" : "OCR 就绪") + " · " +
            (services.OpenAiAnalyzer is null ? "AI：规则演示（未设置 OPENAI_API_KEY）" : $"AI：OpenAI {services.OpenAi!.Model}");
        if (services.Recognizer is null)
        {
            status.Text = "未安装简体中文 OCR：" + services.RecognizerError;
            status.Foreground = Warn;
            return;
        }
        Start();
    }

    void Start()
    {
        var analyzer = services.OpenAiAnalyzer ?? services.DemoAnalyzer;
        var items = services.OpenAiItems ?? services.DemoItems;
        try { live = new LiveHost(services, analyzer, items, life.Token); }
        catch (InvalidOperationException e) { status.Text = e.Message; status.Foreground = Warn; return; }
        live.Status += text => Dispatcher.BeginInvoke(() => { status.Text = text; status.Foreground = Ink; });
        live.Message += text => Dispatcher.BeginInvoke(() => notice.Text = text);
        live.Stopped += () => Dispatcher.BeginInvoke(() =>
        {
            live = null;
            toggle.Content = "开始";
            status.Text = "已暂停。点击“开始”继续。";
            status.Foreground = Muted;
        });
        toggle.Content = "暂停";
        toggle.IsEnabled = true;
        status.Text = "运行中 · 等待对局…";
        status.Foreground = Good;
    }
}
