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
            var (values, calcs) = SpellData(input.ModeBin, Str(v, "RootSpell"));
            var unresolved = new List<string>();
            var description = rawDesc is null ? "" : Resolve(rawDesc, values, unresolved, calcs, input.PrimaryStrings);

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

    static (Dictionary<string, double[]> Values, Dictionary<string, JsonElement> Calcs) SpellData(JsonElement bin, string? rootSpell)
    {
        var values = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        var calcs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (rootSpell is null || !bin.TryGetProperty(rootSpell, out var spell) || !spell.TryGetProperty("mSpell", out var m))
            return (values, calcs);
        if (m.TryGetProperty("DataValues", out var dv) && dv.ValueKind == JsonValueKind.Array)
            foreach (var d in dv.EnumerateArray())
                if (Str(d, "name") is { } name && d.TryGetProperty("values", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    values[name] = arr.EnumerateArray().Select(x => x.TryGetDouble(out var n) ? n : double.NaN).ToArray();
        if (m.TryGetProperty("mSpellCalculations", out var sc) && sc.ValueKind == JsonValueKind.Object)
            foreach (var c in sc.EnumerateObject()) calcs[c.Name] = c.Value.Clone();
        return (values, calcs);
    }

    // CommunityDragon writes names it cannot reverse as "{fnv1a32(lowercase name)}".
    public static string BinHash(string name)
    {
        uint h = 0x811c9dc5;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(name.ToLowerInvariant())) h = (h ^ b) * 0x01000193;
        return "{" + h.ToString("x8") + "}";
    }

    static bool TryGet<TV>(IReadOnlyDictionary<string, TV> map, string name, out TV value) =>
        map.TryGetValue(name, out value!) || map.TryGetValue(BinHash(name), out value!);

    static double? Constant(IReadOnlyDictionary<string, double[]> values, string? name) =>
        name is not null && TryGet(values, name, out var arr) && arr.Length > 0 && !double.IsNaN(arr[0]) && arr.All(x => x == arr[0]) ? arr[0] : null;

    static readonly string[] StatNames = ["魔法攻击", "物理防御", "物理攻击", "攻击速度", "攻击前摇", "魔法防御", "移动速度", "暴击机率", "暴击伤害",
        "冷却缩减", "技能加速", "最大生命值", "当前生命值", "已损失生命值"];

    static string Num(double v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    // Evaluates a GameCalculation from spell data. Returns null for unsupported shapes (left as "?").
    static string? Evaluate(JsonElement calc, IReadOnlyDictionary<string, double[]> values, double factor)
    {
        if (!calc.TryGetProperty("mFormulaParts", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
        var percent = calc.TryGetProperty("mDisplayAsPercent", out var dp) && dp.ValueKind == JsonValueKind.True;
        var scale = factor * (percent ? 100 : 1);
        string Fmt(double v) => Num(v * scale) + (percent ? "%" : "");
        double number = 0;
        var hasNumber = false;
        var texts = new List<string>();
        foreach (var part in parts.EnumerateArray())
        {
            double D(string key) => part.TryGetProperty(key, out var x) && x.TryGetDouble(out var n) ? n : 0;
            string Stat()
            {
                var id = part.TryGetProperty("mStat", out var st) && st.TryGetInt32(out var si) ? si : 0;
                var formula = part.TryGetProperty("mStatFormula", out var sf) && sf.TryGetInt32(out var fi) ? fi : 0;
                return (formula == 2 ? "额外" : formula == 1 ? "基础" : "") + (id >= 0 && id < StatNames.Length ? StatNames[id] : "属性");
            }
            switch (Str(part, "__type"))
            {
                case "NumberCalculationPart": number += D("mNumber"); hasNumber = true; break;
                case "NamedDataValueCalculationPart":
                    if (Constant(values, Str(part, "mDataValue")) is not double named) return null;
                    number += named; hasNumber = true; break;
                case "StatByNamedDataValueCalculationPart":
                    if (Constant(values, Str(part, "mDataValue")) is not double ratio) return null;
                    texts.Add($"{Num(ratio * 100 * factor)}%{Stat()}"); break;
                case "StatByCoefficientCalculationPart":
                    texts.Add($"{Num(D("mCoefficient") * 100 * factor)}%{Stat()}"); break;
                case "ByCharLevelInterpolationCalculationPart":
                    texts.Add($"{Fmt(D("mStartValue"))}–{Fmt(D("mEndValue"))}（随等级）"); break;
                case "ByCharLevelBreakpointsCalculationPart":
                {
                    var value = D("mLevel1Value");
                    var steps = new List<string> { Fmt(value) };
                    if (part.TryGetProperty("mBreakpoints", out var bps) && bps.ValueKind == JsonValueKind.Array)
                        foreach (var bp in bps.EnumerateArray())
                        {
                            value += bp.TryGetProperty("mAdditionalBonusAtThisLevel", out var add) && add.TryGetDouble(out var a) ? a : 0;
                            var level = bp.TryGetProperty("mLevel", out var lv) && lv.TryGetInt32(out var l) ? l : 0;
                            steps.Add($"{level}级起{Fmt(value)}");
                        }
                    texts.Add(string.Join("，", steps));
                    break;
                }
                default: return null;
            }
        }
        if (calc.TryGetProperty("mMultiplier", out var mm))
        {
            double? multiplier = Str(mm, "__type") switch
            {
                "NumberCalculationPart" => mm.TryGetProperty("mNumber", out var mn) && mn.TryGetDouble(out var x) ? x : null,
                "NamedDataValueCalculationPart" => Constant(values, Str(mm, "mDataValue")),
                _ => null
            };
            if (multiplier is not double mul || texts.Count > 0) return null;
            number *= mul;
        }
        var result = string.Join(" + ", (hasNumber ? [Fmt(number)] : Array.Empty<string>()).Concat(texts));
        if (result.Length == 0) return null;
        if (hasNumber && texts.Count == 0 && calc.TryGetProperty("mRangedMultiplier", out var rm) &&
            rm.TryGetProperty("mNumber", out var rmn) && rmn.TryGetDouble(out var mult) && mult != 1)
            result += $"（远程 {Num(Math.Round(number * mult * scale, 1))}{(percent ? "%" : "")}）";
        return result;
    }

    // Placeholders resolve from the mode spell's constant data values or its spell calculations
    // (constants, data values, level interpolation/breakpoints, stat ratios, melee/ranged split).
    // Anything else (level-indexed arrays, unknown calculation parts, templates) becomes "?" and is reported.
    public static string Resolve(string raw, IReadOnlyDictionary<string, double[]> values, List<string> unresolved,
        IReadOnlyDictionary<string, JsonElement>? calcs = null, IReadOnlyDictionary<string, string>? strings = null)
    {
        var text = raw.Replace("&nbsp;", " ");
        text = BreakTag().Replace(text, "\n");
        text = Tag().Replace(text, "");
        text = IconToken().Replace(text, "");
        text = Placeholder().Replace(text, m =>
        {
            var name = m.Groups["name"].Value;
            var factor = m.Groups["mul"].Success && double.TryParse(m.Groups["mul"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 1;
            if (Constant(values, name) is double constant) return Num(constant * factor);
            if (calcs is not null && TryGet(calcs, name, out var calc) && Evaluate(calc, values, factor) is { } evaluated) return evaluated;
            // Ability augments name the champion spell chosen at pick time; not a numeric unknown.
            if (name.Equals("SpellName", StringComparison.OrdinalIgnoreCase)) return "某技能";
            // Keyword references (e.g. Item_Keyword_OnHit) are localized strings.
            if (strings is not null && strings.TryGetValue(name.ToLowerInvariant(), out var keyword))
                return IconToken().Replace(Tag().Replace(keyword, ""), "").Trim();
            unresolved.Add(name);
            return "?";
        });
        // Per-champion templates (e.g. the player's spell name) cannot be known from the catalog.
        text = Template().Replace(text, m =>
        {
            if (m.Groups[1].Value.Equals("Spellname", StringComparison.OrdinalIgnoreCase)) return "某技能";
            if (strings is not null && strings.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var keyword))
                return IconToken().Replace(Tag().Replace(keyword, ""), "").Trim();
            unresolved.Add(m.Groups[1].Value);
            return "?";
        });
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
