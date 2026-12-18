using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolAi.Core;

public enum AugmentRarity { Unknown, Silver, Gold, Prismatic }

// One augment as offered in a specific mode and patch. Id is the stable AugmentNameId from
// game data (e.g. ARAM_UltimateUnstoppable); PlatformId is the client numeric ID.
public sealed record AugmentEntry(
    string Id, int PlatformId, Dictionary<string, string> Names, AugmentRarity Rarity,
    string Description, bool EffectKnown, string[] UnresolvedValues, string? IconPath, string[] Tags)
{
    public string Name(string locale) => Names.TryGetValue(locale, out var n) ? n : Names.Values.FirstOrDefault() ?? Id;
}

public sealed record AugmentCatalogData(
    int SchemaVersion, string Patch, string ContentVersion, string Mode, string PrimaryLocale,
    bool Synthetic, string Source, string[] Notes, AugmentEntry[] Augments);

public enum TitleMatchKind { Exact, Alias, Ambiguous, Near, Unknown }

public sealed record TitleMatch(TitleMatchKind Kind, string Text, AugmentEntry[] Candidates, string? Locale)
{
    public bool IsConfident => Kind is TitleMatchKind.Exact or TitleMatchKind.Alias && Candidates.Length == 1;
    public AugmentEntry? Single => IsConfident ? Candidates[0] : null;
}

public sealed class AugmentCatalog
{
    // 2: spell calculations resolved. Older cached catalogs still load but are rebuilt by CatalogStore.
    public const int SchemaVersion = 2;
    public const int MinimumSchemaVersion = 1;
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    readonly Dictionary<string, AugmentEntry> byId = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<AugmentEntry>> primary = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<(AugmentEntry Entry, string Locale)>> aliases = new(StringComparer.Ordinal);

    public AugmentCatalogData Data { get; }
    public string Version => $"{Data.Patch}/{Data.Mode}/{Data.PrimaryLocale}{(Data.Synthetic ? "/synthetic" : "")}";
    public IReadOnlyCollection<AugmentEntry> Augments => byId.Values;

    public AugmentCatalog(AugmentCatalogData data)
    {
        if (data.SchemaVersion < MinimumSchemaVersion || data.SchemaVersion > SchemaVersion) throw new InvalidDataException("Unsupported catalog schema.");
        if (string.IsNullOrWhiteSpace(data.Patch) || string.IsNullOrWhiteSpace(data.PrimaryLocale))
            throw new InvalidDataException("Catalog requires patch and locale.");
        Data = data;
        foreach (var a in data.Augments)
        {
            if (string.IsNullOrWhiteSpace(a.Id) || !byId.TryAdd(a.Id, a))
                throw new InvalidDataException($"Missing or duplicate augment ID: {a.Id}");
            foreach (var (locale, name) in a.Names)
            {
                var key = TextNormalizer.Title(name);
                if (key.Length == 0) continue;
                if (locale == data.PrimaryLocale) Add(primary, key, a);
                else
                {
                    if (!aliases.TryGetValue(key, out var list)) aliases[key] = list = [];
                    if (!list.Any(x => x.Entry.Id == a.Id)) list.Add((a, locale));
                }
            }
        }
    }

    static void Add(Dictionary<string, List<AugmentEntry>> map, string key, AugmentEntry a)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        if (!list.Contains(a)) list.Add(a);
    }

    public AugmentEntry? Get(string id) => byId.GetValueOrDefault(id);
    // Classification of augments by relation to the ultimate; empty until loaded from config.
    public UltimateTags UltimateTags { get; set; } = UltimateTags.Empty;
    public ChampionCombos Combos { get; set; } = ChampionCombos.Empty;
    public AugmentAxes Axes { get; set; } = AugmentAxes.Empty;
    public string DisplayName(string id) => Get(id)?.Name(Data.PrimaryLocale) ?? id;

    // Strict normalized match in the client locale first, then alias locales, then a
    // one-edit near match that always requires confirmation. Never silently picks among several.
    public TitleMatch Match(string text)
    {
        var key = TextNormalizer.Title(text);
        if (key.Length == 0) return new(TitleMatchKind.Unknown, text, [], null);
        if (primary.TryGetValue(key, out var hits))
            return hits.Count == 1
                ? new(TitleMatchKind.Exact, text, [hits[0]], Data.PrimaryLocale)
                : new(TitleMatchKind.Ambiguous, text, [.. hits], Data.PrimaryLocale);
        if (aliases.TryGetValue(key, out var alias))
            return alias.Count == 1
                ? new(TitleMatchKind.Alias, text, [alias[0].Entry], alias[0].Locale)
                : new(TitleMatchKind.Ambiguous, text, [.. alias.Select(x => x.Entry)], null);
        if (key.Length >= 3)
        {
            var near = primary.Where(p => Math.Abs(p.Key.Length - key.Length) <= 1 && TextNormalizer.WithinOneEdit(p.Key, key))
                .SelectMany(p => p.Value).Distinct().ToArray();
            if (near.Length > 0) return new(TitleMatchKind.Near, text, near, Data.PrimaryLocale);
        }
        return new(TitleMatchKind.Unknown, text, [], null);
    }

    // Manual entry search across all locales and IDs.
    public IEnumerable<AugmentEntry> Search(string query)
    {
        var q = TextNormalizer.Title(query);
        if (q.Length == 0) return byId.Values.OrderBy(a => a.Name(Data.PrimaryLocale), StringComparer.Ordinal);
        return byId.Values.Where(a => TextNormalizer.Title(a.Id).Contains(q) ||
                a.Names.Values.Any(n => TextNormalizer.Title(n).Contains(q)))
            .OrderBy(a => a.Names.Values.Any(n => TextNormalizer.Title(n) == q) ? 0 : 1)
            .ThenBy(a => a.Name(Data.PrimaryLocale), StringComparer.Ordinal);
    }

    public string Serialize() => JsonSerializer.Serialize(Data, Json);
    public static AugmentCatalog Parse(string json) =>
        new(JsonSerializer.Deserialize<AugmentCatalogData>(json, Json) ?? throw new InvalidDataException("Empty catalog."));
}

public static class TextNormalizer
{
    // NFKC, drop whitespace, punctuation and symbols, lowercase Latin. Chinese OCR often inserts spaces.
    public static string Title(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c) || char.IsControl(c)) continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static bool WithinOneEdit(string a, string b)
    {
        if (a == b) return true;
        if (Math.Abs(a.Length - b.Length) > 1) return false;
        int i = 0, j = 0, edits = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (a.Length > b.Length) i++;
            else if (a.Length < b.Length) j++;
            else { i++; j++; }
        }
        return edits + (a.Length - i) + (b.Length - j) <= 1;
    }
}
