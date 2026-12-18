using System.Text.Json;

namespace LolAi.Core;

// Which build or playstyle an augment rewards (hand classification, config/augment-axes.json), and how
// that fits the champion's profile (Data Dragon role tags and attack/magic ratings). Fit is a rule hint for
// the model and the rule provider, not a win rate.
public enum BuildAxis { AD, AP, CRIT, AS, SKILL, TANK, HEAL, MOVE, ALLY, ANY, SPECIAL }

public sealed record ChampionProfile(BuildAxis[] Primary, BuildAxis[] Secondary, string DamageType)
{
    public string Summary => $"{DamageType}；主要：{BuildAxes.Names(Primary)}" + (Secondary.Length > 0 ? $"；次要：{BuildAxes.Names(Secondary)}" : "");

    // Primary role tag gives the main axes; the secondary tag adds minor ones. Damage type comes from the
    // champion's Data Dragon attack/magic ratings when present (e.g. a Marksman-tagged AP champion), else from tags.
    public static ChampionProfile From(string[] tags, int attack = 0, int magic = 0)
    {
        static BuildAxis[] Role(string tag) => tag switch
        {
            "Marksman" => [BuildAxis.AD, BuildAxis.AS, BuildAxis.CRIT],
            "Mage" => [BuildAxis.AP, BuildAxis.SKILL],
            "Assassin" => [BuildAxis.AD, BuildAxis.SKILL, BuildAxis.MOVE],
            "Fighter" => [BuildAxis.AD, BuildAxis.TANK, BuildAxis.HEAL, BuildAxis.SKILL],
            "Tank" => [BuildAxis.TANK, BuildAxis.SKILL],
            "Support" => [BuildAxis.ALLY, BuildAxis.HEAL, BuildAxis.SKILL],
            _ => []
        };
        var primary = tags.Length > 0 ? Role(tags[0]).ToList() : [];
        var secondary = tags.Skip(1).SelectMany(Role).Where(a => !primary.Contains(a)).Distinct().ToList();
        bool ad, ap;
        if (attack + magic > 0) { ad = attack >= magic - 1; ap = magic >= attack - 1; }
        else { ad = primary.Contains(BuildAxis.AD) || secondary.Contains(BuildAxis.AD); ap = primary.Contains(BuildAxis.AP) || secondary.Contains(BuildAxis.AP); }
        if (!ad) { primary.Remove(BuildAxis.AD); secondary.Remove(BuildAxis.AD); }
        if (!ap) { primary.Remove(BuildAxis.AP); secondary.Remove(BuildAxis.AP); }
        // An AP champion with a physical role tag (e.g. a Marksman-tagged mage) still scales with AP.
        if (ap && !ad && !primary.Contains(BuildAxis.AP)) primary.Insert(0, BuildAxis.AP);
        if (ad && !ap && !primary.Contains(BuildAxis.AD) && primary.Any(a => a is BuildAxis.AS or BuildAxis.CRIT)) primary.Insert(0, BuildAxis.AD);
        var damage = ad && ap ? "物理/魔法混合" : ap ? "魔法伤害英雄" : ad ? "物理伤害英雄" : "伤害类型未知";
        return new([.. primary], [.. secondary.Where(a => !primary.Contains(a))], damage);
    }
}

public sealed record AxisFit(int Rank, string Label);

public sealed class AugmentAxes
{
    public const int Fits = 0, Neutral = 1, Unrelated = 2, Mismatch = 3;
    readonly Dictionary<string, BuildAxis[]> entries;
    public static AugmentAxes Empty { get; } = new([]);
    public int Count => entries.Count;
    AugmentAxes(Dictionary<string, BuildAxis[]> e) => entries = e;

    public static AugmentAxes Load(string path, AugmentCatalog catalog, List<string> warnings)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("Unsupported augment axes schema.");
        var map = new Dictionary<string, BuildAxis[]>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("entries").EnumerateObject())
        {
            if (catalog.Get(p.Name) is null) { warnings.Add($"构筑分类：{p.Name} 不在当前目录中，已忽略"); continue; }
            var axes = new List<BuildAxis>();
            foreach (var part in (p.Value.GetString() ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (Enum.TryParse<BuildAxis>(part, out var axis) && Enum.IsDefined(axis)) axes.Add(axis);
                else warnings.Add($"构筑分类：{p.Name} 的未知类别 {part}");
            if (axes.Count > 0) map[p.Name] = [.. axes.Distinct()];
        }
        var missing = catalog.Augments.Count(a => !map.ContainsKey(a.Id));
        if (missing > 0) warnings.Add($"构筑分类：{missing} 个海克斯未分类（新版本？），这些选项不给契合度");
        return new(map);
    }

    public BuildAxis[]? Get(string id) => entries.GetValueOrDefault(id);

    public static string Name(BuildAxis a) => a switch
    {
        BuildAxis.AD => "物理", BuildAxis.AP => "法强", BuildAxis.CRIT => "暴击", BuildAxis.AS => "普攻攻速",
        BuildAxis.SKILL => "技能", BuildAxis.TANK => "坦度", BuildAxis.HEAL => "续航", BuildAxis.MOVE => "移速",
        BuildAxis.ALLY => "辅助友军", BuildAxis.ANY => "通用", _ => "特定机制"
    };

    // Rank: 0 fits a main axis, 1 neutral (universal, mechanic-specific or secondary/partial fit),
    // 2 unrelated, 3 the wrong damage type with nothing else that fits.
    public static AxisFit Fit(BuildAxis[] axes, ChampionProfile champion)
    {
        var main = axes.Where(champion.Primary.Contains).ToArray();
        var minor = axes.Where(champion.Secondary.Contains).ToArray();
        bool hasAd = champion.Primary.Contains(BuildAxis.AD) || champion.Secondary.Contains(BuildAxis.AD);
        bool hasAp = champion.Primary.Contains(BuildAxis.AP) || champion.Secondary.Contains(BuildAxis.AP);
        var wrong = axes.Where(a => (a == BuildAxis.AD && !hasAd) || (a == BuildAxis.AP && !hasAp)).ToArray();
        string N(IEnumerable<BuildAxis> list) => BuildAxes.Names(list);
        if (wrong.Length > 0 && main.Length == 0 && minor.Length == 0)
            return new(Mismatch, $"不契合：{N(wrong)}，你是{champion.DamageType}");
        if (main.Length > 0 && wrong.Length == 0) return new(Fits, $"契合：{N(main)}");
        if (main.Length > 0) return new(Neutral, $"部分契合：{N(main)}（{N(wrong)}不适合{champion.DamageType}）");
        if (minor.Length > 0) return new(Neutral, $"次要契合：{N(minor)}");
        if (axes.Contains(BuildAxis.SPECIAL)) return new(Neutral, "看英雄机制：需对照技能");
        if (axes.Contains(BuildAxis.ANY)) return new(Neutral, "通用");
        return new(Unrelated, $"无关：{N(axes)}");
    }

    // Rank from a label produced by Fit (the rule provider sees only the prompt JSON).
    public static int RankOf(string? label) => label switch
    {
        null => Neutral,
        _ when label.StartsWith("契合") => Fits,
        _ when label.StartsWith("无关") => Unrelated,
        _ when label.StartsWith("不契合") => Mismatch,
        _ => Neutral
    };
}

public static class BuildAxes
{
    public static string Names(IEnumerable<BuildAxis> axes) => string.Join("、", axes.Select(AugmentAxes.Name));
}
