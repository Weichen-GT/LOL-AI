using System.Collections.Concurrent;
using System.Globalization;

namespace LolAi.Core;

// Owner strategy (2026-12-17): near-infinite ultimate first, else a special playstyle, else the conventional best.
// The first two confirmed augments (start and level 7) set the direction; later offers are judged against it.
public static class UltimateStrategy
{
    public const int LockAfter = 2;

    public static string Direction(AugmentCatalog catalog, string championKey, IEnumerable<AugmentChoice> confirmed,
        IReadOnlyDictionary<string, ChampionAbility>? slots = null)
    {
        var first = confirmed.OrderBy(c => c.Round).Take(LockAfter).Select(c => c.Id).ToArray();
        var combos = catalog.Combos.Entries.Where(e => e.Champion.Equals(championKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        string? ultimate = first.FirstOrDefault(id =>
            combos.Any(e => e.Kind == "ultimate" && e.Augments.Contains(id)) ||
            (catalog.Get(id) is { } a && catalog.UltimateTags.Evaluate(a, slots?.GetValueOrDefault(id))?.Rank == 0));
        var alternative = combos.FirstOrDefault(e => e.Kind == "alternative" && e.Augments.Any(first.Contains));
        var picked = first.Length == 0 ? "尚无" : string.Join("、", first.Select(catalog.DisplayName));
        if (first.Length < LockAfter)
            return $"未定调（前两张已选：{picked}）：候选优先无限大招，其次特殊玩法，最后常规最优";
        if (ultimate is not null)
            return $"主线：无限大招（定调依据：{catalog.DisplayName(ultimate)}）。之后的牌优先补大招频率；与大招路线冲突的玩法排后";
        if (alternative is not null)
            return $"主线：特殊玩法「{alternative.Style}」（定调依据：{picked}）。之后出现的大招牌：不挑出装的急速/刷新牌可作额外收益；" +
                "需要大量急速才成立的核心牌（如大法师）按 options 的 ultimateProjection 判断以现有出装能否明显缩短大招，否则不改道";
        return $"主线：常规最优（前两张 {picked} 均不属于大招或特殊玩法组合）。之后出现的大招牌按 ultimateProjection 判断是否值得改道，装备基本无法大改";
    }

    static readonly ConcurrentDictionary<string, string?> cache = new();

    // Simulated ultimate interval before/after taking `optionId`, at the player's current ability haste,
    // rank-3 ultimate and best skill points. Null when the option has no modeled ultimate effect.
    public static string? Projection(SpellTiming[] spells, string championKey, double currentAbilityHaste, double itemUltimateHaste,
        double abilityPower, double attacksPerSecond, string[] confirmedIds, string optionId, bool overloadedOnR)
    {
        bool Usable(ModeledAugment m) => m.Id != "Overloaded" || overloadedOnR;
        var option = UltimateCombos.Modeled.FirstOrDefault(m => m.Id == optionId);
        if (option is null || !Usable(option) || spells.All(s => s.Slot != "R")) return null;
        var key = string.Join("|", championKey, Math.Round(currentAbilityHaste), itemUltimateHaste, Math.Round(abilityPower / 20),
            Math.Round(attacksPerSecond, 1), string.Join(",", confirmedIds.Order()), optionId, overloadedOnR);
        return cache.GetOrAdd(key, _ =>
        {
            var owned = UltimateCombos.Modeled.Where(m => confirmedIds.Contains(m.Id) && Usable(m)).ToArray();
            // Live ability haste already includes owned augments' ability haste; their ultimate haste and effects do not show in stats.
            var input = new ComboInput(currentAbilityHaste, itemUltimateHaste, abilityPower, 0, attacksPerSecond);
            static ModeledAugment Owned(ModeledAugment m) => m with { Haste = i => (0, m.Haste(i).UltimateHaste) };
            var before = UltimateCombos.Evaluate(spells, input, [.. owned.Select(Owned)], RefundPool.OnCooldownOnly, 3);
            var after = UltimateCombos.Evaluate(spells, input, [.. owned.Select(Owned), option], RefundPool.OnCooldownOnly, 3);
            string S(double v) => double.IsInfinity(v) ? "无" : v.ToString("0.#", CultureInfo.InvariantCulture) + "秒";
            var ranks = string.Join(" ", spells.Select((s, i) => $"{s.Slot}{after.Plan.Ranks[i]}"));
            return $"大招约每{S(before.Plan.Result.MeanInterval)}→{S(after.Plan.Result.MeanInterval)}（模拟上限：当前技能急速{currentAbilityHaste:0}、R三级、加点{ranks}、循环放{string.Join("+", after.Plan.Cast)}）";
        });
    }
}
