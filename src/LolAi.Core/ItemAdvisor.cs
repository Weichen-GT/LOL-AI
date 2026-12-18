using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LolAi.Core;

// Attack/Magic: Data Dragon ratings (0 = unknown). ItemTags/ItemNames: the member's completed items, so the
// rules and the model see what an enemy actually builds (armor stacking, healing, AP or AD).
// Name: the localized champion name (tactics text names enemies the way the player sees them).
public sealed record TeamMember(string Key, string[] Tags, int Attack = 0, int Magic = 0, string[]? ItemTags = null, string[]? ItemNames = null,
    string? Name = null)
{
    public string Describe() => $"{Name ?? Key}({string.Join("/", Tags)})" + (ItemNames is { Length: > 0 } n ? "[" + string.Join(",", n) + "]" : "");
}

// De-identified input for an item recommendation. Candidates are pre-filtered completed items
// with their Data Dragon stats (verified numbers); the model must choose among them.
public sealed record ItemContext(
    string Patch, ChampionFact Champion, string[] ChampionTags, int? Level, ChampionStats? Stats,
    TeamMember[] Allies, TeamMember[] Enemies, ItemRef[] Owned, AugmentFact[] Augments,
    string? PreferenceGuidance, ItemInfo[] Candidates, UltimatePlan[]? Plans = null, string[]? AugmentItemNotes = null,
    ItemInfo[]? BootOptions = null, bool OwnsBoots = false, TeamMember[]? Opponents = null,
    [property: JsonIgnore] ItemGroups? Groups = null, int[]? Previous = null, int[]? Building = null)
{
    static readonly JsonSerializerOptions Canonical = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string ToPromptJson() => JsonSerializer.Serialize(new
    {
        patch = Patch,
        champion = new { key = Champion.Key, name = Champion.Name, tags = ChampionTags, ultimate = Champion.Ultimate?.Name },
        level = Level,
        stats = Stats is { } s ? new { abilityHaste = s.AbilityHaste, attackDamage = s.AttackDamage, abilityPower = s.AbilityPower, maxHealth = s.MaxHealth } : null,
        allies = Allies.Select(a => $"{a.Key}({string.Join("/", a.Tags)})"),
        enemies = Enemies.Select(e => e.Describe()),
        opponents = Opponents is { Length: > 0 } opp ? opp.Select(e => e.Describe()) : null,
        owned = Owned.Select(i => i.Verified ? $"{i.Id}:{i.Name}" : $"{i.Id}:未验证"),
        augments = Augments.Select(a => new { name = a.Name, effect = a.Effect, ultimate = a.Ultimate }),
        augmentItems = AugmentItemNotes is { Length: > 0 } notes ? notes : null,
        preference = PreferenceGuidance,
        candidates = Candidates.Select(c => new { id = c.Id.ToString(), name = c.Name, gold = c.Gold, stats = c.Stats,
            ultimate = c.Ultimate, note = c.PlainText.Length > 0 ? c.PlainText : null, group = Groups?.NameOf(c.Id) }),
        ownsBoots = OwnsBoots,
        previous = Previous is { Length: > 0 } prev ? prev.Select(id => id.ToString()) : null,
        building = Building is { Length: > 0 } bld ? bld.Select(id => id.ToString()) : null,
        bootOptions = BootOptions is { Length: > 0 } boots ? boots.Select(b => new { id = b.Id.ToString(), name = b.Name, gold = b.Gold, stats = b.Stats }) : null,
        ultimatePlans = Plans is { Length: > 0 } plans ? plans.Select(p => new
        {
            route = p.Route, items = p.Items.Select(i => $"{i.Id}:{i.Name}"), abilityHaste = p.AbilityHaste, ultimateHaste = p.UltimateHaste,
            projection = p.Projection, ultimatePassives = p.Passives.Length == 0 ? null : p.Passives
        }) : null
    }, Canonical);

    public string Hash(string model) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{model}\n{ItemAdvisor.PromptVersion}\n" + JsonSerializer.Serialize(this with
        {
            Allies = [.. Allies.OrderBy(a => a.Key, StringComparer.Ordinal)],
            Enemies = [.. Enemies.OrderBy(a => a.Key, StringComparer.Ordinal)],
            Owned = [.. Owned.OrderBy(o => o.Id)],
            Stats = null, Level = null,  // small stat drift should not trigger a new paid request
            Previous = null   // a hint for stability, not part of the situation
        }, Canonical))));
}

public sealed record ItemPick(int Id, string Name, string Reason);
// Boots: the boots to buy (null: none advised); BootsNote: why not / when, if no boots are advised.
// Tactics: one short line on whom to focus first.
public sealed record ItemAdvice(ItemPick[] Picks, string Basis, bool InsufficientData, string[] Warnings,
    ItemPick? Boots = null, string? BootsNote = null, string? Tactics = null);
public sealed record ItemOutcome(bool Ok, ItemAdvice? Advice, string Message, AiUsage Usage, bool Cached);

// Next-item recommendations. Deterministic candidate filtering (role, enemy damage profile,
// augments, preference) keeps the prompt small; the provider ranks and explains 3 picks.
public sealed class ItemAdvisor(IAiProvider provider, int maxCallsPerSession = 8)
{
    public const string PromptVersion = "items-v10";
    public const int Picks = 3, MaxCandidates = 15;
    readonly Dictionary<string, ItemAdvice> cache = new();
    public int CallsThisSession { get; private set; }
    public AiUsage SessionUsage { get; private set; } = AiUsage.Zero;
    public IAiProvider Provider => provider;
    public void ResetSession() { CallsThisSession = 0; SessionUsage = AiUsage.Zero; }

    public static readonly string Instructions =
        "你是《英雄联盟》海克斯大乱斗的出装助手。根据英雄定位、等级与属性、双方阵容、已有装备和已选海克斯，" +
        "从 candidates 中按优先顺序选出接下来最值得购买的 3 件装备（id 必须来自 candidates，不可重复）。" +
        "candidates 的 ultimate 字段是与终极技能相关的被动（如终极技能加速、返还大招冷却），对偏好大招频率的英雄尤其重要。" +
        "逐一检查已选海克斯效果与候选装备的具体配合（如海克斯按暴击、攻速、生命值、法强或某种技能放大），有明确配合的装备优先。" +
        "只使用输入中的装备属性，不编造数值或胜率；reason 用简体中文不超过 12 字，只写关键原因（如“+20大招急速”）。" +
        "basis 用一句不超过 30 字的中文说明为什么这样出（针对敌方伤害/坦度/回复、已选海克斯或英雄定位），给玩家看。信息严重不足时 insufficientData=true。" +
        "enemies 方括号内是该敌人已完成的装备：据此判断对方实际的物理/魔法伤害、是否堆护甲或魔抗（考虑穿透）、是否有吸血或回复（考虑带“重创”的装备）。" +
        "若输入含 ultimatePlans（玩家决定大招频率优先）：不考虑敌方阵容；3 件推荐依次取自最合适方案中尚未拥有的装备，" +
        "可结合已选海克斯在方案间取舍；basis 说明选了哪套方案及其 projection（只引用输入中的数字）。" +
        "augmentItems 列出已选海克斯要求或强化的装备：任务装备应优先完成，强化装备应优先考虑，除非与偏好明显冲突。" +
        "candidates 的 group 是互斥组：同组装备只能拥有一件（已有同组装备的候选已排除），3 件推荐中同组最多 1 件（任务海克斯另有说明的除外）。" +
        "鞋不在 candidates 中，单独决定：ownsBoots=false 时从 bootOptions 选一双写入 boots.id（按敌方伤害类型、控制、攻速或急速需求），" +
        "reason 不超过 12 字；若不建议出鞋（如已有大量移速海克斯、急需输出），boots.id 为空字符串，reason 写原因和何时补鞋。ownsBoots=true 时 boots.id 为空、reason 为空。" +
        "previous 是上次推荐且仍未购买的装备：除非已选海克斯、自己的成装或敌方出装明显改变了判断，保持这些推荐及其顺序，不要为变化而变化。" +
        "building 是玩家已买了小件、正在合成的装备：除非已选海克斯让它明显不合适，放在第一位，避免小件白买。" +
        "tactics 只写敌方英雄的攻击优先级，格式“集火 A > B > C > D > E”，脆皮核心输出在前、坦克在后，依据 enemies（或 opponents）的定位，用输入中的英雄名，不写其他内容。";

    static readonly Dictionary<string, Dictionary<string, double>> RoleWeights = new()
    {
        ["Marksman"] = new() { ["CriticalStrike"] = 3, ["AttackSpeed"] = 3, ["Damage"] = 2, ["ArmorPenetration"] = 1.5, ["OnHit"] = 1, ["LifeSteal"] = 1 },
        ["Mage"] = new() { ["SpellDamage"] = 3, ["MagicPenetration"] = 2, ["AbilityHaste"] = 1.5, ["Mana"] = 1, ["ManaRegen"] = 0.5 },
        ["Assassin"] = new() { ["Damage"] = 2.5, ["ArmorPenetration"] = 3, ["AbilityHaste"] = 1.5, ["NonbootsMovement"] = 1 },
        ["Fighter"] = new() { ["Damage"] = 2, ["Health"] = 2, ["AbilityHaste"] = 2, ["LifeSteal"] = 1, ["OnHit"] = 1, ["Tenacity"] = 0.5 },
        ["Tank"] = new() { ["Health"] = 3, ["Armor"] = 2, ["SpellBlock"] = 2, ["AbilityHaste"] = 1.5, ["Aura"] = 1, ["Tenacity"] = 0.5 },
        ["Support"] = new() { ["AbilityHaste"] = 2, ["ManaRegen"] = 2, ["Aura"] = 2, ["Health"] = 1, ["SpellDamage"] = 0.5 },
    };

    static readonly (string Text, string Tag, double Weight)[] AugmentHints =
    [
        ("暴击", "CriticalStrike", 2), ("攻击速度", "AttackSpeed", 1.5), ("技能加速", "AbilityHaste", 1.5), ("急速", "AbilityHaste", 1),
        ("魔法攻击", "SpellDamage", 1), ("物理攻击", "Damage", 1), ("生命值", "Health", 1), ("护盾", "Health", 0.5),
        ("移动速度", "NonbootsMovement", 0.5), ("治疗", "SpellVamp", 0.5)
    ];

    // Rule score: role fit + enemy damage profile + augment text hints + ultimate preference.
    public static (ItemInfo Item, double Score, string[] Why)[] Score(IEnumerable<ItemInfo> items, string[] championTags,
        TeamMember[] enemies, AugmentFact[] augments, bool prefersUltimate, IEnumerable<int> owned, string? championKey = null,
        ItemGroups? groups = null)
    {
        items = items.Where(i => i.RequiredChampion is null ||
            string.Equals(i.RequiredChampion, championKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        var have = owned.ToHashSet();
        var ownsBoots = items.Any(i => i.Boots && have.Contains(i.Id));
        var augmentIds = augments.Select(a => a.Id).ToArray();
        if (groups is not null) items = items.Where(i => groups.Conflict(i.Id, have, augmentIds) is null).ToArray();   // one-of-a-kind groups
        var weights = new Dictionary<string, double>();
        for (var r = 0; r < championTags.Length; r++)
            if (RoleWeights.TryGetValue(championTags[r], out var w))
                foreach (var (tag, value) in w) weights[tag] = weights.GetValueOrDefault(tag) + value * (r == 0 ? 1 : 0.5);
        if (prefersUltimate) enemies = [];   // owner decision: ultimate-priority builds ignore the enemy composition
        // Enemy damage: each enemy split into magic/physical by its attack/magic ratings (tags when unknown),
        // pulled toward what its completed items show; tanks count half.
        double magicThreat = 0, physicalThreat = 0;
        foreach (var e in enemies)
        {
            var share = MagicShare(e);
            var weight = e.Tags.FirstOrDefault() == "Tank" ? 0.5 : 1;
            magicThreat += weight * share;
            physicalThreat += weight * (1 - share);
        }
        int ItemCount(params string[] tags) => enemies.Sum(e => e.ItemTags?.Count(tags.Contains) ?? 0);
        var enemyTanks = enemies.Count(e => e.Tags.Contains("Tank"));
        var defensive = championTags.FirstOrDefault() is "Tank" or "Fighter" or "Support" ? 1.5 : 0.75;
        if (magicThreat > 1) weights["SpellBlock"] = weights.GetValueOrDefault("SpellBlock") + defensive * (magicThreat - 1);
        if (physicalThreat > 2) weights["Armor"] = weights.GetValueOrDefault("Armor") + defensive * (physicalThreat - 2);
        // Enemy defenses: tanks and stacked armor / magic resist items call for penetration.
        var armorItems = ItemCount("Armor");
        var resistItems = ItemCount("SpellBlock");
        if (weights.ContainsKey("ArmorPenetration")) weights["ArmorPenetration"] += (enemyTanks >= 2 ? 1 : 0) + 0.5 * Math.Max(0, armorItems - 1);
        if (weights.ContainsKey("MagicPenetration")) weights["MagicPenetration"] += (enemyTanks >= 2 ? 1 : 0) + 0.5 * Math.Max(0, resistItems - 1);
        // Enemy healing (lifesteal, omnivamp, regeneration items): anti-heal ("重创") items.
        var healers = enemies.Count(e => e.ItemTags?.Any(t => t is "LifeSteal" or "SpellVamp" or "HealthRegen") == true);
        if (healers >= 2) weights["GrievousWounds"] = 1.5 + 0.5 * (healers - 2);
        var text = string.Concat(augments.Select(a => a.Effect));
        foreach (var (hint, tag, value) in AugmentHints)
            if (text.Contains(hint)) weights[tag] = weights.GetValueOrDefault(tag) + value;
        if (prefersUltimate) weights["AbilityHaste"] = weights.GetValueOrDefault("AbilityHaste") + 2.5;

        return [.. items.Where(i => !have.Contains(i.Id) && !(i.Boots && ownsBoots))
            .Select(i =>
            {
                var hits = i.Tags.Where(weights.ContainsKey).Distinct().OrderByDescending(t => weights[t]).ToArray();
                var score = hits.Sum(t => weights[t]) + (i.Boots && !ownsBoots ? 1.5 : 0);
                // Ultimate-frequency builds: ultimate haste is the strongest signal; refunds/other ult passives next.
                // Only when the item also fits the role (an AD crit item is no use to an AP mage, whatever its ult haste).
                var roleFit = hits.Any(t => t is not ("AbilityHaste" or "CooldownReduction"));
                if (prefersUltimate && roleFit && i.UltimateHaste) { score += 4; hits = [.. hits, "UltimateHaste"]; }
                else if (prefersUltimate && roleFit && i.Ultimate is not null) { score += 1.5; hits = [.. hits, "Ultimate"]; }
                return (i, score, hits);
            })
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.i.Gold).ThenBy(x => x.i.Id)];
    }

    static readonly Dictionary<string, string> TagNames = new()
    {
        ["CriticalStrike"] = "暴击", ["AttackSpeed"] = "攻速", ["Damage"] = "攻击力", ["ArmorPenetration"] = "穿甲", ["MagicPenetration"] = "法穿",
        ["SpellDamage"] = "法强", ["AbilityHaste"] = "急速", ["Health"] = "生命", ["Armor"] = "护甲", ["SpellBlock"] = "魔抗",
        ["GrievousWounds"] = "重创", ["LifeSteal"] = "吸血", ["SpellVamp"] = "全能吸血", ["OnHit"] = "命中特效", ["UltimateHaste"] = "大招急速",
        ["Ultimate"] = "大招被动", ["Mana"] = "法力", ["ManaRegen"] = "回蓝", ["Aura"] = "光环", ["Tenacity"] = "韧性", ["NonbootsMovement"] = "移速"
    };
    static readonly string[] CounterTags = ["SpellBlock", "Armor", "GrievousWounds", "ArmorPenetration", "MagicPenetration"];

    // Local (no AI) advice between AI calls: keep the previous picks that are still buyable (not owned, no group
    // conflict), fill the gaps in rule order, and let a clearly enemy-driven counter item (anti-magic, armor,
    // anti-heal, penetration that ranks top 3 only because of the enemy items) replace the last pick.
    public static ItemAdvice RuleAdvice(ItemContext ctx, ItemAdvice? previous, IReadOnlyCollection<ItemInfo> all)
    {
        var owned = ctx.Owned.Select(o => o.Id).ToList();
        var augmentIds = ctx.Augments.Select(a => a.Id).ToArray();
        bool Fits(int id, IEnumerable<int> build) => ctx.Groups?.Conflict(id, build, augmentIds) is null;
        var prefersUlt = ctx.Plans is not null;
        var withEnemies = Score(all, ctx.ChampionTags, ctx.Enemies, ctx.Augments, prefersUlt, owned, ctx.Champion.Key, ctx.Groups)
            .Where(x => !x.Item.Boots).ToArray();
        var why = withEnemies.ToDictionary(x => x.Item.Id, x => x.Why);
        string Reason(int id) => why.TryGetValue(id, out var w) && w.Select(t => TagNames.GetValueOrDefault(t)).OfType<string>().Take(2).ToArray() is { Length: > 0 } n
            ? "规则：" + string.Join("+", n) : "规则补位";
        var build = new List<int>(owned);
        var picks = new List<ItemPick>();
        foreach (var id in ctx.Building ?? [])
            if (ctx.Candidates.FirstOrDefault(c => c.Id == id) is { } b && Fits(id, build))
            {
                picks.Add(previous?.Picks.FirstOrDefault(p => p.Id == id) ?? new(id, b.Name, "已有小件，继续合成"));
                build.Add(id);
            }
        foreach (var p in previous?.Picks ?? [])
            if (picks.Any(k => k.Id == p.Id)) continue;
            else
            if (ctx.Candidates.Any(c => c.Id == p.Id) && Fits(p.Id, build)) { picks.Add(p); build.Add(p.Id); }
        var keptAll = previous is not null && picks.Count == previous.Picks.Length && previous.Picks.All(p => picks.Any(k => k.Id == p.Id));
        foreach (var c in ctx.Candidates)
        {
            if (picks.Count >= Picks) break;
            if (picks.Any(p => p.Id == c.Id) || !Fits(c.Id, build)) continue;
            picks.Add(new(c.Id, c.Name, Reason(c.Id)));
            build.Add(c.Id);
        }
        string? counterNote = null;
        if (ctx.Enemies.Length > 0 && picks.Count == Picks)
        {
            var without = Score(all, ctx.ChampionTags, [], ctx.Augments, prefersUlt, owned, ctx.Champion.Key, ctx.Groups)
                .Where(x => !x.Item.Boots).Take(6).Select(x => x.Item.Id).ToHashSet();
            var counter = withEnemies.Take(3).FirstOrDefault(x => x.Item.Tags.Any(CounterTags.Contains) && !without.Contains(x.Item.Id));
            if (counter.Item is { } ci && picks.All(p => p.Id != ci.Id) && ctx.Building?.Contains(picks[^1].Id) != true &&
                Fits(ci.Id, owned.Concat(picks.Take(Picks - 1).Select(p => p.Id))))
            {
                picks[^1] = new(ci.Id, ci.Name, "针对敌方：" + Reason(ci.Id)[3..]);
                counterNote = $"敌方出装变化，第三件换成 {ci.Name}";
                keptAll = false;
            }
        }
        ItemPick? boots = null;
        if (!ctx.OwnsBoots && ctx.BootOptions is { Length: > 0 } options)
            boots = previous?.Boots is { } pb && options.Any(o => o.Id == pb.Id) ? pb
                : new(options[0].Id, options[0].Name, BootsReason(options[0].Stats));
        var basis = keptAll ? previous!.Basis
            : counterNote ?? (previous is null ? "本地规则：按英雄定位、敌方伤害类型和已选海克斯打分" : "已购装备，按本地规则补位");
        return new([.. picks], basis, picks.Count < Picks, [], boots, ctx.OwnsBoots ? null : previous?.BootsNote, RuleTactics(ctx.Opponents ?? ctx.Enemies));
    }

    // Items being built: previous picks whose recipe contains a component the player owns (not yet completed).
    public static int[] Building(IEnumerable<int> previousPicks, IEnumerable<int> ownedIds, Func<int, ItemInfo?> completed)
    {
        var parts = ownedIds.Where(id => completed(id) is null).ToHashSet();
        return parts.Count == 0 ? [] : [.. previousPicks.Where(id => completed(id) is { } i && i.Parts.Any(parts.Contains))];
    }

    // An AI answer that drops an item being built gets it back first (bought components are not wasted).
    public static ItemAdvice KeepBuilding(ItemAdvice advice, ItemContext ctx)
    {
        var missing = (ctx.Building ?? []).Where(id => advice.Picks.All(p => p.Id != id))
            .Select(id => ctx.Candidates.FirstOrDefault(c => c.Id == id)).OfType<ItemInfo>().ToArray();
        if (missing.Length == 0) return advice;
        var augmentIds = ctx.Augments.Select(a => a.Id).ToArray();
        var build = ctx.Owned.Select(o => o.Id).ToList();
        var picks = new List<ItemPick>();
        foreach (var p in missing.Select(m => new ItemPick(m.Id, m.Name, "已有小件，继续合成")).Concat(advice.Picks))
        {
            if (picks.Count >= Picks || ctx.Groups?.Conflict(p.Id, build, augmentIds) is not null) continue;
            picks.Add(p);
            build.Add(p.Id);
        }
        return advice with { Picks = [.. picks] };
    }

    public static string BootsReason(string stats) => stats.Contains("物理防御") ? "对面物理伤害多" : stats.Contains("魔法防御") ? "对面魔法/控制多"
        : stats.Contains("攻击速度") ? "攻速收益高" : stats.Contains("魔法穿透") ? "法术穿透" : stats.Contains("技能") ? "技能急速" : "移动速度";

    // Attack priority: squishy carries first (marksman, mage, assassin), tanks last; more completed items first within a role.
    public static string? RuleTactics(TeamMember[] enemies)
    {
        if (enemies.Length == 0) return null;
        static int Squishy(string[] t) => t.FirstOrDefault() switch
            { "Marksman" => 4, "Mage" => 3, "Assassin" => 3, "Support" => 2, "Fighter" => 1, _ => 0 };
        return "集火 " + string.Join(" > ", enemies.OrderByDescending(e => Squishy(e.Tags)).ThenByDescending(e => e.ItemNames?.Length ?? 0).Select(e => e.Name ?? e.Key));
    }

    static double MagicShare(TeamMember e)
    {
        double share = e.Attack + e.Magic > 0 ? e.Magic / (double)(e.Attack + e.Magic)
            : e.Tags.FirstOrDefault() switch { "Mage" => 1, "Marksman" or "Assassin" or "Fighter" => 0, _ => 0.5 };
        if (e.ItemTags is { Length: > 0 } t)
        {
            int ap = t.Count(x => x == "SpellDamage"), ad = t.Count(x => x is "Damage" or "CriticalStrike");
            if (ap + ad > 0) share = (share + ap / (double)(ap + ad)) / 2;
        }
        return share;
    }

    public static ItemContext BuildContext(string patch, ChampionFact champion, string[] championTags, int? level, ChampionStats? stats,
        TeamMember[] allies, TeamMember[] enemies, ItemRef[] owned, AugmentFact[] augments, ChampionPreference? preference,
        IEnumerable<ItemInfo> completed, AugmentItems? augmentItems = null, ItemGroups? groups = null)
    {
        var prefersUlt = Preferences.UltimatePriority(preference);
        // Ultimate priority ignores the enemy team for items; the enemies still inform the tactics line.
        var opponents = prefersUlt ? enemies : null;
        if (prefersUlt) enemies = [];
        var all = completed as IReadOnlyCollection<ItemInfo> ?? [.. completed];
        var scored = Score(all, championTags, enemies, augments, prefersUlt, owned.Select(o => o.Id), champion.Key, groups);
        // Boots are decided separately (which pair, or none yet), not ranked against legendary items.
        var ownsBoots = owned.Any(o => all.Any(i => i.Boots && i.Id == o.Id));
        var bootOptions = ownsBoots ? [] : scored.Where(x => x.Item.Boots).Select(x => x.Item).ToArray();
        var candidates = scored.Where(x => !x.Item.Boots).Take(MaxCandidates).Select(x => x.Item).ToArray();
        // Items a confirmed augment requires (quest) or upgrades: always candidates, listed first.
        var links = augments.Select(a => augmentItems?.Get(a.Id)).OfType<AugmentItemLink>().ToArray();
        var byId = all.ToDictionary(i => i.Id);
        var linked = links.SelectMany(l => l.Items).Distinct().Where(id => owned.All(o => o.Id != id) && byId.ContainsKey(id) &&
            groups?.Conflict(id, owned.Select(o => o.Id), augments.Select(a => a.Id)) is null).Select(id => byId[id]).ToArray();
        var notes = links.Select(l => $"{augments.First(a => a.Id == l.Id).Name}（{(l.Kind == "quest" ? "任务" : "强化")}）：" +
            $"{string.Join("、", l.Items.Where(byId.ContainsKey).Select(id => byId[id].Name + (owned.Any(o => o.Id == id) ? "（已有）" : "")))}；{l.Note}").ToArray();
        if (linked.Length > 0) candidates = [.. linked.Concat(candidates).DistinctBy(c => c.Id).Take(MaxCandidates)];
        UltimatePlan[]? plans = null;
        if (prefersUlt)
        {
            plans = UltimatePlanner.Plan(all, championTags, owned.Select(o => o.Id), champion,
                augments.Sum(a => a.AbilityHaste), augments.Sum(a => a.UltimateHaste), [.. links.Where(l => l.Kind == "quest").SelectMany(l => l.Items)]);
            // Linked items, then plan items (best plan in order), then the rule-scored rest, within the candidate limit.
            var planned = plans.SelectMany(p => p.Items).Where(i => owned.All(o => o.Id != i.Id)).DistinctBy(i => i.Id).ToArray();
            var merged = linked.Concat(planned).Concat(candidates).DistinctBy(c => c.Id).ToArray();
            candidates = [.. merged.Where(c => !c.Boots).Take(MaxCandidates)];
            // The plans' haste boots come first among the boots options.
            var planBoots = plans.SelectMany(p => p.Items).Where(i => i.Boots).Select(i => i.Id).ToHashSet();
            bootOptions = [.. bootOptions.OrderByDescending(b => planBoots.Contains(b.Id))];
        }
        return new(patch, champion, championTags, level, stats, allies, enemies, owned, augments,
            preference is null ? null : $"{preference.Goal}；{Preferences.Guidance(preference)}", candidates, plans, notes,
            bootOptions, ownsBoots, opponents, groups);
    }

    public static JsonObject Schema()
    {
        static JsonObject Str() => new() { ["type"] = "string" };
        return new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["required"] = new JsonArray("items", "boots", "tactics", "basis", "insufficientData"),
            ["properties"] = new JsonObject
            {
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object", ["additionalProperties"] = false,
                        ["required"] = new JsonArray("id", "reason"),
                        ["properties"] = new JsonObject { ["id"] = Str(), ["reason"] = Str() }
                    }
                },
                ["boots"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false,
                    ["required"] = new JsonArray("id", "reason"),
                    ["properties"] = new JsonObject { ["id"] = Str(), ["reason"] = Str() }
                },
                ["tactics"] = Str(),
                ["basis"] = Str(),
                ["insufficientData"] = new JsonObject { ["type"] = "boolean" }
            }
        };
    }

    public async Task<ItemOutcome> RecommendAsync(ItemContext context, CancellationToken ct)
    {
        if (context.Candidates.Length == 0) return new(false, null, "没有可推荐的候选装备。", AiUsage.Zero, false);
        var hash = context.Hash(provider.Model);
        if (cache.TryGetValue(hash, out var hit)) return new(true, hit, "出装建议（缓存）", AiUsage.Zero, true);
        if (CallsThisSession >= maxCallsPerSession) return new(false, null, $"本局出装建议次数已达上限（{maxCallsPerSession}）。", AiUsage.Zero, false);
        CallsThisSession++;
        var input = context.ToPromptJson();
        AiResponse response;
        try { response = await provider.CompleteAsync(new(Instructions, input, "item_recommendation", Schema(), 700), ct); }
        catch (AiProviderException e)
        {
            SessionUsage = SessionUsage.Add(e.Usage ?? AiUsage.Zero);
            return new(false, null, e.Message, e.Usage ?? AiUsage.Zero, false);
        }
        SessionUsage = SessionUsage.Add(response.Usage);
        if (!TryValidate(response.Text, context, input, out var advice, out var error))
            return new(false, null, "出装结果无效：" + error, response.Usage, false);
        if (cache.Count > 32) cache.Clear();
        cache[hash] = advice!;
        return new(true, advice, "出装建议完成", response.Usage, false);
    }

    public static bool TryValidate(string text, ItemContext context, string input, out ItemAdvice? advice, out string error)
    {
        advice = null;
        error = "";
        string? bootsNote = null;
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { error = "不是有效 JSON。"; return false; }
        if (node is not JsonObject root || root["items"] is not JsonArray list ||
            root["insufficientData"] is not JsonValue iv || !iv.TryGetValue<bool>(out var insufficient))
        { error = "缺少必需字段。"; return false; }
        var byId = context.Candidates.ToDictionary(c => c.Id);
        var bootsById = (context.BootOptions ?? []).ToDictionary(c => c.Id);
        var picks = new List<ItemPick>();
        ItemPick? bootsPick = null;
        foreach (var entry in list)
        {
            var idText = entry?["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var reason = entry?["reason"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs.Trim() : null;
            if (int.TryParse(idText, out var bootId) && bootsById.TryGetValue(bootId, out var boot))
            {
                bootsPick ??= new(bootId, boot.Name, reason ?? "");   // boots listed as an item: taken as the boots choice
                continue;
            }
            if (!int.TryParse(idText, out var id) || !byId.TryGetValue(id, out var item)) { error = $"非候选装备 ID：{idText}"; return false; }
            if (picks.Any(p => p.Id == id)) { error = $"重复装备：{id}"; return false; }
            if (reason is null || reason.Length > 120) { error = "理由缺失或过长。"; return false; }
            picks.Add(new(id, item.Name, reason));
        }
        if (!insufficient && picks.Count + (bootsPick is null ? 0 : 1) != Picks) { error = $"应推荐 {Picks} 件装备。"; return false; }
        // One-of-a-kind groups: drop a pick that overfills a group (with owned items or an earlier pick), refill in rule order.
        var groupWarnings = new List<string>();
        if (context.Groups is { } groups)
        {
            var augmentIds = context.Augments.Select(a => a.Id).ToArray();
            var build = context.Owned.Select(o => o.Id).ToList();
            var kept = new List<ItemPick>();
            foreach (var p in picks)
            {
                if (groups.Conflict(p.Id, build, augmentIds) is { } g) { groupWarnings.Add($"{p.Name} 与同为「{g.Name}」的装备互斥，已替换"); continue; }
                kept.Add(p);
                build.Add(p.Id);
            }
            var target = insufficient ? picks.Count : Picks;   // boots given as an item are replaced by a legendary item too
            foreach (var c in context.Candidates)
            {
                if (kept.Count >= target) break;
                if (kept.Any(k => k.Id == c.Id) || groups.Conflict(c.Id, build, augmentIds) is not null) continue;
                kept.Add(new(c.Id, c.Name, "规则补位（互斥替换）"));
                build.Add(c.Id);
            }
            picks = kept;
        }
        if (root["boots"] is JsonObject bootsNode && !context.OwnsBoots)
        {
            var bid = bootsNode["id"] is JsonValue bv && bv.TryGetValue<string>(out var bs0) ? bs0.Trim() : "";
            var breason = bootsNode["reason"] is JsonValue br && br.TryGetValue<string>(out var brs) ? brs.Trim() : "";
            if (breason.Length > 40) breason = breason[..40];
            if (int.TryParse(bid, out var bootChoice) && bootsById.TryGetValue(bootChoice, out var bi)) bootsPick = new(bootChoice, bi.Name, breason);
            else if (bid.Length == 0 && bootsPick is null && breason.Length > 0) bootsNote = breason;
        }
        if (context.OwnsBoots) bootsPick = null;
        var tactics = root["tactics"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts.Trim() : null;
        if (tactics is { Length: > 40 }) tactics = tactics[..40];
        var basis = root["basis"] is JsonValue b && b.TryGetValue<string>(out var bs) ? bs.Trim() : "";
        var known = System.Text.RegularExpressions.Regex.Matches(input, @"\d+(\.\d+)?").Select(m => m.Value).ToHashSet();
        var warnings = picks.SelectMany(p => System.Text.RegularExpressions.Regex.Matches(p.Reason, @"\d+(\.\d+)?")
            .Select(m => m.Value).Where(n => !known.Contains(n)).Select(n => $"{p.Name}：数值 {n} 不在已验证输入中")).Distinct().ToArray();
        advice = new([.. picks], basis.Length > 200 ? basis[..200] : basis, insufficient, [.. groupWarnings, .. warnings],
            bootsPick, bootsNote, string.IsNullOrEmpty(tactics) ? null : tactics);
        return true;
    }
}

// A full-build route for ultimate-priority champions: owned completed items plus additions, with the
// verified haste totals from Data Dragon text and a projected rank-3 ultimate cooldown.
public sealed record UltimatePlan(string Route, ItemInfo[] Items, int AbilityHaste, int UltimateHaste, string[] Passives, string? Projection);

public static partial class UltimatePlanner
{
    public const int Slots = 6, MaxPlans = 3;

    [System.Text.RegularExpressions.GeneratedRegex(@"(\d+)\s*技能[疾急]速")]
    private static partial System.Text.RegularExpressions.Regex AbilityHasteText();
    [System.Text.RegularExpressions.GeneratedRegex(@"(\d+)\s*终极技能[加急疾]速")]
    private static partial System.Text.RegularExpressions.Regex UltimateHasteText();

    public static int AbilityHaste(ItemInfo i) =>
        AbilityHasteText().Matches(i.Stats).Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    public static int UltimateHaste(ItemInfo i) => i.Ultimate is { } u && UltimateHasteText().Match(u) is { Success: true } m
        ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    // Routes are built from the role-fitting "ultimate core" (ultimate haste, refunds, cast triggers): every
    // subset of the core, filled with the highest-haste role-fitting items and one pair of haste boots, ranked by
    // total haste toward the ultimate. Items are never combined across roles (no AD core for a mage).
    // augmentAbilityHaste / augmentUltimateHaste: verified flat haste from confirmed augments (config/augment-ultimate.json).
    // required: items a confirmed quest augment needs; every route includes them (counted like owned items).
    public static UltimatePlan[] Plan(IReadOnlyCollection<ItemInfo> items, string[] championTags, IEnumerable<int> owned, ChampionFact champion,
        int augmentAbilityHaste = 0, int augmentUltimateHaste = 0, int[]? required = null)
    {
        var have = owned.ToHashSet();
        var ownedItems = items.Where(i => have.Contains(i.Id)).ToArray();
        var forced = items.Where(i => required?.Contains(i.Id) == true && !have.Contains(i.Id)).ToArray();
        have.UnionWith(forced.Select(i => i.Id));
        var scored = ItemAdvisor.Score(items, championTags, [], [], true, have, champion.Key);
        bool RoleFit(string[] why) => why.Any(t => t is not ("AbilityHaste" or "CooldownReduction" or "UltimateHaste" or "Ultimate"));
        var boots = ownedItems.Any(i => i.Boots) ? null
            : items.Where(i => i.Boots && AbilityHaste(i) > 0).OrderByDescending(AbilityHaste).ThenBy(i => i.Id).FirstOrDefault();
        var free = Slots - ownedItems.Length - forced.Length - (boots is null ? 0 : 1);
        if (free < 0) return [];

        var routes = new List<UltimatePlan[]>();
        foreach (var (route, accepts) in Routes(championTags))
        {
            var fit = scored.Where(x => !x.Item.Boots && RoleFit(x.Why) && accepts(x.Item)).ToArray();
            var core = fit.Where(x => x.Item.Ultimate is not null).Take(5).Select(x => x.Item).ToArray();
            var filler = fit.Where(x => x.Item.Ultimate is null && AbilityHaste(x.Item) > 0)
                .OrderByDescending(x => AbilityHaste(x.Item)).ThenByDescending(x => x.Score).Select(x => x.Item).ToArray();
            routes.Add(Combine(route, core, filler, boots, ownedItems, forced, free, champion.Ultimate, augmentAbilityHaste, augmentUltimateHaste));
        }
        // The best plan of each route first (so an AP and an AD route both show for mixed champions), then the rest.
        return [.. routes.Where(r => r.Length > 0).Select(r => r[0]).OrderByDescending(Total)
            .Concat(routes.SelectMany(r => r.Skip(1)).OrderByDescending(Total))
            .DistinctBy(p => string.Join(",", p.Items.Select(i => i.Id).Order()))
            .Take(MaxPlans)];
    }

    static int Total(UltimatePlan p) => p.AbilityHaste + p.UltimateHaste;

    // Build routes from Data Dragon role tags (primary, then secondary). A route never mixes damage types.
    // A secondary Support tag adds no route (Ashe and Blitzcrank are not AP builds).
    static IEnumerable<(string Route, Func<ItemInfo, bool> Accepts)> Routes(string[] tags)
    {
        static bool Has(ItemInfo i, params string[] t) => i.Tags.Any(t.Contains);
        var seen = new HashSet<string>();
        for (var n = 0; n < tags.Length; n++)
        {
            (string, Func<ItemInfo, bool>)? r = tags[n] switch
            {
                "Marksman" or "Assassin" or "Fighter" => ("AD", i => Has(i, "Damage", "CriticalStrike", "AttackSpeed", "ArmorPenetration", "OnHit") && !Has(i, "SpellDamage")),
                "Mage" => ("AP", i => Has(i, "SpellDamage") && !Has(i, "Damage", "CriticalStrike")),
                "Tank" => ("坦克", i => Has(i, "Health", "Armor", "SpellBlock") && !Has(i, "CriticalStrike", "SpellDamage")),
                "Support" when n == 0 => ("辅助", i => !Has(i, "Damage", "CriticalStrike")),
                _ => null
            };
            if (r is { } route && seen.Add(route.Item1)) yield return route;
        }
    }

    static UltimatePlan[] Combine(string route, ItemInfo[] core, ItemInfo[] filler, ItemInfo? boots, ItemInfo[] ownedItems, ItemInfo[] forced, int free, UltimateInfo? ult,
        int augmentAbilityHaste, int augmentUltimateHaste)
    {
        var plans = new List<UltimatePlan>();
        for (var mask = 0; mask < 1 << core.Length; mask++)
        {
            var picked = core.Where((_, n) => (mask & (1 << n)) != 0).ToArray();
            if (picked.Length > free) continue;
            var build = forced.Concat(picked).Concat(filler.Take(free - picked.Length)).ToList();
            if (boots is not null) build.Add(boots);
            var all = ownedItems.Concat(build).ToArray();
            int ah = all.Sum(AbilityHaste), uh = all.Sum(UltimateHaste);
            plans.Add(new(route, build.ToArray(), ah, uh,
                [.. all.Where(i => i.Ultimate is not null && UltimateHaste(i) == 0).Select(i => $"{i.Name}：{i.Ultimate}")],
                Project(ult, ah, uh, augmentAbilityHaste + augmentUltimateHaste)));
        }
        return [.. plans.OrderByDescending(Total).ThenByDescending(p => p.Passives.Length)
            .DistinctBy(p => string.Join(",", p.Items.Select(i => i.Id).Order()))];
    }

    // Rank-3 ultimate cooldown: base × 100 / (100 + ability haste + ultimate haste). Items only: excludes
    // augments, runes, refunds and resets. Charge ultimates report per-charge recovery, not the cast lockout.
    public static string? Project(UltimateInfo? ult, int abilityHaste, int ultimateHaste, int augmentHaste = 0)
    {
        if (ult is null) return null;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var haste = abilityHaste + ultimateHaste + augmentHaste;
        string F(double v) => v.ToString("0.#", inv);
        var scope = augmentHaste > 0 ? $"急速合计{haste}，其中已选海克斯{augmentHaste}；不含返还与符文" : $"急速合计{haste}；仅装备，不含海克斯与返还";
        if (ult.MaxCharges is not null)
            return ult.RechargeByRank is { Length: > 0 } rr
                ? $"3级大招每层充能约{F(rr[^1] * 100.0 / (100 + haste))}秒（基础{F(rr[^1])}秒，{scope}）" : null;
        var parts = ult.Cooldown.Split('/');
        if (!double.TryParse(parts[^1], System.Globalization.NumberStyles.Float, inv, out var cd) || cd <= 0) return null;
        return $"3级大招冷却约{F(cd * 100 / (100 + haste))}秒（基础{F(cd)}秒，{scope}）";
    }
}
