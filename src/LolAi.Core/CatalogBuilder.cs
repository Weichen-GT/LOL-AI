using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LolAi.Core;

// Builds a compact mode-specific catalog from CommunityDragon exports of one patch:
//  - game/maps/modespecificdata/<mode>.bin.json: AugmentData (name/description keys, root spell values, icons)
//  - game/<locale>/data/menu/en_us/lol.stringtable.json: localized text as displayed in game
//  - plugins/.../<locale>/v1/cherry-augments.json: client names, rarity, display tags per platform ID
// Values are taken from the mode's own spell data, never from Arena tables.
public static partial class CatalogBuilder
{
    public sealed record Input(
        string Patch, string ContentVersion, string Mode, string PrimaryLocale, string Source,
        JsonElement ModeBin, IReadOnlyCollection<string>? ModeAugmentPaths,
        IReadOnlyDictionary<string, string> PrimaryStrings,
        IReadOnlyDictionary<string, JsonElement> ClientAugmentLists);

    public static AugmentCatalogData Build(Input input)
    {
        var notes = new List<string>();
        var client = input.ClientAugmentLists.ToDictionary(x => x.Key, x => IndexClient(x.Value));
        var entries = new List<AugmentEntry>();
        var listed = input.ModeAugmentPaths is null ? null : new HashSet<string>(input.ModeAugmentPaths, StringComparer.Ordinal);
        foreach (var obj in input.ModeBin.EnumerateObject())
        {
            var v = obj.Value;
            if (v.ValueKind != JsonValueKind.Object || Str(v, "__type") != "AugmentData") continue;
            if (listed is not null && !listed.Contains(obj.Name)) continue;
            var id = Str(v, "AugmentNameId");
            if (id is null || !v.TryGetProperty("AugmentPlatformId", out var pid) || !pid.TryGetInt32(out var platformId))
            {
                notes.Add($"Skipped AugmentData without stable ID: {obj.Name}");
                continue;
            }
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Lookup(input.PrimaryStrings, Str(v, "NameTra")) is { Length: > 0 } primaryName)
                names[input.PrimaryLocale] = primaryName;
            foreach (var (locale, list) in client)
                if (list.TryGetValue(platformId, out var c) && c.Name.Length > 0 && !names.ContainsKey(locale))
                    names[locale] = c.Name;
            if (names.Count == 0) { notes.Add($"Skipped {id}: no localized name."); continue; }

            var rawDesc = Lookup(input.PrimaryStrings, Str(v, "DescriptionTra"))
                ?? Lookup(input.PrimaryStrings, Str(v, "AugmentTooltipTra"));
            var values = SpellValues(input.ModeBin, Str(v, "RootSpell"));
            var unresolved = new List<string>();
            var description = rawDesc is null ? "" : Resolve(rawDesc, values, unresolved);

            client.TryGetValue(input.PrimaryLocale, out var own);
            var clientEntry = own?.GetValueOrDefault(platformId) ?? client.Values.Select(c => c.GetValueOrDefault(platformId)).FirstOrDefault(c => c is not null);
            var rarity = clientEntry?.Rarity ?? (v.TryGetProperty("rarity", out var r) && r.TryGetInt32(out var ri) ? FromBin(ri) : AugmentRarity.Silver);
            var icon = Str(v, "AugmentLargeIconPath") is { } iconPath && iconPath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                ? iconPath[..^4].ToLowerInvariant() + ".png" : null;
            entries.Add(new(id, platformId, names, rarity, description, rawDesc is not null,
                [.. unresolved.Distinct()], icon, clientEntry?.Tags ?? []));
        }
        if (listed is not null)
        {
            var missing = listed.Count(p => !input.ModeBin.TryGetProperty(p, out _));
            if (missing > 0) notes.Add($"{missing} listed {input.Mode} augments have no AugmentData in this export; excluded.");
        }
        var duplicateIds = entries.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (duplicateIds.Length > 0) throw new InvalidDataException("Duplicate augment IDs: " + string.Join(",", duplicateIds));
        return new(AugmentCatalog.SchemaVersion, input.Patch, input.ContentVersion, input.Mode, input.PrimaryLocale,
            false, input.Source, [.. notes], [.. entries.OrderBy(e => e.Id, StringComparer.Ordinal)]);
    }

    sealed record ClientAugment(string Name, AugmentRarity Rarity, string[] Tags);

    static Dictionary<int, ClientAugment> IndexClient(JsonElement list)
    {
        var map = new Dictionary<int, ClientAugment>();
        if (list.ValueKind != JsonValueKind.Array) return map;
        foreach (var a in list.EnumerateArray())
        {
            if (!a.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
            var rarity = Str(a, "rarity") switch
            {
                "kSilver" => AugmentRarity.Silver, "kGold" => AugmentRarity.Gold,
                "kPrismatic" => AugmentRarity.Prismatic, _ => AugmentRarity.Unknown
            };
            var tags = a.TryGetProperty("augmentDisplayTags", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 1)
                    .Select(x => x.StartsWith('k') ? x[1..] : x).ToArray()
                : [];
            map[id] = new(Str(a, "nameTRA") ?? "", rarity, tags);
        }
        return map;
    }

    static AugmentRarity FromBin(int value) => value switch
    {
        0 => AugmentRarity.Silver, 1 => AugmentRarity.Gold, 2 => AugmentRarity.Prismatic, _ => AugmentRarity.Unknown
    };

    static Dictionary<string, double[]> SpellValues(JsonElement bin, string? rootSpell)
    {
        var values = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        if (rootSpell is null || !bin.TryGetProperty(rootSpell, out var spell) ||
            !spell.TryGetProperty("mSpell", out var m) || !m.TryGetProperty("DataValues", out var dv) ||
            dv.ValueKind != JsonValueKind.Array) return values;
        foreach (var d in dv.EnumerateArray())
            if (Str(d, "name") is { } name && d.TryGetProperty("values", out var arr) && arr.ValueKind == JsonValueKind.Array)
                values[name] = arr.EnumerateArray().Select(x => x.TryGetDouble(out var n) ? n : double.NaN).ToArray();
        return values;
    }

    // Placeholders are resolved only when the mode spell defines a single constant value.
    // Anything else (calculations, level-scaled arrays) becomes "?" and is reported as unresolved.
    public static string Resolve(string raw, IReadOnlyDictionary<string, double[]> values, List<string> unresolved)
    {
        var text = raw.Replace("&nbsp;", " ");
        text = BreakTag().Replace(text, "\n");
        text = Tag().Replace(text, "");
        text = IconToken().Replace(text, "");
        text = Placeholder().Replace(text, m =>
        {
            var name = m.Groups["name"].Value;
            var factor = m.Groups["mul"].Success && double.TryParse(m.Groups["mul"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 1;
            if (values.TryGetValue(name, out var arr) && arr.Length > 0 && !double.IsNaN(arr[0]) && arr.All(x => x == arr[0]))
                return Math.Round(arr[0] * factor, 2).ToString("0.##", CultureInfo.InvariantCulture);
            unresolved.Add(name);
            return "?";
        });
        // Per-champion templates (e.g. the player's spell name) cannot be known from the catalog.
        text = Template().Replace(text, m => { unresolved.Add(m.Groups[1].Value); return "?"; });
        text = MultiNewline().Replace(text, "\n");
        return text.Trim();
    }

    static string? Lookup(IReadOnlyDictionary<string, string> strings, string? key) =>
        key is not null && strings.TryGetValue(key.ToLowerInvariant(), out var s) ? s : null;

    static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)] private static partial Regex BreakTag();
    [GeneratedRegex(@"<[^>]{1,80}>")] private static partial Regex Tag();
    [GeneratedRegex(@"%i:[A-Za-z0-9_]+%")] private static partial Regex IconToken();
    [GeneratedRegex(@"@(?<name>[A-Za-z0-9_.]+)(\*(?<mul>-?[0-9.]+))?@")] private static partial Regex Placeholder();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex MultiNewline();
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")] private static partial Regex Template();
}
