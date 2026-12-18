using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Windows;

// Owns one live session: overlay window, game source and controller. Used by the main live window
// (default).
internal sealed class LiveHost : IDisposable
{
    readonly AppServices services;
    readonly CancellationTokenSource cts;
    readonly LiveOverlay overlay;
    readonly LiveWindowSource source;
    readonly LiveController controller;
    readonly LiveClient client;
    bool stopped;
    int fewCardFrames;

    // Status text for the host window (header · status, errors, recommendation).
    public event Action<string>? Status;
    public event Action<string>? Message;   // one-off notices (saved frame, pick not recorded)
    public event Action? Stopped;
    public IAiProvider Provider { get; }
    public LiveTlsMode TlsMode => client.Mode;

    public LiveHost(AppServices services, AugmentAnalyzer analyzer, ItemAdvisor items, CancellationToken lifetime)
    {
        this.services = services;
        Provider = analyzer.Provider;
        cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var catalog = services.Catalog ?? throw new InvalidOperationException("资料未就绪。");
        var recognizer = services.Recognizer ?? throw new InvalidOperationException("OCR 不可用：" + services.RecognizerError);
        overlay = new LiveOverlay(async id => services.Catalog?.Get(id) is { } e ? await services.AugmentIconAsync(e, cts.Token) : null,
            id => services.ItemIconAsync(id, cts.Token));
        overlay.EnsureCreated();
        var handle = overlay.Handle;
        client = LiveClient.FromEnvironment();
        source = new LiveWindowSource(client, () => handle);
        var view = new MirrorView(overlay, state => Status?.Invoke(
            $"{state.Header} · {state.Status}" + (source.LastError is { } err ? "\n" + err : "") +
            (state.Recommendation is null ? "" : $"\n推荐：{state.Recommendation}") + (state.Usage is null ? "" : "\n" + state.Usage)));
        controller = new LiveController(source, view, recognizer, catalog, analyzer, services.ChampionsLoaded ? services.DataDragon : null,
            services.Preferences, services.AugmentIconPixelsAsync, new LiveOptions(), items);
        overlay.PickRequested += index =>
        {
            if (!controller.ConfirmChoice(index)) Message?.Invoke($"无法记录第 {index} 张（当前没有打开的选项）。");
        };
        overlay.ManualPickRequested += (round, index) =>
        {
            if (!controller.RecordManual(round, index)) Message?.Invoke($"无法记录第 {round} 轮的第 {index} 张。");
        };
        controller.FewCards += (frame, round) =>
        {
            // Local diagnostics: a round with fewer than three recognized cards (a card was missed). Kept on this PC only.
            if (fewCardFrames++ < 6) SaveFrame(frame, Path.Combine(CatalogStore.DefaultRoot, "frames"), $"few-cards-r{round}");
        };
        overlay.SaveFrameRequested += SaveFrame;
        overlay.ItemsRequested += () => controller.RequestItems(cts.Token);
        overlay.Closed += (_, _) => Stop();
        _ = controller.RunAsync(cts.Token);
    }

    public void Stop()
    {
        if (stopped) return;
        stopped = true;
        cts.Cancel();
        try { if (overlay.IsLoaded || overlay.Handle != IntPtr.Zero) overlay.Close(); } catch (InvalidOperationException) { }
        source.Dispose();
        Stopped?.Invoke();
    }

    public void Dispose() => Stop();

    // Alt+Shift+S: save the last captured game frame locally (for calibration); never uploaded.
    void SaveFrame()
    {
        if (controller.LastFrame is not { } frame) { Message?.Invoke("还没有可保存的游戏画面。"); return; }
        SaveFrame(frame, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "LolAi"), "frame");
    }

    void SaveFrame(GameFrame frame, string dir, string prefix)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var p = frame.Pixels;
            var bitmap = BitmapSource.Create(p.Width, p.Height, 96, 96, PixelFormats.Bgra32, null, p.Bgra, p.Width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
            Message?.Invoke("已保存游戏画面：" + path);
        }
        catch (Exception e) { Message?.Invoke("保存失败：" + e.Message); }
    }

    sealed class MirrorView(ILiveView overlay, Action<LiveViewState> mirror) : ILiveView
    {
        // Local diagnostics only (status text; no player names or images), capped at 1 MB.
        static readonly string LogPath = Path.Combine(CatalogStore.DefaultRoot, "live.log");
        string? lastLine;

        public void Update(LiveViewState state)
        {
            overlay.Update(state);
            mirror(state);
            var line = $"visible={state.Visible} rect={state.GameRect} round={state.Round} cards={string.Join(",", state.Cards.Select(c => c.Id))} " +
                $"rec={state.Recommendation} reroll={state.Reroll} items={string.Join(",", (state.Items ?? []).Select(i => i.Id))} boots={state.Boots?.Id}{state.BootsNote} " +
                $"tactics={state.Tactics} why={state.ItemBasis} manual={state.Manual?.Round}{(state.Manual?.Correction == true ? "c" : "")} {state.Debug} status={state.Status} {state.ItemStatus} | {state.Usage}";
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
}
