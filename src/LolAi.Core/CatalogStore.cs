using System.Text.Json;
using System.Text.RegularExpressions;

namespace LolAi.Core;

public sealed record CatalogLoadResult(AugmentCatalog Catalog, string? RealmVersion, string[] Warnings, bool FromCache);

// Downloads, builds and caches the Mayhem (KIWI) augment catalog per patch/mode/locale under
// LocalAppData/LolAi. The patch comes from the NA Data Dragon realm and is pinned in every URL;
// "latest" is never used, and a different cached patch is only used with an explicit warning.
public sealed partial class CatalogStore(SafeDownloader downloader, string root)
{
    public const string Mode = "kiwi";
    public const string PrimaryLocale = "zh_my";   // NA client Simplified Chinese (verified against fixture titles)
    public static readonly string[] AliasLocales = ["zh_cn", "en_us"];
    const string CDragon = "https://raw.communitydragon.org/";

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LolAi");

    public string Root => root;

    public static string PatchOf(string ddragonVersion)
    {
        var m = DdVersion().Match(ddragonVersion);
        if (!m.Success) throw new InvalidDataException($"Unexpected Data Dragon version: {ddragonVersion}");
        return $"{m.Groups[1].Value}.{m.Groups[2].Value}";
    }

    public string CatalogPath(string patch) => Path.Combine(root, "catalog", ValidPatch(patch), Mode, PrimaryLocale, "augments.json");
    public string IconDirectory(string patch) => Path.Combine(root, "catalog", ValidPatch(patch), "icons");

    public async Task<string> GetRealmVersionAsync(CancellationToken ct)
    {
        var bytes = await downloader.GetBytesAsync(new("https://ddragon.leagueoflegends.com/realms/na.json"), 1 << 16, ct);
        using var doc = JsonDocument.Parse(bytes);
        var v = doc.RootElement.GetProperty("v").GetString() ?? "";
        PatchOf(v);
        return v;
    }

    public async Task<CatalogLoadResult> LoadAsync(bool allowNetwork, IProgress<string>? progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        string? realm = null;
        if (allowNetwork)
        {
            try { realm = await GetRealmVersionAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested &&
                e is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or KeyNotFoundException)
            { warnings.Add("无法获取 NA 当前版本（离线？），使用本地缓存。"); }
        }
        if (realm is not null)
        {
            var patch = PatchOf(realm);
            if (LoadCached(patch) is { } cached) return new(cached, realm, [.. warnings], true);
            progress?.Report($"下载 {patch} 海克斯资料（约 50 MB，仅首次）…");
            try { return new(await BuildAsync(patch, progress, ct), realm, [.. warnings], false); }
            catch (Exception e) when (!ct.IsCancellationRequested && CachedPatches().Any())
            { warnings.Add($"{patch} 资料构建失败（{e.GetType().Name}）。"); }
        }
        var newest = CachedPatches().FirstOrDefault()
            ?? throw new InvalidOperationException("没有可用的海克斯资料缓存；请联网后重试。");
        warnings.Add($"版本未确认：使用缓存 {newest}，可能不是当前版本。");
        return new(LoadCached(newest)!, null, [.. warnings], true);
    }

    public IEnumerable<string> CachedPatches()
    {
        var dir = Path.Combine(root, "catalog");
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateDirectories(dir).Select(Path.GetFileName).OfType<string>()
            .Where(p => CdPatch().IsMatch(p) && File.Exists(CatalogPath(p)))
            .OrderByDescending(p => Version.Parse(p));
    }

    public AugmentCatalog? LoadCached(string patch)
    {
        var path = CatalogPath(patch);
        if (!File.Exists(path)) return null;
        try
        {
            var catalog = AugmentCatalog.Parse(File.ReadAllText(path));
            return catalog.Data.Patch == patch && catalog.Data.Mode == Mode && !catalog.Data.Synthetic &&
                catalog.Data.SchemaVersion == AugmentCatalog.SchemaVersion ? catalog : null;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return null; }
    }

    public async Task<AugmentCatalog> BuildAsync(string patch, IProgress<string>? progress, CancellationToken ct)
    {
        ValidPatch(patch);
        var baseUri = CDragon + patch + "/";
        using var meta = JsonDocument.Parse(await downloader.GetBytesAsync(new(baseUri + "content-metadata.json"), 1 << 16, ct));
        var content = meta.RootElement.GetProperty("version").GetString() ?? "";
        if (!content.StartsWith(patch + ".", StringComparison.Ordinal))
            throw new InvalidDataException($"CommunityDragon {patch} reports content {content}; refusing mismatched data.");

        progress?.Report("下载模式数据…");
        using var bin = JsonDocument.Parse(await downloader.GetBytesAsync(new(baseUri + $"game/maps/modespecificdata/{Mode}.bin.json"), SafeDownloader.DefaultMaxBytes, ct));
        using var lists = JsonDocument.Parse(await downloader.GetBytesAsync(new(baseUri + "plugins/rcp-be-lol-game-data/global/default/v1/augment-lists.json"), 1 << 22, ct));
        var modeList = lists.RootElement.EnumerateArray()
            .FirstOrDefault(x => x.TryGetProperty("modeName", out var n) && n.GetString() == Mode.ToUpperInvariant());
        var paths = modeList.ValueKind == JsonValueKind.Object
            ? modeList.GetProperty("augmentList").EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
            : throw new InvalidDataException($"No {Mode} augment list in this patch.");

        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in bin.RootElement.EnumerateObject())
            if (o.Value.ValueKind == JsonValueKind.Object && o.Value.TryGetProperty("__type", out var t) && t.GetString() == "AugmentData")
                foreach (var key in new[] { "NameTra", "DescriptionTra", "AugmentTooltipTra" })
                    if (o.Value.TryGetProperty(key, out var k) && k.GetString() is { } s) needed.Add(s.ToLowerInvariant());

        progress?.Report("下载游戏内中文文本（zh_MY）…");
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var table = JsonDocument.Parse(await downloader.GetBytesAsync(new(baseUri + $"game/{PrimaryLocale}/data/menu/en_us/lol.stringtable.json"), SafeDownloader.DefaultMaxBytes, ct)))
        {
            var entries = table.RootElement.GetProperty("entries");
            foreach (var e in entries.EnumerateObject())
                if (needed.Contains(e.Name) && e.Value.ValueKind == JsonValueKind.String) strings[e.Name] = e.Value.GetString()!;
            // Second pass: localized keywords referenced as @Key@ inside those descriptions.
            var referenced = strings.Values.SelectMany(t => PlaceholderName().Matches(t).Select(m => (m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value.ToLowerInvariant()))
                .Where(k => !strings.ContainsKey(k)).ToHashSet();
            foreach (var e in entries.EnumerateObject())
                if (referenced.Contains(e.Name) && e.Value.ValueKind == JsonValueKind.String) strings[e.Name] = e.Value.GetString()!;
        }

        progress?.Report("下载客户端名称（zh_MY / zh_CN / en_US）…");
        var docs = new List<JsonDocument>();
        try
        {
            var clientLists = new Dictionary<string, JsonElement>();
            foreach (var locale in new[] { PrimaryLocale }.Concat(AliasLocales))
            {
                var folder = locale == "en_us" ? "default" : locale;
                var doc = JsonDocument.Parse(await downloader.GetBytesAsync(new(baseUri + $"plugins/rcp-be-lol-game-data/global/{folder}/v1/cherry-augments.json"), 1 << 22, ct));
                docs.Add(doc);
                clientLists[locale] = doc.RootElement;
            }
            var data = CatalogBuilder.Build(new(patch, content, Mode, PrimaryLocale,
                $"CommunityDragon {baseUri} (kiwi.bin.json, {PrimaryLocale} lol.stringtable.json, cherry-augments.json)",
                bin.RootElement, paths, strings, clientLists));
            var catalog = new AugmentCatalog(data);
            await SafeDownloader.WriteAtomicAsync(CatalogPath(patch), System.Text.Encoding.UTF8.GetBytes(catalog.Serialize()), ct);
            progress?.Report($"海克斯资料 {patch}：{data.Augments.Length} 项");
            return catalog;
        }
        finally { foreach (var d in docs) d.Dispose(); }
    }

    // Icons are fetched lazily from the same pinned patch and cached; null when unavailable.
    public async Task<byte[]?> IconAsync(AugmentCatalog catalog, AugmentEntry entry, CancellationToken ct)
    {
        if (entry.IconPath is null || catalog.Data.Synthetic || !IconPathPattern().IsMatch(entry.IconPath)) return null;
        var file = Path.Combine(IconDirectory(catalog.Data.Patch), Path.GetFileName(entry.IconPath));
        return await downloader.GetCachedAsync(new($"{CDragon}{catalog.Data.Patch}/game/{entry.IconPath}"), file, 1 << 20, ct);
    }

    static string ValidPatch(string patch) =>
        CdPatch().IsMatch(patch) ? patch : throw new ArgumentException($"Invalid patch: {patch}");

    [GeneratedRegex(@"^(\d{1,3})\.(\d{1,3})\.\d{1,3}$")] private static partial Regex DdVersion();
    [GeneratedRegex(@"^\d{1,3}\.\d{1,3}$")] private static partial Regex CdPatch();
    [GeneratedRegex(@"@([A-Za-z0-9_]+)@|\{\{\s*([A-Za-z0-9_]+)\s*\}\}")] private static partial Regex PlaceholderName();
    [GeneratedRegex(@"^assets/ux/(cherry|kiwi)/augments/icons/[a-z0-9_]+\.png$")] private static partial Regex IconPathPattern();
}
