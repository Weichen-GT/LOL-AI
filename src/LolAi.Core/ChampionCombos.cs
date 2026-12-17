using System.Text.Json;

namespace LolAi.Core;

// One researched ultimate-frequency combination (config/champion-combos.json): simulated on patch data,
// optionally corroborated by web sources. Verification: "simulated" or "web+simulated".
public sealed record ChampionCombo(string Champion, string[] Augments, string SkillPoints, string Note, string Simulated,
    string Verification, string[] Sources, string? Conflict = null);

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
            if (e.Verification is not ("simulated" or "web+simulated")) { warnings.Add($"英雄组合：{e.Champion} 的核实级别 {e.Verification} 无效，已忽略"); continue; }
            if (e.Verification == "web+simulated" && (e.Sources is not { Length: > 0 } || e.Sources.Any(s => !s.StartsWith("https://", StringComparison.Ordinal))))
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
        $"{string.Join(" + ", c.Augments.Select(catalog.DisplayName))}｜加点：{c.SkillPoints}｜{c.Note}｜模拟：{c.Simulated}｜" +
        (c.Verification == "web+simulated" ? "网络来源，机制已用数据核对" : "仅数据模拟，未找到网络来源") +
        (c.Conflict is null ? "" : $"｜分歧：{c.Conflict}");
}
