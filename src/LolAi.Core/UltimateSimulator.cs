using System.Text.Json;

namespace LolAi.Core;

// Cooldown data of one ability, indexed by rank (index 0 unused). Charge abilities (MaxAmmo) recover one
// charge per Recharge[rank] seconds; Cooldown[rank] is then only the lockout between casts.
public sealed record SpellTiming(string Slot, double[] Cooldown, int[]? MaxAmmo = null, double[]? Recharge = null)
{
    public int MaxRank => Slot == "R" ? 3 : 5;
    public bool IsCharge(int rank) => MaxAmmo is not null && Recharge is not null && rank < Recharge.Length && Recharge[rank] > 0;
    // The cooldown Archmage refunds against: the charge recharge for charge abilities, else the cooldown.
    public double Base(int rank) => rank <= 0 ? 0 : IsCharge(rank) ? Recharge![rank] : rank < Cooldown.Length ? Cooldown[rank] : 0;
    public int Charges(int rank) => IsCharge(rank) ? MaxAmmo![Math.Min(rank, MaxAmmo.Length - 1)] : 1;

    public static SpellTiming[] FromBin(JsonElement root, string championKey)
    {
        var record = root.EnumerateObject().First(p => p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("__type", out var t) && t.GetString() == "CharacterRecord").Value;
        var names = record.GetProperty("spellNames");
        string[] slots = ["Q", "W", "E", "R"];
        var result = new List<SpellTiming>();
        for (var i = 0; i < Math.Min(4, names.GetArrayLength()); i++)
        {
            var path = $"Characters/{championKey}/Spells/{names[i].GetString()}";
            var entry = root.EnumerateObject().FirstOrDefault(p => p.Name.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry.Value.ValueKind != JsonValueKind.Object || !entry.Value.TryGetProperty("mSpell", out var spell)) continue;
            static double[]? Arr(JsonElement s, string key) => s.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
                ? [.. a.EnumerateArray().Select(x => x.GetDouble())] : null;
            var cd = Arr(spell, "cooldownTime") ?? [0];
            var ammo = Arr(spell, "mMaxAmmo");
            result.Add(new(slots[i], cd, ammo?.Select(x => (int)x).ToArray(), ammo is null ? null : Arr(spell, "mAmmoRechargeTime")));
        }
        return [.. result];
    }
}

// Augment effects the simulator models (16.24 values from kiwi.bin.json).
public sealed record SimAugments(
    bool Archmage = false,              // ARAM_Archmage: on cast, a random other ability is refunded 30% of the cast ability's base cooldown
    bool UltimateRevolution = false,    // refresh R after casting it, 75 s cooldown
    bool UltimateAwakening = false,     // +30 ultimate haste; after R: refresh basics, +300 basic ability haste for 15 s; 20 s cooldown
    bool OverloadedOnR = false,         // Overloaded naming R: using another ability resets R
    bool MysticPunch = false,           // each attack reduces all cooldowns by 1.25 s
    double AttacksPerSecond = 0)
{
    public const double ArchmageRefund = 0.30, RevolutionCooldown = 75, AwakeningCooldown = 20, AwakeningHaste = 300,
        AwakeningDuration = 15, AwakeningUltimateHaste = 30, MysticPunchRefund = 1.25;
}

// Refund pool assumption for Archmage (not determinable from game data, so all are simulated):
// learned abilities that have a cooldown; all learned abilities (no-cooldown ones waste the refund);
// or only abilities currently on cooldown (then an ability you hold back is never drawn).
public enum RefundPool { CooldownAbilitiesOnly, AllLearnedAbilities, OnCooldownOnly }

public sealed record SimResult(double UltimatesPerMinute, double MeanInterval);

// Monte Carlo cast loop: every ability is cast as soon as it is ready (R first), with a 0.25 s lockout
// between casts. Ignores mana, cast/travel times, targeting and deaths: an upper bound on frequency.
public static class UltimateSimulator
{
    // Steady state: the first Warmup seconds (initial charges, all abilities ready) are not counted.
    public const double Step = 0.05, CastLock = 0.25, Duration = 600, Warmup = 60;

    // cast: slots cast in the loop (null = every learned ability with a cooldown); others are held back.
    public static SimResult Run(SpellTiming[] spells, int[] ranks, double abilityHaste, double ultimateHaste, SimAugments aug,
        RefundPool pool = RefundPool.CooldownAbilitiesOnly, int runs = 40, int seed = 1, IReadOnlySet<string>? cast = null)
    {
        double gaps = 0;
        var count = 0;
        for (var run = 0; run < runs; run++)
        {
            var (sum, n) = RunOnce(spells, ranks, abilityHaste, ultimateHaste, aug, pool, new Random(seed + run), cast);
            gaps += sum;
            count += n;
        }
        if (count == 0) return new(0, double.PositiveInfinity);
        var interval = gaps / count;   // mean gap between consecutive ultimates after warm-up
        return new(60 / interval, interval);
    }

    static (double GapSum, int Gaps) RunOnce(SpellTiming[] spells, int[] ranks, double ah, double uh, SimAugments aug, RefundPool pool, Random rng, IReadOnlySet<string>? cast)
    {
        var count = spells.Length;
        var r = Array.FindIndex(spells, s => s.Slot == "R");
        if (r < 0 || ranks[r] <= 0) return (0, 0);
        var cd = new double[count];          // remaining lockout/cooldown
        var charges = new int[count];
        var recharge = new double[count];    // remaining time to the next charge
        for (var i = 0; i < count; i++) charges[i] = spells[i].Charges(ranks[i]);
        double now = 0, lastUltimate = -1, gapSum = 0; var gapCount = 0;
        double lockout = 0, revolution = 0, awakening = 0, awakeBuff = 0, nextAttack = 0;
        if (aug.UltimateAwakening) uh += SimAugments.AwakeningUltimateHaste;
        double Haste(int i) => i == r ? ah + uh : ah + (awakeBuff > 0 ? SimAugments.AwakeningHaste : 0);
        double Scaled(int i, double baseTime) => baseTime * 100 / (100 + Haste(i));
        // Abilities cast in the loop: learned, with a real cooldown (toggles and no-cooldown abilities are not spammed).
        bool Castable(int i) => ranks[i] > 0 && spells[i].Base(ranks[i]) >= 1 && (cast is null || cast.Contains(spells[i].Slot));
        bool Ready(int i) => spells[i].IsCharge(ranks[i]) ? charges[i] > 0 && cd[i] <= 0 : cd[i] <= 0;

        void Reduce(int i, double seconds)
        {
            if (spells[i].IsCharge(ranks[i]))
            {
                var max = spells[i].Charges(ranks[i]);
                while (seconds > 0 && charges[i] < max)
                {
                    var used = Math.Min(seconds, recharge[i]);
                    recharge[i] -= used;
                    seconds -= used;
                    if (recharge[i] <= 1e-9) { charges[i]++; recharge[i] = charges[i] < max ? Scaled(i, spells[i].Base(ranks[i])) : 0; }
                }
            }
            else cd[i] = Math.Max(0, cd[i] - seconds);
        }

        void Cast(int i)
        {
            var b = spells[i].Base(ranks[i]);
            if (spells[i].IsCharge(ranks[i]))
            {
                var max = spells[i].Charges(ranks[i]);
                if (charges[i] == max) recharge[i] = Scaled(i, b);
                charges[i]--;
                cd[i] = spells[i].Cooldown[Math.Min(ranks[i], spells[i].Cooldown.Length - 1)] * 100 / (100 + Haste(i));
            }
            else cd[i] = Scaled(i, b);
            lockout = CastLock;
            if (aug.Archmage && b > 0)
            {
                var targets = Enumerable.Range(0, count).Where(j => j != i && ranks[j] > 0 && pool switch
                {
                    RefundPool.AllLearnedAbilities => true,
                    RefundPool.OnCooldownOnly => spells[j].Base(ranks[j]) > 0 && (spells[j].IsCharge(ranks[j]) ? charges[j] < spells[j].Charges(ranks[j]) : cd[j] > 0),
                    _ => spells[j].Base(ranks[j]) > 0
                }).ToArray();
                if (targets.Length > 0) Reduce(targets[rng.Next(targets.Length)], SimAugments.ArchmageRefund * b);
            }
            if (i == r)
            {
                if (now >= Warmup && lastUltimate >= Warmup) { gapSum += now - lastUltimate; gapCount++; }
                lastUltimate = now;
                if (aug.UltimateRevolution && revolution <= 0) { cd[r] = 0; revolution = SimAugments.RevolutionCooldown; }
                if (aug.UltimateAwakening && awakening <= 0)
                {
                    awakening = SimAugments.AwakeningCooldown;
                    awakeBuff = SimAugments.AwakeningDuration;
                    for (var j = 0; j < count; j++)
                        if (j != r) { cd[j] = 0; charges[j] = spells[j].Charges(ranks[j]); recharge[j] = 0; }
                }
            }
            else if (aug.OverloadedOnR) cd[r] = 0;
        }

        for (now = 0; now < Duration + Warmup; now += Step)
        {
            lockout -= Step; revolution -= Step; awakening -= Step; awakeBuff -= Step;
            for (var i = 0; i < count; i++) { cd[i] = Math.Max(0, cd[i] - Step); if (spells[i].IsCharge(ranks[i])) Reduce(i, Step); }
            if (aug.MysticPunch && aug.AttacksPerSecond > 0 && (nextAttack -= Step) <= 0)
            {
                nextAttack = 1 / aug.AttacksPerSecond;
                for (var i = 0; i < count; i++) Reduce(i, SimAugments.MysticPunchRefund);
            }
            if (lockout > 0) continue;
            if (Ready(r)) { Cast(r); continue; }
            for (var i = 0; i < count; i++)
                if (i != r && Castable(i) && Ready(i)) { Cast(i); break; }
        }
        return (gapSum, gapCount);
    }

    // Best level-18 plan: basic ranks (R 3, at most 15 basic points, 0–5 each, unspent allowed) and which
    // basics to cast in the loop (the rest held back), maximizing ultimates per minute. Within 3% of the best,
    // prefer more skill points, then more abilities cast (more damage, simpler play).
    public sealed record Plan(int[] Ranks, string[] Cast, SimResult Result);

    public static Plan[] BestPlans(SpellTiming[] spells, double abilityHaste, double ultimateHaste, SimAugments aug,
        RefundPool pool = RefundPool.CooldownAbilitiesOnly, int runs = 8)
    {
        var r = Array.FindIndex(spells, s => s.Slot == "R");
        var basics = Enumerable.Range(0, spells.Length).Where(i => i != r).ToArray();
        var plans = new List<Plan>();
        for (var mask = 0; mask < 1 << basics.Length; mask++)
        {
            var cast = basics.Where((_, k) => (mask & (1 << k)) != 0).Select(i => spells[i].Slot).Append("R").ToHashSet();
            foreach (var combo in Combos(basics.Length, 5, 15))
            {
                var ranks = new int[spells.Length];
                ranks[r] = 3;
                for (var k = 0; k < basics.Length; k++) ranks[basics[k]] = combo[k];
                if (basics.Any(i => cast.Contains(spells[i].Slot) && ranks[i] == 0)) continue;   // cannot cast an unlearned ability
                plans.Add(new(ranks, [.. cast.Order()], Run(spells, ranks, abilityHaste, ultimateHaste, aug, pool, runs, 1, cast)));
            }
        }
        var best = plans.Max(x => x.Result.UltimatesPerMinute);
        return [.. plans.Where(x => x.Result.UltimatesPerMinute >= best * 0.97)
            .OrderByDescending(x => x.Ranks.Sum()).ThenByDescending(x => x.Cast.Length).ThenByDescending(x => x.Result.UltimatesPerMinute)];
    }

    static IEnumerable<int[]> Combos(int slots, int max, int budget)
    {
        if (slots == 0) { yield return []; yield break; }
        for (var v = 0; v <= Math.Min(max, budget); v++)
            foreach (var rest in Combos(slots - 1, max, budget - v))
                yield return [v, .. rest];
    }
}
