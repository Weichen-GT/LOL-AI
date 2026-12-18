using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolAi.Core;

public sealed record ChampionPreference(int ChampionId, string ChampionKey, string DisplayName, string PreferredPlaystyle, string Goal);

public static class Preferences
{
    public static ChampionPreference[] Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("Unsupported preferences schema.");
        return doc.RootElement.GetProperty("preferences").Deserialize<ChampionPreference[]>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }

    // Guidance the analyzer must respect. Preferences are soft; mechanics distinctions are hard.
    // Owner decision (2026-12-17): ultimate playstyles are a priority, not a soft hint, and ignore the enemy team.
    public static bool UltimatePriority(ChampionPreference? p) => p?.PreferredPlaystyle.StartsWith("ultimate") == true;

    public static string Guidance(ChampionPreference p) => p.PreferredPlaystyle switch
    {
        "ultimate_charge_frequency" => "玩家决定：大招充能优先。能增加大招充能层数或加快充能恢复的选项排在前面（按提升幅度比较），其次是提升大招效果的选项，无关选项在后，阻止或削弱大招的排最后；不考虑敌方阵容。区分充能恢复与冷却、普通技能急速与终极技能急速；不承诺零冷却。",
        "ultimate_frequency" => "玩家决定：大招频率优先。能提高大招频率的选项（终极技能急速、冷却返还/重置、技能急速）排在前面（按提升幅度比较），其次是提升大招效果的选项，无关选项在后，阻止或削弱大招的排最后；不考虑敌方阵容。区分终极技能急速与普通技能急速、重置与冷却缩减；不承诺零冷却。",
        _ => "偏好仅作参考（非硬性）。"
    };
}

// Ultimate: relation to the ultimate (config/augment-ultimate.json), with verified flat haste for projections.
public sealed record AugmentFact(string Id, string Name, string Rarity, string Effect, bool EffectComplete, int? Round = null,
    string? Ultimate = null, int UltimateHaste = 0, int AbilityHaste = 0, string? UltimateProjection = null, string? Fit = null);
// Kit: passive and Q/W/E/R with short descriptions, so champion-specific augment synergies can be judged.
// Spells: per-rank cooldown data for the ultimate simulator (not sent to the model); ItemUltimateHaste: from owned items.
public sealed record ChampionFact(string Key, string? Name, UltimateInfo? Ultimate, ChampionAbility[]? Kit = null,
    SpellTiming[]? Spells = null, double ItemUltimateHaste = 0, ChampionProfile? Profile = null)
{
    public const int KitDescriptionLength = 70;
    public string[]? KitLines() => Kit is { Length: > 0 } k
        ? [.. k.Select(a => $"{(a.Slot == "P" ? "被动" : a.Slot)}「{a.Name}」：{(a.Description.Length > KitDescriptionLength ? a.Description[..KitDescriptionLength] + "…" : a.Description)}")]
        : null;
}

// Immutable, de-identified offline analysis input. Contains no player names, Riot IDs or images.
public sealed record AnalysisContext(
    string CatalogVersion, string Mode, int Round, int Revision,
    ChampionFact Champion, int? Level, string[] Allies, string[] Enemies, ItemRef[] Items,
    AugmentFact[] Confirmed, bool HistoryComplete, AugmentFact[] Options,
    string? PreferenceGuidance, string? Notes, ChampionStats? Stats = null, int? UltimateRank = null, string[]? Combos = null, string? Strategy = null)
{
    public const int MaxNotesLength = 200;
    static readonly JsonSerializerOptions Canonical = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string[] OptionIds => [.. Options.Select(o => o.Id)];

    // Revision is excluded: an identical reroll back to the same options reuses the cached result.
    public string Hash(string model, string promptVersion)
    {
        var canonical = JsonSerializer.Serialize(this with
        {
            Revision = 0,
            Allies = [.. Allies.Order(StringComparer.Ordinal)],
            Enemies = [.. Enemies.Order(StringComparer.Ordinal)],
            Items = [.. Items.OrderBy(i => i.Id)],
            Confirmed = [.. Confirmed.OrderBy(c => c.Round)],
            Champion = Champion with { Spells = null }
        }, Canonical);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{model}\n{promptVersion}\n{canonical}"));
        return Convert.ToHexString(bytes);
    }

    // Compact model input: only facts needed for this decision review.
    public string ToPromptJson() => JsonSerializer.Serialize(new
    {
        catalog = CatalogVersion,
        mode = Mode,
        round = Round,
        champion = new { key = Champion.Key, name = Champion.Name, profile = Champion.Profile?.Summary, kit = Champion.KitLines(),
            ultimate = Champion.Ultimate is { } u ? new
            {
                name = u.Name, cooldown = u.MaxCharges is null ? u.Cooldown : null, maxCharges = u.MaxCharges,
                chargesByRank = u.ChargesByRank is { } cr ? string.Join("/", cr) : null,
                rechargeSecondsByRank = u.RechargeByRank is { } rr ? string.Join("/", rr) : null
            } : null },
        level = Level,
        stats = Stats is { } st ? new
        {
            abilityHaste = R(st.AbilityHaste), abilityPower = R(st.AbilityPower), attackDamage = R(st.AttackDamage),
            attackSpeed = R(st.AttackSpeed, 2), critChance = R(st.CritChance, 2), maxHealth = R(st.MaxHealth),
            armor = R(st.Armor), magicResist = R(st.MagicResist), moveSpeed = R(st.MoveSpeed)
        } : null,
        ultimateRank = UltimateRank,
        ultimateCooldownEstimate = UltimateCooldownEstimate(),
        allies = Allies.Length == 0 ? null : Allies,
        enemies = Enemies.Length == 0 ? null : Enemies,
        items = Items.Length == 0 ? null : Items.Select(i => i.Verified ? $"{i.Id}:{i.Name}" : $"{i.Id}:未验证").ToArray(),
        history = new
        {
            complete = HistoryComplete,
            confirmed = Confirmed.Select(c => new { round = c.Round, id = c.Id, name = c.Name, effect = c.Effect, effectComplete = c.EffectComplete, ultimate = c.Ultimate })
        },
        options = Options.Select(o => new { id = o.Id, name = o.Name, rarity = o.Rarity, effect = o.Effect, effectComplete = o.EffectComplete, ultimate = o.Ultimate, ultimateProjection = o.UltimateProjection, fit = o.Fit }),
        strategy = Strategy,
        preference = PreferenceGuidance,
        combos = Combos is { Length: > 0 } ? Combos : null,
        notes = Notes
    }, Canonical);

    static double? R(double? v, int digits = 0) => v is { } x ? Math.Round(x, digits) : null;

    // Base ultimate cooldown at the current rank reduced by general ability haste only:
    // cd × 100 / (100 + haste). Excludes ultimate-specific haste, resets and charge mechanics.
    public string? UltimateCooldownEstimate()
    {
        if (Champion.Ultimate is { MaxCharges: not null } charged)
        {
            // Charge-based (e.g. Teemo): estimate per-charge recovery, not the cast lockout.
            if (charged.RechargeByRank is not { } recharge || UltimateRank is not int r || r < 1 || r > recharge.Length ||
                Stats?.AbilityHaste is not double h || h < 0 || recharge[r - 1] <= 0) return null;
            var per = recharge[r - 1] * 100 / (100 + h);
            var count = charged.ChargesByRank is { } cr && r <= cr.Length ? cr[r - 1] : charged.MaxCharges;
            return $"每层充能约{per.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}秒，最多{count}层（{r}级基础{recharge[r - 1]}秒，按通用技能急速{h:0}估算；充能恢复≠冷却）";
        }
        if (Champion.Ultimate?.Cooldown is not { } burn || UltimateRank is not int rank || rank < 1 ||
            Stats?.AbilityHaste is not double haste || haste < 0) return null;
        var parts = burn.Split('/');
        if (rank > parts.Length || !double.TryParse(parts[rank - 1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var cd)) return null;
        var estimate = cd * 100 / (100 + haste);
        return $"{estimate.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}秒（{rank}级基础{parts[rank - 1]}秒，按通用技能急速{haste:0}估算；不含终极技能急速、重置与充能）";
    }

    public static AnalysisContext Build(AugmentCatalog catalog, AugmentSnapshot snapshot, ChampionFact champion,
        int? level, IEnumerable<string> allies, IEnumerable<string> enemies, IEnumerable<ItemRef> items,
        ChampionPreference? preference, string? notes, ChampionStats? stats = null, int? ultimateRank = null,
        IReadOnlyDictionary<string, ChampionAbility>? abilitySlots = null)
    {
        if (ultimateRank is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(ultimateRank));
        if (snapshot.CatalogVersion != catalog.Version) throw new InvalidOperationException("Session and catalog versions differ.");
        if (snapshot.OpenRound is not int round || snapshot.Options.Length == 0)
            throw new InvalidOperationException("No confirmed options to analyze for the current round.");
        if (level is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(level));
        notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (notes?.Length > MaxNotesLength) notes = notes[..MaxNotesLength];
        AugmentFact Fact(string id, int? r = null) => AbilityAugments.Fact(catalog, id, abilitySlots, r);
        if (Preferences.UltimatePriority(preference)) enemies = [];   // owner decision: ignore the enemy team
        var confirmedIds = snapshot.Confirmed.Select(c => c.Id).ToArray();
        AugmentFact Option(string id)
        {
            var fact = Fact(id);
            if (champion.Profile is { } profile && catalog.Axes.Get(id) is { } axes) fact = fact with { Fit = AugmentAxes.Fit(axes, profile).Label };
            if (champion.Spells is not { Length: > 0 } spells || stats?.AbilityHaste is not double ah) return fact;
            var overloadedOnR = abilitySlots?.GetValueOrDefault("Overloaded")?.Slot == "R";
            return fact with { UltimateProjection = UltimateStrategy.Projection(spells, champion.Key, ah, champion.ItemUltimateHaste,
                stats.AbilityPower ?? 0, stats.AttackSpeed ?? 0, confirmedIds, id, overloadedOnR) };
        }
        var strategy = Preferences.UltimatePriority(preference) ? UltimateStrategy.Direction(catalog, champion.Key, snapshot.Confirmed, abilitySlots) : null;
        return new(catalog.Version, catalog.Data.Mode, round, snapshot.Revision, champion, level,
            [.. allies.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct()],
            [.. enemies.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct()],
            [.. items.DistinctBy(i => i.Id)],
            [.. snapshot.Confirmed.Select(c => Fact(c.Id, c.Round))], snapshot.HistoryComplete,
            [.. snapshot.Options.Select(Option)],
            preference is null ? null : $"{preference.Goal}；{Preferences.Guidance(preference)}", notes, stats, ultimateRank,
            [.. catalog.Combos.Match(champion.Key, snapshot.Options.Concat(snapshot.Confirmed.Select(c => c.Id))).Select(c => ChampionCombos.Describe(c, catalog))],
            strategy);
    }
}
