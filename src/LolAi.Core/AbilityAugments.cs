namespace LolAi.Core;

// Slot: P (passive), Q, W, E or R. Description: plain Data Dragon text (client locale).
public sealed record ChampionAbility(string Slot, string Name, string Description = "");

// "Ability augments" (IsAbilityAugment in kiwi.bin.json) act on one champion ability that the game picks
// at runtime: the text template is {{SpellName}}, which the catalog renders as "某技能". There is no
// champion→slot table in the game data, but the card on screen names the ability, so the slot is
// resolved from the card's OCR'd description against the champion's Q/W/E/R names. Unresolved stays unknown.
public static class AbilityAugments
{
    public const string Placeholder = "某技能";

    // Verified in kiwi.bin.json 16.24: their only data values are QAbilityHaste / EAbilityHaste / WAbilityHaste.
    static readonly Dictionary<string, string> Fixed = new(StringComparer.Ordinal)
    {
        ["ARAM_BreadAndButter"] = "Q", ["ARAM_BreadAndCheese"] = "E", ["ARAM_BreadAndJam"] = "W"
    };

    public static bool NeedsSlot(AugmentEntry a) => a.Description.Contains(Placeholder, StringComparison.Ordinal);
    public static string? FixedSlot(string id) => Fixed.GetValueOrDefault(id);
    public static int FixedSlotCount => Fixed.Count;

    // The ability whose name occurs in the card text, allowing small OCR errors (e.g. 法 read as 氵去): edit
    // distance up to 1 for 3–4 character names and 2 for longer ones; 1–2 character names must match exactly.
    // The single closest ability wins; a tie or no match returns null (unknown).
    public static ChampionAbility? FromCardText(string? cardText, IReadOnlyList<ChampionAbility> abilities)
    {
        var text = TextNormalizer.Title(cardText);
        if (text.Length == 0) return null;
        var scored = abilities.Select(a => (Ability: a, Name: TextNormalizer.Title(a.Name)))
            .Where(x => x.Name.Length > 0)
            .Select(x => (x.Ability, x.Name, Distance: SubstringDistance(x.Name, text)))
            .Where(x => x.Distance <= (x.Name.Length >= 5 ? 2 : x.Name.Length >= 3 ? 1 : 0)).ToArray();
        if (scored.Length == 0) return null;
        // One name inside another (e.g. "冰川" in "冰川裂隙"), both exact: the longer, more specific one wins.
        scored = [.. scored.Where(h => !scored.Any(o => o.Distance == 0 && h.Distance == 0 && o.Name.Length > h.Name.Length && o.Name.Contains(h.Name, StringComparison.Ordinal)))];
        var best = scored.Min(x => x.Distance);
        var top = scored.Where(x => x.Distance == best).ToArray();
        return top.Length == 1 ? top[0].Ability : null;
    }

    // Minimum edit distance between the pattern and any substring of the text (Sellers' algorithm).
    public static int SubstringDistance(string pattern, string text)
    {
        var prev = new int[pattern.Length + 1];
        var cur = new int[pattern.Length + 1];
        for (var i = 0; i <= pattern.Length; i++) prev[i] = i;
        var best = prev[pattern.Length];
        foreach (var ch in text)
        {
            cur[0] = 0;
            for (var i = 1; i <= pattern.Length; i++)
                cur[i] = Math.Min(Math.Min(cur[i - 1] + 1, prev[i] + 1), prev[i - 1] + (pattern[i - 1] == ch ? 0 : 1));
            best = Math.Min(best, cur[pattern.Length]);
            (prev, cur) = (cur, prev);
        }
        return best;
    }

    public static ChampionAbility? Resolve(AugmentEntry a, string? cardText, IReadOnlyList<ChampionAbility> abilities)
    {
        var spells = abilities.Where(x => x.Slot != "P").ToArray();   // ability augments target Q/W/E/R
        if (!NeedsSlot(a) || spells.Length == 0) return null;
        if (FixedSlot(a.Id) is { } slot) return spells.FirstOrDefault(x => x.Slot == slot);
        return FromCardText(cardText, spells);
    }

    public static string Describe(ChampionAbility a) => a.Slot == "R" ? $"终极技能（R「{a.Name}」）" : $"{a.Slot}技能「{a.Name}」";

    // The fact sent to the analyzer: "某技能" replaced by the resolved ability when known.
    public static AugmentFact Fact(AugmentCatalog catalog, string id, IReadOnlyDictionary<string, ChampionAbility>? slots, int? round = null)
    {
        var a = catalog.Get(id) ?? throw new InvalidOperationException($"Unknown augment ID: {id}");
        var effect = a.EffectKnown ? a.Description : "效果未知";
        var ability = slots?.GetValueOrDefault(id);
        if (a.EffectKnown && ability is not null)
            effect = effect.Replace(Placeholder, Describe(ability), StringComparison.Ordinal);
        var tag = catalog.UltimateTags.Evaluate(a, ability);
        return new(a.Id, a.Name(catalog.Data.PrimaryLocale), a.Rarity.ToString(), effect,
            a.EffectKnown && a.UnresolvedValues.Length == 0, round, tag?.Label, tag?.UltimateHaste ?? 0, tag?.AbilityHaste ?? 0);
    }
}
