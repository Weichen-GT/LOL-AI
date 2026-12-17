using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LolAi.Core;
using LolAi.Recognition;
using Microsoft.Win32;

namespace LolAi.Windows;

// Primary offline UI: open a saved screenshot, recognize and correct augment cards, record
// earlier choices, review the de-identified context and explicitly request an analysis.
// It never reads the running game, captures the screen or sends input.
internal sealed class AnalysisWindow : Window
{
    static readonly Brush Panel = new SolidColorBrush(Color.FromRgb(24, 32, 44));
    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(230, 232, 236));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(150, 160, 172));
    static readonly Brush Good = new SolidColorBrush(Color.FromRgb(110, 200, 130));
    static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(240, 190, 90));
    static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(235, 110, 100));

    readonly AppServices services = new();
    readonly CancellationTokenSource life = new();
    CancellationTokenSource? recognizeCts, analyzeCts;
    AugmentSession? session;
    string? imagePath;
    RecognitionReport? report;
    AnalysisContext? pendingContext;
    bool demoScenario;
    ChampionStats? importedStats;
    int? importedUltimateRank;

    // Header
    readonly TextBlock status = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock catalogInfo = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    // Screenshot column
    readonly Image preview = new() { Stretch = Stretch.Fill };
    readonly Canvas overlay = new() { Background = Brushes.Transparent, Cursor = Cursors.Cross };
    readonly Grid imageHost = new();
    readonly TextBlock recognitionInfo = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    readonly Button openButton = new() { Content = "打开截图…" };
    Rectangle? dragRect;
    Point dragStart;
    // Session column
    readonly ComboBox champion = new() { IsEditable = true, IsTextSearchEnabled = true };
    readonly TextBox level = new() { Width = 50 };
    readonly CheckBox fromStart = new() { Content = "从第 1 轮开始记录", IsChecked = true, Foreground = Ink };
    readonly StackPanel history = new();
    readonly TextBox manualRound = new() { Width = 40, Text = "1" };
    readonly ComboBox manualAugment = AugmentBox();
    readonly TextBox roundBox = new() { Width = 40, Text = "1" };
    readonly StackPanel cardsPanel = new();
    readonly List<ComboBox> optionBoxes = [];
    readonly TextBlock sessionInfo = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    readonly ComboBox chosen = new() { MinWidth = 160 };
    readonly TextBox allies = new(), enemies = new(), items = new(), notes = new() { MaxLength = AnalysisContext.MaxNotesLength };
    // Analysis column
    readonly RadioButton useDemo = new() { Content = "演示（规则生成，非 AI，免费）", IsChecked = true, Foreground = Ink, GroupName = "p" };
    readonly RadioButton useOpenAi = new() { Content = "OpenAI（产生 API 费用）", Foreground = Ink, GroupName = "p" };
    readonly CheckBox consent = new() { Content = "我同意将下方去标识化的离线上下文发送给 OpenAI", Foreground = Ink };
    readonly TextBox contextView = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 11 };
    readonly Button analyzeButton = new() { Content = "分析（离线）", FontWeight = FontWeights.Bold };
    readonly Button cancelButton = new() { Content = "取消", IsEnabled = false };
    readonly StackPanel results = new();
    readonly TextBlock usage = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    // Live overlay
    readonly Button liveButton = new() { Content = "开启实时悬浮框", FontWeight = FontWeights.Bold };
    readonly TextBlock liveInfo = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    LiveOverlay? liveOverlay;
    LiveController? live;
    LiveWindowSource? liveSource;
    CancellationTokenSource? liveCts;
    public bool StartLiveOnLoad { get; init; }

    public AnalysisWindow(bool autoInitialize = true)
    {
        Title = "LOL-AI · 海克斯大乱斗离线分析";
        Width = 1400;
        Height = 900;
        MinWidth = 1000;
        MinHeight = 640;
        Background = new SolidColorBrush(Color.FromRgb(14, 20, 28));
        Foreground = Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        Content = BuildLayout();
        if (autoInitialize) Loaded += async (_, _) => await InitializeAsync();
        Closed += (_, _) =>
        {
            liveCts?.Cancel();
            try { liveOverlay?.Close(); } catch (InvalidOperationException) { }
            liveSource?.Dispose();
            life.Cancel();
            recognizeCts?.Cancel();
            analyzeCts?.Cancel();
            services.Dispose();
        };
    }

    UIElement BuildLayout()
    {
        var root = new DockPanel { Margin = new Thickness(12) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock
        {
            Text = "离线分析界面 · 不读取游戏内存、不操作游戏 · 实时悬浮框推荐开发中",
            Foreground = Warn, FontWeight = FontWeights.Bold
        });
        header.Children.Add(catalogInfo);
        header.Children.Add(status);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        grid.Children.Add(Column(0, "1 · 截图识别", ScreenshotColumn()));
        grid.Children.Add(Column(1, "2 · 本局记录与上下文", SessionColumn()));
        grid.Children.Add(Column(2, "3 · 离线分析", AnalysisColumn()));
        root.Children.Add(grid);
        return root;
    }

    static Border Column(int index, string title, UIElement body)
    {
        var stack = new DockPanel();
        var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.Wheat, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(heading, Dock.Top);
        stack.Children.Add(heading);
        stack.Children.Add(body);
        var border = new Border { Background = Panel, CornerRadius = new CornerRadius(6), Padding = new Thickness(10), Margin = new Thickness(index == 0 ? 0 : 6, 0, index == 2 ? 0 : 6, 0), Child = stack };
        Grid.SetColumn(border, index);
        return border;
    }

    UIElement ScreenshotColumn()
    {
        var panel = new DockPanel();
        var buttons = Row(openButton, Btn("演示数据", (_, _) => LoadDemo()), Btn("静态参考浮窗（演示）", (_, _) => new Overlay().Show()));
        openButton.Click += async (_, _) => await OpenScreenshotAsync();
        DockPanel.SetDock(buttons, Dock.Top);
        panel.Children.Add(buttons);
        var hint = new TextBlock
        {
            Text = "支持 PNG/JPEG。识别失败时可在图上拖动框选卡片标题重新识别，或在中间栏手动选择。截图仅在本机处理，不上传。",
            Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4)
        };
        DockPanel.SetDock(hint, Dock.Top);
        panel.Children.Add(hint);
        DockPanel.SetDock(recognitionInfo, Dock.Bottom);
        panel.Children.Add(recognitionInfo);
        imageHost.Children.Add(preview);
        imageHost.Children.Add(overlay);
        overlay.MouseLeftButtonDown += DragStart;
        overlay.MouseMove += DragMove;
        overlay.MouseLeftButtonUp += async (s, e) => await DragEndAsync(e);
        panel.Children.Add(new Border { BorderBrush = Muted, BorderThickness = new Thickness(1), Child = new Viewbox { Child = imageHost, StretchDirection = StretchDirection.Both } });
        return panel;
    }

    UIElement SessionColumn()
    {
        var s = new StackPanel();
        champion.SelectionChanged += (_, _) => OnChampionChanged();
        champion.LostKeyboardFocus += (_, _) => OnChampionChanged();
        s.Children.Add(Row(Label("英雄"), Sized(champion, 170), Label("等级"), level));
        s.Children.Add(Row(fromStart, Btn("新对局", (_, _) => NewSession(true)), Btn("导入对局 JSON…", (_, _) => ImportGameJson())));
        s.Children.Add(Section("已确认的前序海克斯"));
        s.Children.Add(history);
        s.Children.Add(Row(Label("第"), manualRound, Label("轮"), Sized(manualAugment, 170), Btn("手动补录", (_, _) => AddManual())));
        s.Children.Add(Section("当前轮次选项（识别结果可更正）"));
        s.Children.Add(Row(Label("当前第"), roundBox, Label("轮"), Btn("+ 选项", (_, _) => AddOptionRow(null, null, null))));
        s.Children.Add(cardsPanel);
        s.Children.Add(Row(Btn("确认这些选项", (_, _) => ConfirmOptions())));
        s.Children.Add(sessionInfo);
        s.Children.Add(Row(Label("实际选择了"), chosen, Btn("记录选择", (_, _) => RecordChoice())));
        s.Children.Add(Section("其他上下文（可选，不含玩家名称）"));
        s.Children.Add(Field("友方英雄（逗号分隔）", allies));
        s.Children.Add(Field("敌方英雄（逗号分隔）", enemies));
        s.Children.Add(Field("装备 ID（逗号分隔，保留原始 ID）", items));
        s.Children.Add(Field($"相关属性/备注（≤{AnalysisContext.MaxNotesLength} 字）", notes));
        return new ScrollViewer { Content = s, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    UIElement AnalysisColumn()
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = "实时悬浮框（对局中自动识别海克斯并推荐）", Foreground = Brushes.Wheat, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
        liveButton.Click += (_, _) => ToggleLive();
        s.Children.Add(Row(liveButton));
        s.Children.Add(liveInfo);
        s.Children.Add(new TextBlock { Text = "分析提供者（离线与实时共用）", Foreground = Brushes.Wheat, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 4) });
        s.Children.Add(useDemo);
        s.Children.Add(useOpenAi);
        s.Children.Add(consent);
        s.Children.Add(Row(Btn("预览发送内容", (_, _) => PreviewContext()), analyzeButton, cancelButton, Btn("出装建议", async (_, _) => await RecommendItemsAsync())));
        analyzeButton.Click += async (_, _) => await AnalyzeAsync();
        cancelButton.Click += (_, _) => analyzeCts?.Cancel();
        s.Children.Add(contextView);
        s.Children.Add(usage);
        s.Children.Add(results);
        return new ScrollViewer { Content = s, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    async Task InitializeAsync()
    {
        var ai = services.OpenAi;
        useOpenAi.IsEnabled = ai is not null;
        consent.IsEnabled = ai is not null;
        useOpenAi.Content = ai is null ? "OpenAI（未设置 OPENAI__API__KEY，已禁用；OCR 与资料仍可用）" : $"OpenAI · {ai.Model}（产生 API 费用）";
        SetStatus("正在初始化本地 OCR…");
        await Task.Run(services.InitRecognizer);
        if (services.Recognizer is null) SetStatus("OCR 不可用：" + services.RecognizerError, Bad);
        SetStatus("正在加载海克斯资料…");
        try
        {
            var warnings = await services.LoadCatalogAsync(new Progress<string>(m => SetStatus(m)), life.Token);
            var c = services.Catalog!;
            catalogInfo.Text = $"海克斯资料：{c.Data.Patch} · {c.Data.Mode.ToUpperInvariant()} · {c.Data.PrimaryLocale} · {c.Augments.Count} 项" +
                (services.CatalogIsExcerpt ? "（仅示例子集）" : "") + $" · 来源 CommunityDragon · 英雄资料 {(services.ChampionsLoaded ? services.DataDragon.Version : "不可用")}" +
                (services.Recognizer is null ? " · OCR 不可用" : " · OCR：Windows 简体中文");
            var champs = services.ChampionsLoaded
                ? services.DataDragon.Champions.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => $"{x.Name} {x.Key}").ToArray()
                : [.. services.Preferences.Select(p => $"{p.DisplayName} {p.ChampionKey}")];
            champion.ItemsSource = champs;
            var items = Items(c);
            manualAugment.ItemsSource = items;
            foreach (var box in optionBoxes) box.ItemsSource = items;
            SetStatus(warnings.Length > 0 ? string.Join(" ", warnings) : "就绪。打开截图或点击“演示数据”，或开启实时悬浮框。", warnings.Length > 0 ? Warn : Good);
            NewSession(false);
            if (StartLiveOnLoad) ToggleLive();
        }
        catch (OperationCanceledException) { }
    }

    // ---------- Screenshot recognition ----------

    async Task OpenScreenshotAsync()
    {
        var dialog = new OpenFileDialog { Filter = "截图 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg|所有文件|*.*", Title = "选择已保存的海克斯选择截图" };
        if (dialog.ShowDialog(this) != true) return;
        await LoadScreenshotAsync(dialog.FileName);
    }

    async Task LoadScreenshotAsync(string path)
    {
        imagePath = path;
        demoScenario = false;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(imagePath);
            bitmap.EndInit();
            bitmap.Freeze();
            preview.Source = bitmap;
            imageHost.Width = preview.Width = overlay.Width = bitmap.PixelWidth;
            imageHost.Height = preview.Height = overlay.Height = bitmap.PixelHeight;
        }
        catch (Exception e)
        {
            SetStatus($"无法打开图片：{e.Message}", Bad);
            return;
        }
        await RecognizeAsync();
    }

    async Task RecognizeAsync()
    {
        if (imagePath is null || services.Catalog is not { } catalog) return;
        if (services.Recognizer is not { } recognizer) { SetStatus("OCR 不可用，请手动选择选项。" + services.RecognizerError, Warn); return; }
        recognizeCts?.Cancel();
        recognizeCts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var ct = recognizeCts.Token;
        openButton.IsEnabled = false;
        SetStatus("正在本地识别…");
        try
        {
            var path = imagePath;
            report = await Task.Run(() => recognizer.RecognizeAsync(path, catalog, services.AugmentIconPixelsAsync, ct), ct);
            ShowReport(report);
        }
        catch (OperationCanceledException) { }
        catch (NotSupportedException e) { SetStatus(e.Message, Bad); }
        catch (Exception e) { SetStatus($"识别失败：{e.GetBaseException().Message}", Bad); }
        finally { openButton.IsEnabled = true; }
    }

    void ShowReport(RecognitionReport r)
    {
        overlay.Children.Clear();
        ClearOptionRows();
        foreach (var card in r.Cards)
        {
            DrawBox(card.TitleBounds, card.Status == CardStatus.Recognized ? Good : Warn);
            AddOptionRow(card.SuggestedId ?? card.Match.Single?.Id, card, null);
        }
        var recognized = r.Cards.Count(c => c.Status == CardStatus.Recognized);
        recognitionInfo.Text = $"{r.FileName} · {r.Width}x{r.Height} · {r.Cards.Length} 张卡片（{recognized} 张已识别，{r.Cards.Length - recognized} 张需确认）· 用时 {r.TotalMs} ms（OCR {r.OcrMs} ms）" +
            (r.Warnings.Length > 0 ? "\n" + string.Join("\n", r.Warnings) : "");
        SetStatus(r.Cards.Length == 0 ? "未检测到卡片：可框选标题或手动选择。" : "请核对识别结果，必要时更正，然后点击“确认这些选项”。",
            r.Cards.Length == 0 || recognized < r.Cards.Length ? Warn : Good);
    }

    void DrawBox(PixelRect r, Brush brush)
    {
        var rect = new Rectangle { Width = r.Width, Height = r.Height, Stroke = brush, StrokeThickness = Math.Max(2, overlay.Width / 600) };
        Canvas.SetLeft(rect, r.X);
        Canvas.SetTop(rect, r.Y);
        overlay.Children.Add(rect);
    }

    void DragStart(object sender, MouseButtonEventArgs e)
    {
        if (imagePath is null) return;
        dragStart = e.GetPosition(overlay);
        dragRect = new Rectangle { Stroke = Brushes.DeepSkyBlue, StrokeThickness = Math.Max(2, overlay.Width / 600), StrokeDashArray = [4, 2] };
        Canvas.SetLeft(dragRect, dragStart.X);
        Canvas.SetTop(dragRect, dragStart.Y);
        overlay.Children.Add(dragRect);
        overlay.CaptureMouse();
    }

    void DragMove(object sender, MouseEventArgs e)
    {
        if (dragRect is null) return;
        var p = e.GetPosition(overlay);
        Canvas.SetLeft(dragRect, Math.Min(p.X, dragStart.X));
        Canvas.SetTop(dragRect, Math.Min(p.Y, dragStart.Y));
        dragRect.Width = Math.Abs(p.X - dragStart.X);
        dragRect.Height = Math.Abs(p.Y - dragStart.Y);
    }

    async Task DragEndAsync(MouseButtonEventArgs e)
    {
        if (dragRect is null) return;
        overlay.ReleaseMouseCapture();
        var region = new PixelRect((int)Canvas.GetLeft(dragRect), (int)Canvas.GetTop(dragRect), (int)dragRect.Width, (int)dragRect.Height);
        dragRect = null;
        if (region.Width < 8 || region.Height < 8 || imagePath is null || services.Recognizer is not { } recognizer || services.Catalog is not { } catalog) return;
        if (optionBoxes.Count >= 3) { SetStatus("已有 3 个选项；请先删除一个再框选。", Warn); return; }
        try
        {
            var path = imagePath;
            var card = await Task.Run(() => recognizer.RecognizeRegionAsync(path, region, catalog, services.AugmentIconPixelsAsync, life.Token));
            DrawBox(card.TitleBounds, card.Status == CardStatus.Recognized ? Good : Warn);
            AddOptionRow(card.SuggestedId ?? card.Match.Single?.Id, card, null);
            SetStatus(card.Match.Kind == TitleMatchKind.Unknown ? $"框选区域文字“{card.OcrText}”未匹配任何海克斯，请手动选择。" : $"框选识别：{card.OcrText}", card.Status == CardStatus.Recognized ? Good : Warn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { SetStatus("框选识别失败：" + ex.GetBaseException().Message, Bad); }
    }

    // ---------- Options and session ----------

    static ComboBox AugmentBox() => new() { IsEditable = true, IsTextSearchEnabled = true, MinWidth = 170 };

    record AugmentItem(AugmentEntry Entry, string Display)
    {
        public override string ToString() => Display;
    }

    static AugmentItem[] Items(AugmentCatalog c) =>
        [.. c.Augments.OrderBy(a => a.Name(c.Data.PrimaryLocale), StringComparer.Ordinal)
            .Select(a => new AugmentItem(a, $"{a.Name(c.Data.PrimaryLocale)} · {Rarity(a.Rarity)}"))];

    static string Rarity(AugmentRarity r) => r switch
    {
        AugmentRarity.Silver => "银色", AugmentRarity.Gold => "金色", AugmentRarity.Prismatic => "棱彩", _ => "未知"
    };

    static string? SelectedId(ComboBox box) => (box.SelectedItem as AugmentItem)?.Entry.Id;

    void AddOptionRow(string? id, RecognizedCard? card, string? label)
    {
        if (services.Catalog is not { } c) return;
        if (optionBoxes.Count >= 3) { SetStatus("最多 3 个选项。", Warn); return; }
        var box = AugmentBox();
        box.ItemsSource = Items(c);
        if (id is not null) box.SelectedItem = ((AugmentItem[])box.ItemsSource).FirstOrDefault(i => i.Entry.Id == id);
        var icon = new Image { Width = 36, Height = 36, Margin = new Thickness(0, 0, 6, 0) };
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 170 };
        if (card is not null)
        {
            state.Text = card.Status switch
            {
                CardStatus.Recognized => "已识别",
                CardStatus.NeedsConfirmation => "需确认：" + card.Note,
                _ => $"未知：“{card.OcrText}”"
            } + (card.Icon == IconCheck.Consistent ? " · 图标一致" : card.Icon == IconCheck.Mismatch && card.Status == CardStatus.Recognized ? " · 图标未能佐证" : "");
            state.Foreground = card.Status == CardStatus.Recognized ? Good : card.Status == CardStatus.Unknown ? Bad : Warn;
        }
        else { state.Text = label ?? "手动"; state.Foreground = Muted; }
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var remove = Btn("×", (_, _) => { cardsPanel.Children.Remove(row); optionBoxes.Remove(box); });
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(state, Dock.Right);
        row.Children.Add(icon);
        row.Children.Add(remove);
        row.Children.Add(state);
        row.Children.Add(box);
        cardsPanel.Children.Add(row);
        optionBoxes.Add(box);
        async void UpdateIcon()
        {
            icon.Source = box.SelectedItem is AugmentItem item ? await services.AugmentIconAsync(item.Entry, life.Token) : null;
        }
        box.SelectionChanged += (_, _) =>
        {
            UpdateIcon();
            if (card is not null && box.SelectedItem is AugmentItem picked && picked.Entry.Id != card.Match.Single?.Id)
            { state.Text = "已手动更正"; state.Foreground = Good; }
        };
        UpdateIcon();
    }

    void ClearOptionRows()
    {
        cardsPanel.Children.Clear();
        optionBoxes.Clear();
    }

    string? ChampionKey()
    {
        var text = champion.Text?.Trim() ?? "";
        if (text.Length == 0) return null;
        var key = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last();
        if (services.ChampionsLoaded) return services.DataDragon.FindChampion(key)?.Key ?? services.DataDragon.FindChampion(text)?.Key;
        return System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z]{2,20}$") ? key : null;
    }

    void OnChampionChanged()
    {
        if (session is null || services.Catalog is null) return;
        var key = ChampionKey();
        if (key is not null && key != session.ChampionKey) NewSession(true);
    }

    void NewSession(bool announce)
    {
        if (services.Catalog is not { } c) return;
        var key = ChampionKey() ?? "Unknown";
        session = new AugmentSession(c.Version, key, fromStart.IsChecked == true);
        services.DemoAnalyzer.ResetSession();
        services.OpenAiAnalyzer?.ResetSession();
        services.DemoItems.ResetSession();
        services.OpenAiItems?.ResetSession();
        analyzeCts?.Cancel();
        results.Children.Clear();
        pendingContext = null;
        roundBox.Text = "1";
        manualRound.Text = "1";
        importedStats = null;
        importedUltimateRank = null;
        RefreshSession();
        if (announce) SetStatus($"新对局：{key}。记录仅保存在内存中，关闭程序即清除。", Good);
    }

    // Imports a SAVED Live Client allgamedata file for offline review (e.g. saved with
    // `curl.exe -k -s https://127.0.0.1:2999/liveclientdata/allgamedata -o game.json`).
    // Player names/Riot IDs are only used to find "self" and are not kept or sent.
    void ImportGameJson()
    {
        var dialog = new OpenFileDialog { Filter = "对局数据 (*.json)|*.json", Title = "选择已保存的 allgamedata JSON" };
        if (dialog.ShowDialog(this) != true) return;
        GameSession game;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 5_000_000) throw new InvalidDataException("文件过大。");
            game = GameSession.Parse(File.ReadAllText(dialog.FileName));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            SetStatus("无法读取对局数据：" + e.Message, Bad);
            return;
        }
        if (game.Self is not { } self) { SetStatus("文件中无法匹配到自己（activePlayer），未导入。", Warn); return; }
        var champ = services.ChampionsLoaded ? services.DataDragon.FindChampion(self.ChampionKey) : null;
        champion.Text = champ is null ? self.ChampionKey : $"{champ.Name} {champ.Key}";
        OnChampionChanged();
        level.Text = game.SelfLevel?.ToString() ?? "";
        items.Text = string.Join(", ", self.ItemIds);
        allies.Text = string.Join(", ", game.Allies.Select(p => p.ChampionKey));
        enemies.Text = string.Join(", ", game.Enemies.Select(p => p.ChampionKey));
        importedStats = game.SelfStats;
        importedUltimateRank = game.UltimateRank;
        demoScenario = false;
        RefreshSession();
        SetStatus($"已导入（模式 {game.Mode}{(game.IsMayhem ? "" : "，不是海克斯大乱斗")}）：等级 {game.SelfLevel}，技能急速 {game.SelfStats?.AbilityHaste:0}，大招等级 {game.UltimateRank}；" +
            "玩家名称未保存。海克斯不在该数据中，仍需截图或手动记录。", game.IsMayhem ? Good : Warn);
    }

    void AddManual()
    {
        if (session is null || services.Catalog is null) return;
        if (!int.TryParse(manualRound.Text, out var round) || SelectedId(manualAugment) is not { } id)
        { SetStatus("请输入轮次并从列表选择海克斯。", Warn); return; }
        if (!session.ConfirmManual(round, id))
        { SetStatus("无法补录：该轮已记录、晚于当前轮次，或该海克斯已被记录。", Warn); return; }
        manualRound.Text = (round + 1).ToString();
        RefreshSession();
    }

    void ConfirmOptions()
    {
        if (session is null) return;
        var ids = optionBoxes.Select(SelectedId).ToArray();
        if (ids.Length == 0 || ids.Any(i => i is null))
        { SetStatus("每个选项都必须从列表中选择（未知卡片请手动更正或删除）。", Warn); return; }
        if (!int.TryParse(roundBox.Text, out var round) || round < 1) { SetStatus("轮次无效。", Warn); return; }
        try
        {
            var before = session.Snapshot().Revision;
            var rev = session.ObserveOptions(round, ids!);
            SetStatus(rev == before ? "选项未变化。" : $"第 {round} 轮选项已确认（版本 {rev}）。看到选项不等于已选择。", Good);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { SetStatus(e.Message, Warn); }
        RefreshSession();
    }

    void RecordChoice()
    {
        if (session is null || services.Catalog is null) return;
        var snap = session.Snapshot();
        if (snap.OpenRound is not int round || chosen.SelectedItem is not AugmentItem item)
        { SetStatus("请先确认本轮选项，再选择实际选取的海克斯。", Warn); return; }
        if (!session.TryConfirm(round, snap.Revision, item.Entry.Id)) { SetStatus("记录失败：选项已变化，请重新确认。", Warn); return; }
        ClearOptionRows();
        overlay.Children.Clear();
        roundBox.Text = (round + 1).ToString();
        SetStatus($"已记录第 {round} 轮选择：{item.Entry.Name(services.Catalog.Data.PrimaryLocale)}。", Good);
        RefreshSession();
    }

    void RefreshSession()
    {
        if (session is null || services.Catalog is not { } c) return;
        var snap = session.Snapshot();
        history.Children.Clear();
        foreach (var choice in snap.Confirmed)
        {
            var round = choice.Round;
            history.Children.Add(Row(new TextBlock { Text = $"第 {round} 轮：{c.DisplayName(choice.Id)}", Foreground = Ink, VerticalAlignment = VerticalAlignment.Center },
                Btn("删除", (_, _) => { session.RemoveConfirmed(round); RefreshSession(); })));
        }
        if (snap.Confirmed.Length == 0) history.Children.Add(new TextBlock { Text = "（无）", Foreground = Muted });
        var all = Items(c);
        chosen.ItemsSource = snap.Options.Select(id => all.First(i => i.Entry.Id == id)).ToArray();
        sessionInfo.Text = $"英雄 {snap.ChampionKey} · 当前轮次 {(snap.OpenRound?.ToString() ?? "无")} · 选项版本 {snap.Revision} · " +
            (snap.HistoryComplete ? "前序记录完整" : "前序记录不完整（分析会注明）") +
            (importedStats is null ? "" : $" · 已导入属性（技能急速 {importedStats.AbilityHaste:0}，大招等级 {importedUltimateRank}）") + (demoScenario ? " · 演示场景（合成）" : "");
    }

    void LoadDemo()
    {
        if (services.Catalog is not { } c) return;
        string[] wanted = ["ARAM_UltimateRevolution", "ARAM_StuckInHereWithMe", "ARAM_CelestialBody"];
        if (wanted.Any(id => c.Get(id) is null) || c.Get("ARAM_escAPADe") is null)
        { SetStatus("当前资料缺少演示所需条目。", Warn); return; }
        demoScenario = true;
        champion.Text = services.ChampionsLoaded && services.DataDragon.FindChampion("Ashe") is { } ashe ? $"{ashe.Name} Ashe" : "艾希 Ashe";
        fromStart.IsChecked = true;
        NewSession(false);
        level.Text = "7";
        allies.Text = "Sivir, Karthus";
        enemies.Text = "Brand, Jax";
        items.Text = "3031, 220013";
        session!.ConfirmManual(1, "ARAM_escAPADe");
        roundBox.Text = "2";
        ClearOptionRows();
        overlay.Children.Clear();
        foreach (var id in wanted) AddOptionRow(id, null, "演示");
        ConfirmOptions();
        SetStatus("已载入演示场景（合成数据，非真实对局）。选择“演示”提供者后点击“分析”。", Good);
    }

    // ---------- Analysis ----------

    AnalysisContext? BuildContext(out string error)
    {
        error = "";
        if (session is null || services.Catalog is not { } c) { error = "资料未就绪。"; return null; }
        var snap = session.Snapshot();
        if (snap.OpenRound is null) { error = "请先确认本轮选项。"; return null; }
        int? lvl = null;
        if (!string.IsNullOrWhiteSpace(level.Text))
        {
            if (!int.TryParse(level.Text, out var l) || l is < 1 or > 30) { error = "等级应为 1–30。"; return null; }
            lvl = l;
        }
        var itemRefs = new List<ItemRef>();
        foreach (var part in items.Text.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var id) || id <= 0) { error = $"装备 ID 无效：{part}"; return null; }
            itemRefs.Add(services.ChampionsLoaded ? services.DataDragon.Item(id) : new ItemRef(id, null, false));
        }
        var key = snap.ChampionKey;
        var champ = services.ChampionsLoaded ? services.DataDragon.FindChampion(key) : null;
        var pref = services.Preferences.FirstOrDefault(p => p.ChampionKey.Equals(key, StringComparison.OrdinalIgnoreCase));
        string[] Champs(TextBox box) => [.. box.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => services.ChampionsLoaded ? services.DataDragon.FindChampion(x.Trim())?.Key ?? x.Trim() : x.Trim())];
        try
        {
            return AnalysisContext.Build(c, snap, new ChampionFact(key, champ?.Name, ultimate), lvl, Champs(allies), Champs(enemies), itemRefs, pref, notes.Text,
                importedStats, importedUltimateRank);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { error = e.Message; return null; }
    }

    UltimateInfo? ultimate;
    string? ultimateFor;

    async Task EnsureUltimateAsync()
    {
        if (session is null || !services.ChampionsLoaded || ultimateFor == session.ChampionKey) return;
        ultimateFor = session.ChampionKey;
        try { ultimate = await services.DataDragon.UltimateAsync(session.ChampionKey, life.Token); }
        catch (Exception) when (!life.IsCancellationRequested) { ultimate = null; }
    }

    async void PreviewContext()
    {
        await EnsureUltimateAsync();
        var ctx = BuildContext(out var error);
        contextView.Text = ctx is null ? error : $"{AugmentAnalyzer.Instructions}\n\n{ctx.ToPromptJson()}\n\n（约 {ctx.ToPromptJson().Length} 字符；不含玩家名称、账号或图片）";
    }

    async Task AnalyzeAsync()
    {
        await EnsureUltimateAsync();
        var ctx = BuildContext(out var error);
        if (ctx is null) { SetStatus(error, Warn); return; }
        AugmentAnalyzer analyzer;
        if (useOpenAi.IsChecked == true)
        {
            if (services.OpenAiAnalyzer is null) { SetStatus("未设置 OPENAI_API_KEY。", Warn); return; }
            if (consent.IsChecked != true) { SetStatus("请先勾选同意发送离线上下文。", Warn); return; }
            analyzer = services.OpenAiAnalyzer;
        }
        else analyzer = services.DemoAnalyzer;
        contextView.Text = ctx.ToPromptJson();
        analyzeCts?.Cancel();
        analyzeCts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        pendingContext = ctx;
        analyzeButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        SetStatus(analyzer.Provider.IsBillable ? $"正在请求 {analyzer.Provider.Model}（单次，无自动重试）…" : "正在生成演示分析…");
        try
        {
            var outcome = await analyzer.AnalyzeAsync(ctx, analyzeCts.Token);
            var current = session?.Snapshot();
            if (!ReferenceEquals(pendingContext, ctx) || current is null || current.Revision != outcome.Revision)
            {
                SetStatus("选项或记录已变化，旧结果已丢弃。请重新分析。", Warn);
                return;
            }
            ShowOutcome(analyzer, ctx, outcome);
        }
        catch (OperationCanceledException) { SetStatus("已取消。", Warn); }
        finally
        {
            analyzeButton.IsEnabled = true;
            cancelButton.IsEnabled = false;
        }
    }

    // Offline item advice from the current context fields and recorded augments.
    async Task RecommendItemsAsync()
    {
        if (session is null || services.Catalog is not { } c) return;
        if (!services.ChampionsLoaded) { SetStatus("出装建议需要 Data Dragon 装备资料（当前不可用）。", Warn); return; }
        ItemAdvisor advisor;
        if (useOpenAi.IsChecked == true)
        {
            if (services.OpenAiItems is null || consent.IsChecked != true) { SetStatus("使用 OpenAI 需先设置 OPENAI_API_KEY 并勾选同意。", Warn); return; }
            advisor = services.OpenAiItems;
        }
        else advisor = services.DemoItems;
        await EnsureUltimateAsync();
        var dd = services.DataDragon;
        var key = session.ChampionKey;
        var champ = dd.FindChampion(key);
        TeamMember[] Team(TextBox box) => [.. box.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => dd.FindChampion(x.Trim())).OfType<ChampionRef>().Select(x => new TeamMember(x.Key, x.Tags))];
        var owned = items.Text.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => int.TryParse(x, out var id) ? id : 0).Where(id => id > 0).Select(dd.Item).ToArray();
        var augments = session.Snapshot().Confirmed.Select(x => c.Get(x.Id)).OfType<AugmentEntry>()
            .Select(a => new AugmentFact(a.Id, a.Name(c.Data.PrimaryLocale), a.Rarity.ToString(), a.Description, a.UnresolvedValues.Length == 0)).ToArray();
        var context = ItemAdvisor.BuildContext(c.Data.Patch, new ChampionFact(key, champ?.Name, ultimate), champ?.Tags ?? [],
            int.TryParse(level.Text, out var l) ? l : null, importedStats, Team(allies), Team(enemies), owned, augments,
            services.Preferences.FirstOrDefault(p => p.ChampionKey.Equals(key, StringComparison.OrdinalIgnoreCase)), dd.CompletedItems);
        SetStatus("正在生成出装建议…");
        var result = await advisor.RecommendAsync(context, life.Token);
        if (result.Advice is not { } advice) { SetStatus(result.Message, Bad); return; }
        results.Children.Clear();
        results.Children.Add(new TextBlock { Text = "出装建议" + (advisor.Provider.IsBillable ? "" : "（规则演示，非 AI）"), FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.Wheat });
        if (advice.Basis.Length > 0) results.Children.Add(new TextBlock { Text = advice.Basis, Foreground = Muted, TextWrapping = TextWrapping.Wrap });
        var rank = 0;
        foreach (var pick in advice.Picks)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            var image = new Image { Width = 36, Height = 36, Margin = new Thickness(0, 0, 8, 0) };
            row.Children.Add(image);
            var info = dd.CompletedItem(pick.Id);
            row.Children.Add(new TextBlock
            {
                Text = $"{++rank}. {pick.Name}（{info?.Gold} 金）\n{pick.Reason}\n{info?.Stats}", Foreground = Ink, TextWrapping = TextWrapping.Wrap, MaxWidth = 380
            });
            results.Children.Add(row);
            image.Source = await services.ItemIconAsync(pick.Id, life.Token);
        }
        foreach (var w in advice.Warnings) results.Children.Add(new TextBlock { Text = "⚠ " + w, Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        usage.Text = $"{advisor.Provider.Name} · 出装请求 {advisor.CallsThisSession} · 本次 输入 {result.Usage.InputTokens} 输出 {result.Usage.OutputTokens}{(result.Cached ? " · 缓存" : "")}";
        SetStatus(result.Message, Good);
    }

    void ShowOutcome(AugmentAnalyzer analyzer, AnalysisContext ctx, AnalysisOutcome outcome)
    {
        results.Children.Clear();
        var provider = analyzer.Provider;
        var u = analyzer.SessionUsage;
        var cost = provider.IsBillable
            ? services.Pricing is { } p ? $" · 估算费用 ${p.Estimate(u):0.0000}（按已配置价格）" : " · 未配置价格，不估算费用"
            : "";
        usage.Text = $"{provider.Name} · {provider.Model} · 本局请求 {analyzer.CallsThisSession}" +
            (provider.IsBillable ? $"/{analyzer.CallsThisSession + analyzer.CallsRemaining}" : "") +
            $" · 缓存命中 {analyzer.CacheHits} · 本次 输入 {outcome.Usage.InputTokens}（缓存 {outcome.Usage.CachedInputTokens}）输出 {outcome.Usage.OutputTokens}（推理 {outcome.Usage.ReasoningTokens}）" +
            $" · 本局累计 输入 {u.InputTokens} 输出 {u.OutputTokens}{cost}";
        if (outcome.Result is not { } r)
        {
            SetStatus(outcome.Message, outcome.Status == AnalysisStatus.BudgetExhausted ? Warn : Bad);
            results.Children.Add(new TextBlock { Text = "数据不足或请求失败，未显示推测性结论。", Foreground = Muted });
            return;
        }
        SetStatus(outcome.Message + (provider.IsBillable ? "" : " 演示输出由规则生成，非 AI 判断。"), Good);
        if (!ctx.HistoryComplete) results.Children.Add(new TextBlock { Text = "⚠ 前序海克斯记录不完整，分析未考虑未知的选择。", Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        results.Children.Add(new TextBlock
        {
            Text = r.Ranking.Length > 0 ? "离线比较顺序（基于所给机制，不是胜率）：" + string.Join(" > ", r.Ranking.Select(services.Catalog!.DisplayName)) + (r.RankingBasis.Length > 0 ? "\n依据：" + r.RankingBasis : "")
                : "证据不足，不给出排序。" + (r.RankingBasis.Length > 0 ? " " + r.RankingBasis : ""),
            Foreground = Brushes.Wheat, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6)
        });
        foreach (var w in r.Warnings) results.Children.Add(new TextBlock { Text = "⚠ " + w, Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        foreach (var o in r.Options) _ = AddResultCardAsync(ctx.Options.First(f => f.Id == o.Id), o);
    }

    async Task AddResultCardAsync(AugmentFact fact, OptionAnalysis o)
    {
        var body = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Image { Width = 40, Height = 40, Margin = new Thickness(0, 0, 8, 0) };
        head.Children.Add(icon);
        head.Children.Add(new TextBlock { Text = $"{fact.Name} · {Rarity(Enum.Parse<AugmentRarity>(fact.Rarity))}", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.Wheat, VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(head);
        body.Children.Add(new TextBlock { Text = "效果（资料）：" + fact.Effect + (fact.EffectComplete ? "" : "（部分数值未知）"), Foreground = Muted, TextWrapping = TextWrapping.Wrap });
        foreach (var (k, v) in new[] { ("优势", o.Strengths), ("取舍", o.Tradeoffs), ("协同/冲突", o.Synergies), ("不确定性", o.Uncertainty) })
            if (v.Length > 0) body.Children.Add(new TextBlock { Text = $"{k}：{v}", Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        results.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(32, 42, 56)), CornerRadius = new CornerRadius(4), Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 4), Child = body });
        if (services.Catalog?.Get(fact.Id) is { } entry) icon.Source = await services.AugmentIconAsync(entry, life.Token);
    }

    // ---------- Live overlay ----------

    void ToggleLive()
    {
        if (live is not null) { StopLive("实时悬浮框已关闭。"); return; }
        if (services.Catalog is not { } catalog) { liveInfo.Text = "资料未就绪。"; return; }
        if (services.Recognizer is not { } recognizer) { liveInfo.Text = "OCR 不可用：" + services.RecognizerError; return; }
        AugmentAnalyzer analyzer;
        ItemAdvisor itemAdvisor;
        if (useOpenAi.IsChecked == true)
        {
            if (services.OpenAiAnalyzer is null || consent.IsChecked != true) { liveInfo.Text = "使用 OpenAI 需先设置 OPENAI_API_KEY 并勾选同意。"; liveInfo.Foreground = Warn; return; }
            analyzer = services.OpenAiAnalyzer;
            itemAdvisor = services.OpenAiItems!;
        }
        else
        {
            analyzer = services.DemoAnalyzer;
            itemAdvisor = services.DemoItems;
        }

        liveOverlay = new LiveOverlay(async id => services.Catalog?.Get(id) is { } e ? await services.AugmentIconAsync(e, life.Token) : null,
            id => services.ItemIconAsync(id, life.Token));
        liveOverlay.EnsureCreated();
        var overlayHandle = liveOverlay.Handle;
        var client = LiveClient.FromEnvironment();
        liveSource = new LiveWindowSource(client, () => overlayHandle);
        var view = new MirrorView(liveOverlay, state => Dispatcher.BeginInvoke(() =>
        {
            liveInfo.Text = $"{state.Header} · {state.Status}" + (liveSource?.LastError is { } err ? "\n" + err : "") +
                (state.Recommendation is null ? "" : $"\n推荐：{state.Recommendation}") + $"\nTLS：{client.Mode}";
            liveInfo.Foreground = Ink;
        }));
        live = new LiveController(liveSource, view, recognizer, catalog, analyzer, services.ChampionsLoaded ? services.DataDragon : null,
            services.Preferences, services.AugmentIconPixelsAsync, new LiveOptions(), itemAdvisor);
        liveOverlay.PickRequested += index =>
        {
            if (live?.ConfirmChoice(index) != true) liveInfo.Text = $"无法记录第 {index} 张（当前没有打开的选项）。";
        };
        liveOverlay.SaveFrameRequested += SaveLiveFrame;
        liveOverlay.ItemsRequested += () => live?.RequestItems(liveCts?.Token ?? default);
        liveOverlay.Closed += (_, _) => { if (live is not null) StopLive("悬浮框已关闭（Alt+Shift+F10）。"); };
        liveCts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        _ = live.RunAsync(liveCts.Token);
        liveButton.Content = "关闭实时悬浮框";
        liveInfo.Text = $"实时悬浮框已开启（{analyzer.Provider.Name}）。进入海克斯大乱斗对局（无边框/窗口模式）后，选牌时右上角会显示推荐。";
        liveInfo.Foreground = Good;
    }

    void StopLive(string message)
    {
        liveCts?.Cancel();
        live = null;
        var overlay = liveOverlay;
        liveOverlay = null;
        if (overlay is { IsLoaded: true } || overlay?.Handle != IntPtr.Zero) try { overlay?.Close(); } catch (InvalidOperationException) { }
        liveSource?.Dispose();
        liveSource = null;
        liveButton.Content = "开启实时悬浮框";
        liveInfo.Text = message;
        liveInfo.Foreground = Muted;
    }

    // Alt+Shift+S: save the last captured game frame locally (for calibration); never uploaded.
    void SaveLiveFrame()
    {
        if (live?.LastFrame is not { } frame) { liveInfo.Text = "还没有可保存的游戏画面。"; return; }
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "LolAi");
            Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, $"frame-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var p = frame.Pixels;
            var bitmap = BitmapSource.Create(p.Width, p.Height, 96, 96, PixelFormats.Bgra32, null, p.Bgra, p.Width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
            liveInfo.Text = "已保存游戏画面：" + path;
        }
        catch (Exception e) { liveInfo.Text = "保存失败：" + e.Message; }
    }

    sealed class MirrorView(ILiveView overlay, Action<LiveViewState> mirror) : ILiveView
    {
        // Local diagnostics only (status text; no player names or images), capped at 1 MB.
        static readonly string LogPath = System.IO.Path.Combine(CatalogStore.DefaultRoot, "live.log");
        string? lastLine;

        public void Update(LiveViewState state)
        {
            overlay.Update(state);
            mirror(state);
            var line = $"visible={state.Visible} rect={state.GameRect} round={state.Round} cards={string.Join(",", state.Cards.Select(c => c.Id))} " +
                $"rec={state.Recommendation} items={string.Join(",", (state.Items ?? []).Select(i => i.Id))} status={state.Status} {state.ItemStatus}";
            if (line == lastLine) return;
            lastLine = line;
            try
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1_000_000) File.Delete(LogPath);
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (IOException) { }
        }
    }

    // ---------- Smoke test (no dialogs, no network AI) ----------

    // Drives the real window: initialize, run the synthetic demo with the fake provider, verify the
    // repeated analysis is served from cache, optionally recognize a screenshot, and save a PNG.
    public async Task<int> RunSmokeTestAsync(string? screenshot, string outputPng)
    {
        var log = new List<string>();
        void Check(bool ok, string label)
        {
            log.Add((ok ? "PASS " : "FAIL ") + label);
            if (!ok) throw new InvalidOperationException(label);
        }
        try
        {
            await InitializeAsync();
            Check(services.Catalog is not null, $"catalog loaded: {catalogInfo.Text}");
            LoadDemo();
            Check(session!.Snapshot() is { OpenRound: 2, HistoryComplete: true, Options.Length: 3 }, "demo session: round 2, prior choice recorded, 3 options");
            await AnalyzeAsync();
            Check(services.DemoAnalyzer.CallsThisSession == 1 && results.Children.Count >= 4, $"demo analysis rendered ({status.Text})");
            await AnalyzeAsync();
            Check(services.DemoAnalyzer.CallsThisSession == 1 && services.DemoAnalyzer.CacheHits == 1, "identical analysis served from cache, no new request");
            chosen.SelectedIndex = 1;
            RecordChoice();
            Check(session.Snapshot() is { OpenRound: null, Confirmed.Length: 2 }, "choice recorded; round closed");
            if (screenshot is not null)
            {
                await LoadScreenshotAsync(screenshot);
                Check(report is not null, $"screenshot recognized: {recognitionInfo.Text.Replace('\n', ' ')}");
                log.Add("INFO cards: " + string.Join(" | ", report!.Cards.Select(c => $"{c.OcrText}→{c.Match.Single?.Id ?? c.Match.Kind.ToString()}/{c.Status}")));
            }
            return 0;
        }
        catch (Exception e)
        {
            log.Add("ERROR " + e.Message);
            return 1;
        }
        finally
        {
            UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(this);
            var bitmap = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(outputPng)) encoder.Save(file);
            File.WriteAllLines(System.IO.Path.ChangeExtension(outputPng, ".txt"), log);
        }
    }

    // ---------- Helpers ----------

    void SetStatus(string text, Brush? brush = null)
    {
        status.Text = text;
        status.Foreground = brush ?? Muted;
    }

    static Button Btn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) };
        b.Click += click;
        return b;
    }

    static TextBlock Label(string text) => new() { Text = text, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
    static TextBlock Section(string text) => new() { Text = text, Foreground = Brushes.Wheat, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 4) };
    static T Sized<T>(T e, double width) where T : FrameworkElement { e.Width = width; e.Margin = new Thickness(0, 0, 6, 0); return e; }

    static StackPanel Row(params UIElement[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        foreach (var c in children)
        {
            if (c is FrameworkElement fe && fe.Margin == default) fe.Margin = new Thickness(0, 0, 6, 0);
            p.Children.Add(c);
        }
        return p;
    }

    static StackPanel Field(string label, TextBox box)
    {
        var p = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        p.Children.Add(new TextBlock { Text = label, Foreground = Muted });
        p.Children.Add(box);
        return p;
    }
}
