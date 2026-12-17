using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LolAi.Core;

public sealed record TeamMember(string Key, string[] Tags);

// De-identified input for an item recommendation. Candidates are pre-filtered completed items
// with their Data Dragon stats (verified numbers); the model must choose among them.
public sealed record ItemContext(
    string Patch, ChampionFact Champion, string[] ChampionTags, int? Level, ChampionStats? Stats,
    TeamMember[] Allies, TeamMember[] Enemies, ItemRef[] Owned, AugmentFact[] Augments,
    string? PreferenceGuidance, ItemInfo[] Candidates)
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
        enemies = Enemies.Select(e => $"{e.Key}({string.Join("/", e.Tags)})"),
        owned = Owned.Select(i => i.Verified ? $"{i.Id}:{i.Name}" : $"{i.Id}:未验证"),
        augments = Augments.Select(a => new { name = a.Name, effect = a.Effect }),
        preference = PreferenceGuidance,
        candidates = Candidates.Select(c => new { id = c.Id.ToString(), name = c.Name, gold = c.Gold, stats = c.Stats,
            ultimate = c.Ultimate, note = c.PlainText.Length > 0 ? c.PlainText : null })
    }, Canonical);

    public string Hash(string model) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{model}\n{ItemAdvisor.PromptVersion}\n" + JsonSerializer.Serialize(this with
        {
            Allies = [.. Allies.OrderBy(a => a.Key, StringComparer.Ordinal)],
            Enemies = [.. Enemies.OrderBy(a => a.Key, StringComparer.Ordinal)],
            Owned = [.. Owned.OrderBy(o => o.Id)],
            Stats = null, Level = null   // small stat drift should not trigger a new paid request
        }, Canonical))));
}

public sealed record ItemPick(int Id, string Name, string Reason);
public sealed record ItemAdvice(ItemPick[] Picks, string Basis, bool InsufficientData, string[] Warnings);
public sealed record ItemOutcome(bool Ok, ItemAdvice? Advice, string Message, AiUsage Usage, bool Cached);

// Next-item recommendations. Deterministic candidate filtering (role, enemy damage profile,
// augments, preference) keeps the prompt small; the provider ranks and explains 3 picks.
public sealed class ItemAdvisor(IAiProvider provider, int maxCallsPerSession = 8)
{
    public const string PromptVersion = "items-v2";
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
        "只使用输入中的装备属性，不编造数值或胜率；reason 用简体中文不超过 40 字，说明与阵容/海克斯/偏好的关系。" +
        "basis 一句话总结思路。信息严重不足时 insufficientData=true。";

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
        TeamMember[] enemies, AugmentFact[] augments, bool prefersUltimate, IEnumerable<int> owned, string? championKey = null)
    {
        items = items.Where(i => i.RequiredChampion is null ||
            string.Equals(i.RequiredChampion, championKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        var have = owned.ToHashSet();
        var ownsBoots = items.Any(i => i.Boots && have.Contains(i.Id));
        var weights = new Dictionary<string, double>();
        for (var r = 0; r < championTags.Length; r++)
            if (RoleWeights.TryGetValue(championTags[r], out var w))
                foreach (var (tag, value) in w) weights[tag] = weights.GetValueOrDefault(tag) + value * (r == 0 ? 1 : 0.5);
        var enemyMagic = enemies.Count(e => e.Tags.FirstOrDefault() == "Mage");
        var enemyPhysical = enemies.Count(e => e.Tags.FirstOrDefault() is "Marksman" or "Assassin" or "Fighter");
        var enemyTanks = enemies.Count(e => e.Tags.Contains("Tank"));
        var defensive = championTags.FirstOrDefault() is "Tank" or "Fighter" or "Support" ? 1.5 : 0.75;
        if (enemyMagic >= 2) weights["SpellBlock"] = weights.GetValueOrDefault("SpellBlock") + defensive * (enemyMagic - 1);
        if (enemyPhysical >= 3) weights["Armor"] = weights.GetValueOrDefault("Armor") + defensive * (enemyPhysical - 2);
        if (enemyTanks >= 2)
        {
            if (weights.ContainsKey("ArmorPenetration")) weights["ArmorPenetration"] += 1;
            if (weights.ContainsKey("MagicPenetration")) weights["MagicPenetration"] += 1;
        }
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

    public static ItemContext BuildContext(string patch, ChampionFact champion, string[] championTags, int? level, ChampionStats? stats,
        TeamMember[] allies, TeamMember[] enemies, ItemRef[] owned, AugmentFact[] augments, ChampionPreference? preference,
        IEnumerable<ItemInfo> completed)
    {
        var prefersUlt = preference?.PreferredPlaystyle.StartsWith("ultimate") == true;
        var scored = Score(completed, championTags, enemies, augments, prefersUlt, owned.Select(o => o.Id), champion.Key);
        var candidates = scored.Where(x => !x.Item.Boots).Take(MaxCandidates - 1).Select(x => x.Item)
            .Concat(scored.Where(x => x.Item.Boots).Take(1).Select(x => x.Item)).ToArray();
        return new(patch, champion, championTags, level, stats, allies, enemies, owned, augments,
            preference is null ? null : $"{preference.Goal}；{Preferences.Guidance(preference)}", candidates);
    }

    public static JsonObject Schema()
    {
        static JsonObject Str() => new() { ["type"] = "string" };
        return new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["required"] = new JsonArray("items", "basis", "insufficientData"),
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
        try { response = await provider.CompleteAsync(new(Instructions, input, "item_recommendation", Schema(), 600), ct); }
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
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { error = "不是有效 JSON。"; return false; }
        if (node is not JsonObject root || root["items"] is not JsonArray list ||
            root["insufficientData"] is not JsonValue iv || !iv.TryGetValue<bool>(out var insufficient))
        { error = "缺少必需字段。"; return false; }
        var byId = context.Candidates.ToDictionary(c => c.Id);
        var picks = new List<ItemPick>();
        foreach (var entry in list)
        {
            var idText = entry?["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var reason = entry?["reason"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs.Trim() : null;
            if (!int.TryParse(idText, out var id) || !byId.TryGetValue(id, out var item)) { error = $"非候选装备 ID：{idText}"; return false; }
            if (picks.Any(p => p.Id == id)) { error = $"重复装备：{id}"; return false; }
            if (reason is null || reason.Length > 120) { error = "理由缺失或过长。"; return false; }
            picks.Add(new(id, item.Name, reason));
        }
        if (!insufficient && picks.Count != Picks) { error = $"应推荐 {Picks} 件装备。"; return false; }
        var basis = root["basis"] is JsonValue b && b.TryGetValue<string>(out var bs) ? bs.Trim() : "";
        var known = System.Text.RegularExpressions.Regex.Matches(input, @"\d+(\.\d+)?").Select(m => m.Value).ToHashSet();
        var warnings = picks.SelectMany(p => System.Text.RegularExpressions.Regex.Matches(p.Reason, @"\d+(\.\d+)?")
            .Select(m => m.Value).Where(n => !known.Contains(n)).Select(n => $"{p.Name}：数值 {n} 不在已验证输入中")).Distinct().ToArray();
        advice = new([.. picks], basis.Length > 200 ? basis[..200] : basis, insufficient, warnings);
        return true;
    }
}
