using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Windows;

// Long-lived services for the offline analysis window. Network use is limited to pinned
// Data Dragon/CommunityDragon downloads and, only after explicit opt-in, the OpenAI API.
internal sealed class AppServices : IDisposable
{
    readonly HttpClient http = SafeDownloader.CreateClient();
    readonly HttpClient aiHttp = OpenAiResponsesProvider.CreateClient();
    readonly Dictionary<string, BitmapImage?> iconCache = new();
    public string ConfigDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "config");
    public CatalogStore Store { get; }
    public DataDragon DataDragon { get; }
    public AugmentCatalog? Catalog { get; private set; }
    public bool CatalogIsExcerpt { get; private set; }
    public bool ChampionsLoaded { get; private set; }
    public ChampionPreference[] Preferences { get; }
    public ScreenshotRecognizer? Recognizer { get; private set; }
    public string? RecognizerError { get; private set; }
    public AugmentAnalyzer DemoAnalyzer { get; }
    public AugmentAnalyzer? OpenAiAnalyzer { get; }
    public ItemAdvisor DemoItems { get; }
    public ItemAdvisor? OpenAiItems { get; }
    public OpenAiOptions? OpenAi { get; }
    public AiPricing? Pricing { get; } = AiPricing.FromEnvironment();

    public AppServices()
    {
        var downloader = new SafeDownloader(http);
        Store = new CatalogStore(downloader, CatalogStore.DefaultRoot);
        DataDragon = new DataDragon(downloader, CatalogStore.DefaultRoot);
        Preferences = LolAi.Core.Preferences.Load(Path.Combine(ConfigDirectory, "champion-preferences.json"));
        var options = AnalyzerOptions.FromEnvironment();
        DemoAnalyzer = new AugmentAnalyzer(new FakeAiProvider(), options with { MaxCallsPerSession = 1000 });
        OpenAi = OpenAiOptions.FromEnvironment();
        DemoItems = new ItemAdvisor(new FakeAiProvider(), 1000);
        if (OpenAi is not null)
        {
            var provider = new OpenAiResponsesProvider(aiHttp, OpenAi);
            OpenAiAnalyzer = new AugmentAnalyzer(provider, options);
            OpenAiItems = new ItemAdvisor(provider, Math.Max(1, options.MaxCallsPerSession / 2 + 2));
        }
    }

    public void InitRecognizer()
    {
        try { Recognizer = ScreenshotRecognizer.Create(CardFixture.LoadDirectory(Path.Combine(ConfigDirectory, "ocr-fixtures"))); }
        catch (Exception e) { RecognizerError = e.Message; }
    }

    public async Task<string[]> LoadCatalogAsync(IProgress<string> progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        string? realm = null;
        try
        {
            var result = await Store.LoadAsync(true, progress, ct);
            Catalog = result.Catalog;
            realm = result.RealmVersion;
            warnings.AddRange(result.Warnings);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Offline with no cache: fall back to the small verified excerpt so the UI still works.
            Catalog = AugmentCatalog.Parse(File.ReadAllText(Path.Combine(ConfigDirectory, "catalog-excerpts", "kiwi-16.24-zh_my-excerpt.json")));
            CatalogIsExcerpt = true;
            warnings.Add($"无法获取完整海克斯资料（{e.GetBaseException().Message}）；仅使用 {Catalog.Augments.Count} 项示例子集。");
        }
        try
        {
            realm ??= Catalog!.Data.Patch + ".1";
            await DataDragon.LoadAsync(realm, ct);
            ChampionsLoaded = true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            warnings.Add($"英雄/装备名称不可用（{e.GetBaseException().Message}）；可直接输入英雄英文键名。");
        }
        return [.. warnings];
    }

    public async Task<BitmapImage?> AugmentIconAsync(AugmentEntry entry, CancellationToken ct)
    {
        if (Catalog is null) return null;
        if (iconCache.TryGetValue(entry.Id, out var cached)) return cached;
        BitmapImage? image = null;
        try
        {
            if (await Store.IconAsync(Catalog, entry, ct) is { } bytes) image = ToBitmap(bytes);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* icon optional; text remains */ }
        iconCache[entry.Id] = image;
        return image;
    }

    public async Task<BitmapImage?> ItemIconAsync(int id, CancellationToken ct)
    {
        var key = "item:" + id;
        if (iconCache.TryGetValue(key, out var cached)) return cached;
        BitmapImage? image = null;
        try
        {
            if (ChampionsLoaded && DataDragon.IconPath("item", $"{id}.png") is { } url)
                image = ToBitmap(await new SafeDownloader(http).GetCachedAsync(new Uri(url),
                    Path.Combine(CatalogStore.DefaultRoot, "ddragon", DataDragon.Version, "img", $"item-{id}.png"), 1 << 20, ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* icon optional */ }
        iconCache[key] = image;
        return image;
    }

    public async Task<PixelImage?> AugmentIconPixelsAsync(AugmentEntry entry, CancellationToken ct)
    {
        if (Catalog is null) return null;
        try { return await Store.IconAsync(Catalog, entry, ct) is { } bytes ? await ImageCodec.DecodeAsync(bytes, ct) : null; }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public static BitmapImage ToBitmap(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        http.Dispose();
        aiHttp.Dispose();
    }
}
