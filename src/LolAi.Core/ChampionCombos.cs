using System.Text.Json;

namespace LolAi.Core;

// One researched combination (config/champion-combos.json). Kind "ultimate": near-infinite ultimate, simulated
// on patch data; kind "alternative": another special playstyle from web sources, checked against card/kit text.
// Verification: "simulated", "web+simulated" or "web+text".
public sealed record ChampionCombo(string Champion, string[] Augments, string SkillPoints, string Note, string Simulated,
    string Verification, string[] Sources, string? Conflict = null, string Kind = "ultimate", string Style = "近乎无限大招");

public sealed class ChampionCombos
{
    readonly ChampionCombo[] entries;
    public static ChampionCombos Empty { get; } = new([]);
    public IReadOnlyList<ChampionCombo> Entries => entries;
    ChampionCombos(ChampionCombo[] list) => entries = list;

    sealed record File(int SchemaVersion, ChampionCombo[] Entries);

    public static ChampionCombos Load(string path, AugmentCatalog catalog, List<string> warnings)
    {
        var file = JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty champion combo file.");
        if (file.SchemaVersion != 1) throw new InvalidDataException("Unsupported champion combo schema.");
        var kept = new List<ChampionCombo>();
        foreach (var e in file.Entries)
        {
            var missing = e.Augments.Where(id => catalog.Get(id) is null).ToArray();
            if (missing.Length > 0) { warnings.Add($"英雄组合：{e.Champion} 的 {string.Join("、", missing)} 不在当前目录中，已忽略该组合"); continue; }
            if (e.Kind is not ("ultimate" or "alternative")) { warnings.Add($"英雄组合：{e.Champion} 的类型 {e.Kind} 无效，已忽略"); continue; }
            if (e.Verification is not ("simulated" or "web+simulated" or "web+text")) { warnings.Add($"英雄组合：{e.Champion} 的核实级别 {e.Verification} 无效，已忽略"); continue; }
            if (e.Verification.StartsWith("web", StringComparison.Ordinal) && (e.Sources is not { Length: > 0 } || e.Sources.Any(s => !s.StartsWith("https://", StringComparison.Ordinal))))
            { warnings.Add($"英雄组合：{e.Champion} 标为网络来源但缺少有效链接，已忽略"); continue; }
            kept.Add(e);
        }
        return new([.. kept]);
    }

    // Combos for this champion that involve an offered or already confirmed augment.
    public ChampionCombo[] Match(string championKey, IEnumerable<string> augmentIds)
    {
        var ids = augmentIds.ToHashSet(StringComparer.Ordinal);
        return [.. entries.Where(e => e.Champion.Equals(championKey, StringComparison.OrdinalIgnoreCase) && e.Augments.Any(ids.Contains))];
    }

    public static string Describe(ChampionCombo c, AugmentCatalog catalog) =>
        $"[{(c.Kind == "ultimate" ? "大招频率" : "其它玩法")}：{c.Style}] {string.Join(" + ", c.Augments.Select(catalog.DisplayName))}｜加点：{c.SkillPoints}｜{c.Note}｜" +
        (c.Kind == "ultimate" ? $"模拟：{c.Simulated}｜" : "") +
        c.Verification switch { "web+simulated" => "网络来源，机制已用数据模拟核对", "web+text" => "网络来源，机制与卡面/技能原文一致，未实战验证", _ => "仅数据模拟，未找到网络来源" } +
        (c.Conflict is null ? "" : $"｜分歧：{c.Conflict}");
}
