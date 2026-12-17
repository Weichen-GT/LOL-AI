using System.Text.Json;
using System.Text.RegularExpressions;

namespace LolAi.Core;

public sealed record ChampionRef(string Key, int NumericId, string Name, string Title);
public sealed record UltimateInfo(string Name, string Cooldown, int? MaxCharges, string Description);
public sealed record ItemRef(int Id, string? Name, bool Verified);

// Data Dragon champion/item names for one patch, using the NA client Chinese locale.
// Mode-specific item IDs absent from Data Dragon stay unverified; no prefix stripping or name guessing.
public sealed partial class DataDragon(SafeDownloader downloader, string root)
{
    public const string Locale = "zh_MY";
    readonly Dictionary<string, ChampionRef> champions = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, string> items = new();
    public string Version { get; private set; } = "";
    public IReadOnlyCollection<ChampionRef> Champions => champions.Values;

    string Cdn(string path) => $"https://ddragon.leagueoflegends.com/cdn/{Version}/{path}";
    string CachePath(string file) => Path.Combine(root, "ddragon", Version, Locale, file);

    public async Task LoadAsync(string version, CancellationToken ct)
    {
        if (!VersionPattern().IsMatch(version)) throw new ArgumentException("Invalid Data Dragon version.");
        Version = version;
        using var c = JsonDocument.Parse(await downloader.GetCachedAsync(new(Cdn($"data/{Locale}/champion.json")), CachePath("champion.json"), 1 << 23, ct));
        using var i = JsonDocument.Parse(await downloader.GetCachedAsync(new(Cdn($"data/{Locale}/item.json")), CachePath("item.json"), 1 << 23, ct));
        champions.Clear();
        items.Clear();
        foreach (var p in c.RootElement.GetProperty("data").EnumerateObject())
        {
            var v = p.Value;
            champions[p.Name] = new(p.Name, int.TryParse(v.GetProperty("key").GetString(), out var n) ? n : 0,
                v.GetProperty("name").GetString() ?? p.Name, v.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "");
        }
        foreach (var p in i.RootElement.GetProperty("data").EnumerateObject())
            if (int.TryParse(p.Name, out var id)) items[id] = p.Value.GetProperty("name").GetString() ?? p.Name;
    }

    // Accepts a stable key ("Ashe"), a raw Live Client key, a numeric ID, or a localized name.
    public ChampionRef? FindChampion(string text)
    {
        const string prefix = "game_character_displayname_";
        var key = text.Trim();
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) key = key[prefix.Length..];
        if (champions.TryGetValue(key, out var c)) return c;
        if (int.TryParse(key, out var n)) return champions.Values.FirstOrDefault(x => x.NumericId == n);
        var norm = TextNormalizer.Title(key);
        var byName = champions.Values.Where(x => TextNormalizer.Title(x.Name) == norm).ToArray();
        return byName.Length == 1 ? byName[0] : null;
    }

    public ItemRef Item(int id) => items.TryGetValue(id, out var name) ? new(id, name, true) : new(id, null, false);

    public async Task<UltimateInfo?> UltimateAsync(string championKey, CancellationToken ct)
    {
        if (!champions.ContainsKey(championKey) || !KeyPattern().IsMatch(championKey)) return null;
        using var doc = JsonDocument.Parse(await downloader.GetCachedAsync(
            new(Cdn($"data/{Locale}/champion/{championKey}.json")), CachePath($"champion-{championKey}.json"), 1 << 22, ct));
        var spells = doc.RootElement.GetProperty("data").GetProperty(championKey).GetProperty("spells");
        if (spells.GetArrayLength() < 4) return null;
        var r = spells[3];
        int? charges = r.TryGetProperty("maxammo", out var ammo) && int.TryParse(ammo.GetString(), out var a) && a > 0 ? a : null;
        var desc = HtmlTag().Replace(r.GetProperty("description").GetString() ?? "", "");
        return new(r.GetProperty("name").GetString() ?? "R", r.GetProperty("cooldownBurn").GetString() ?? "?",
            charges, desc.Length > 160 ? desc[..160] + "…" : desc);
    }

    public string? IconPath(string kind, string file) =>
        Version.Length == 0 || !IconFile().IsMatch(file) || kind is not ("champion" or "item") ? null : Cdn($"img/{kind}/{file}");

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")] private static partial Regex VersionPattern();
    [GeneratedRegex(@"^[A-Za-z0-9]+$")] private static partial Regex KeyPattern();
    [GeneratedRegex(@"^[A-Za-z0-9_]+\.png$")] private static partial Regex IconFile();
    [GeneratedRegex(@"<[^>]{1,80}>")] private static partial Regex HtmlTag();
}
