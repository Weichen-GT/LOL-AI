namespace LolAi.Core;

// Champion state outside augments: haste from items, and the stats that convert into haste.
public sealed record ComboInput(double ItemAbilityHaste, double ItemUltimateHaste, double AbilityPower = 0,
    double BonusAttackSpeedPercent = 0, double AttacksPerSecond = 0);

// An augment the simulator can model. Values are 16.24 kiwi.bin.json data values or effect-text numbers.
public sealed record ModeledAugment(string Id, string Name, Func<ComboInput, (double AbilityHaste, double UltimateHaste)> Haste,
    Func<SimAugments, ComboInput, SimAugments> Effect, string? Assumption = null)
{
    public bool NeedsPlanSearch => Id == "ARAM_Archmage";
}

public sealed record ComboResult(ModeledAugment[] Augments, UltimateSimulator.Plan Plan, double AbilityHaste, double UltimateHaste)
{
    public string Names => Augments.Length == 0 ? "（无）" : string.Join(" + ", Augments.Select(a => a.Name));
}

// Enumerates combinations of modeled augments and simulates each (with the best skill ranks and held-back
// abilities when Archmage is in the combination), ranking them by ultimate frequency.
public static class UltimateCombos
{
    static (double, double) None(ComboInput _) => (0, 0);
    static SimAugments Same(SimAugments a, ComboInput _) => a;

    public static readonly ModeledAugment[] Modeled =
    [
        new("ARAM_Archmage", "大法师", None, (a, _) => a with { Archmage = true }, "返还目标的选取规则未知，按“只返还冷却中的技能”计算"),
        new("ARAM_UltimateRevolution", "终极变革", None, (a, _) => a with { UltimateRevolution = true }),
        new("UltimateAwakening", "终极觉醒", None, (a, _) => a with { UltimateAwakening = true }),
        new("Overloaded", "超负荷（卡面为大招时）", None, (a, _) => a with { OverloadedOnR = true }, "仅当卡面写的是大招"),
        new("ARAM_MysticPunch", "秘术之拳", None, (a, i) => a with { MysticPunch = true, AttacksPerSecond = i.AttacksPerSecond }, "假设普攻不间断且对大招也生效（卡面写“你技能”，数据另有未说明的 MinCDR 0.5）"),
        new("ARAM_Recursion", "递归", _ => (60, 0), Same),
        new("InfiniteRecursion", "无限递归", _ => (60, 0), Same, "不含击杀/助攻叠加"),
        new("Flash2", "第二次闪现", _ => (70, 0), Same),
        new("UltimateRecursion", "终极循环", _ => (0, 50), Same),
        new("ARAM_StuckInHereWithMe", "笼中困兽", _ => (0, 30), Same),
        new("ARAM_Eureka", "尤里卡", i => (0.30 * i.AbilityPower, 0), Same, "按输入的法强"),
        new("ARAM_Purist_Caster", "纯粹施法者", i => (0.65 * i.BonusAttackSpeedPercent, 0), Same, "只算攻速转急速，百分比冷却缩减数值未知未计入"),
    ];

    public static ComboResult Evaluate(SpellTiming[] spells, ComboInput input, ModeledAugment[] combo, RefundPool pool, int runs = 8)
    {
        double ah = input.ItemAbilityHaste, uh = input.ItemUltimateHaste;
        var aug = new SimAugments();
        foreach (var a in combo)
        {
            var (h, u) = a.Haste(input);
            ah += h; uh += u;
            aug = a.Effect(aug, input);
        }
        UltimateSimulator.Plan plan;
        if (combo.Any(a => a.NeedsPlanSearch)) plan = UltimateSimulator.BestPlans(spells, ah, uh, aug, pool, runs)[0];
        else
        {
            var ranks = spells.Select(s => s.Slot == "R" ? 3 : 5).ToArray();
            plan = new(ranks, [.. spells.Select(s => s.Slot)], UltimateSimulator.Run(spells, ranks, ah, uh, aug, pool, runs));
        }
        return new(combo, plan, ah, uh);
    }

    // All combinations of up to maxSize modeled augments (optionally always including `owned`), best first.
    public static ComboResult[] Search(SpellTiming[] spells, ComboInput input, int maxSize, RefundPool pool,
        IReadOnlyCollection<string>? owned = null, Func<ModeledAugment, bool>? usable = null)
    {
        var fixedAugs = Modeled.Where(m => owned?.Contains(m.Id) == true).ToArray();
        var pool2 = Modeled.Where(m => owned?.Contains(m.Id) != true && (usable?.Invoke(m) ?? true)).ToArray();
        var combos = new List<ModeledAugment[]>();
        void Add(int start, List<ModeledAugment> current)
        {
            combos.Add([.. fixedAugs, .. current]);
            if (current.Count + fixedAugs.Length >= maxSize) return;
            for (var i = start; i < pool2.Length; i++) { current.Add(pool2[i]); Add(i + 1, current); current.RemoveAt(current.Count - 1); }
        }
        Add(0, []);
        var results = new ComboResult[combos.Count];
        Parallel.For(0, combos.Count, i => results[i] = Evaluate(spells, input, combos[i], pool));
        return [.. results.OrderBy(r => r.Plan.Result.MeanInterval).ThenBy(r => r.Augments.Length)];
    }
}
