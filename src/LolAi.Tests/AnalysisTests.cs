using System.IO;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LolAi.Core;

namespace LolAi.Tests;

internal static class AnalysisTests
{
    static readonly ChampionPreference[] Prefs = Preferences.Load("config/champion-preferences.json");

    public static AnalysisContext Context(AugmentCatalog c, string champion = "Ashe", string[]? options = null,
        string[]? prior = null, bool fromStart = true, string? notes = null)
    {
        var s = new AugmentSession(c.Version, champion, fromStart);
        var round = 1;
        foreach (var id in prior ?? [])
        {
            var rev = s.ObserveOptions(round, [id]);
            T.Check(s.TryConfirm(round, rev, id), "prior confirm");
            round++;
        }
        s.ObserveOptions(round, options ?? ["ARAM_UltimateRevolution", "ARAM_StuckInHereWithMe", "ARAM_CelestialBody"]);
        var ult = champion == "Teemo" ? new UltimateInfo("毒性陷阱", "0.25", 3, "synthetic test description") : new UltimateInfo("R", "100/80/60", null, "synthetic");
        return AnalysisContext.Build(c, s.Snapshot(), new(champion, champion, ult), 9, ["Sivir"], ["Brand", "Jax"],
            [new(3071, "黑色切割者", true), new(220013, null, false)], Prefs.FirstOrDefault(p => p.ChampionKey == champion), notes);
    }

    public static async Task Run()
    {
        var c = CatalogTests.Excerpt();

        await T.Case("session: manual prior choices, correction and completeness", () =>
        {
            var s = new AugmentSession(c.Version, "Sivir", false);
            var rev = s.ObserveOptions(3, ["ARAM_ItsCritical", "ARAM_WithHaste"]);
            T.Check(!s.Snapshot().HistoryComplete, "late start incomplete");
            T.Check(s.ConfirmManual(1, "ARAM_escAPADe") && !s.Snapshot().HistoryComplete, "one of two prior rounds");
            T.Check(!s.ConfirmManual(3, "ARAM_CelestialBody"), "open round cannot be manually filled");
            T.Check(!s.ConfirmManual(2, "ARAM_escAPADe"), "same augment twice rejected");
            T.Check(s.ConfirmManual(2, "ARAM_ThreadtheNeedle") && s.Snapshot().HistoryComplete, "all prior rounds entered");
            T.Check(!s.TryConfirm(3, rev, "ARAM_ItsCritical"), "manual entries changed revision; stale confirmation rejected");
            T.Check(s.RemoveConfirmed(2) && !s.Snapshot().HistoryComplete, "correction makes history incomplete");
            var fresh = new AugmentSession(c.Version, "Sivir", false);
            T.Check(!fresh.Snapshot().HistoryComplete, "fresh late session is not complete");
        });

        await T.Case("session: four options allowed, five rejected", () =>
        {
            var s = new AugmentSession(c.Version, "Ashe", true);
            var rev = s.ObserveOptions(1, ["ARAM_UltimateRevolution", "ARAM_SkilledSniper", "ARAM_CelestialBody", "ARAM_ItsCritical"]);
            T.Check(s.TryConfirm(1, rev, "ARAM_ItsCritical"), "fourth card can be confirmed");
            T.Throws<ArgumentException>(() => s.ObserveOptions(2, ["a", "b", "c", "d", "e"]), "five rejected");
        });

        await T.Case("context: de-identified, canonical hash ignores revision and order", () =>
        {
            var a = Context(c, "Sivir");   // no preference: enemies are kept
            var json = a.ToPromptJson();
            T.Check(!json.Contains('#') && !json.Contains("riotId"), "no account identifiers");
            T.Check(json.Contains("220013:未验证") && json.Contains("3071:黑色切割者"), "raw item IDs preserved, unverified marked");
            var reordered = a with { Revision = 99, Enemies = ["Jax", "Brand"] };
            T.Equal(a.Hash("m", "p"), reordered.Hash("m", "p"), "revision/order independent");
            var ashe = Context(c);
            T.Check(ashe.Enemies.Length == 0 && !ashe.ToPromptJson().Contains("Brand") && ashe.ToPromptJson().Contains("大招频率优先"),
                "ultimate-priority champion: enemy team ignored, priority guidance sent");
            T.Check(a.Hash("m", "p") != a.Hash("m2", "p") && a.Hash("m", "p") != a.Hash("m", "p2"), "model and prompt version in hash");
            var withPrior = Context(c, prior: ["ARAM_escAPADe"]);
            T.Check(withPrior.Hash("m", "p") != a.Hash("m", "p") && withPrior.Confirmed.Single().Round == 1, "confirmed choice changes context");
            var longNotes = Context(c, notes: new string('x', 500));
            T.Equal(AnalysisContext.MaxNotesLength, longNotes.Notes!.Length, "notes bounded");
            T.Check(json.Length < 1600, $"compact prompt input ({json.Length} chars)");
        });

        await T.Case("context: unknown option ID rejected; no open round rejected", () =>
        {
            var s = new AugmentSession(c.Version, "Ashe", true);
            s.ObserveOptions(1, ["NOT_A_REAL_ID"]);
            T.Throws<InvalidOperationException>(() => AnalysisContext.Build(c, s.Snapshot(), new("Ashe", null, null), null, [], [], [], null, null), "unknown");
            var empty = new AugmentSession(c.Version, "Ashe", true);
            T.Throws<InvalidOperationException>(() => AnalysisContext.Build(c, empty.Snapshot(), new("Ashe", null, null), null, [], [], [], null, null), "no options");
        });

        await T.Case("preferences: six champions, ultimate priority guidance", () =>
        {
            T.Check(Prefs.Select(p => (p.ChampionKey, p.ChampionId)).SequenceEqual([("Ashe", 22), ("Teemo", 17), ("Caitlyn", 51), ("Jinx", 222), ("Karthus", 30), ("Blitzcrank", 53)]), "ids");
            T.Check(Prefs.All(Preferences.UltimatePriority), "all six are ultimate priority");
            T.Check(Preferences.Guidance(Prefs[1]).Contains("充能恢复与冷却"), "Teemo charge vs cooldown");
            T.Check(Preferences.Guidance(Prefs[0]).Contains("终极技能急速与普通技能急速") && Preferences.Guidance(Prefs[0]).Contains("不承诺零冷却"), "haste distinction");
        });

        await T.Case("ability augments: slot from card text, fixed slots, unknown stays 某技能", () =>
        {
            ChampionAbility[] ashe = [new("Q", "射手的专注"), new("W", "万箭齐发"), new("E", "鹰击长空"), new("R", "魔法水晶箭")];
            AugmentEntry E(string id, string desc) => new(id, 1, new() { ["zh_my"] = id }, AugmentRarity.Gold, desc, true, [], null, []);
            var overloaded = E("Overloaded", "使用其它技能会重置某技能的冷却时间。");
            T.Equal("R", AbilityAugments.Resolve(overloaded, "超负荷 棱彩 使用其它技能会重置魔法 水晶箭的冷却时间。", ashe)?.Slot, "OCR spacing tolerated");
            T.Check(AbilityAugments.Resolve(overloaded, "使用其它技能会重置某技能的冷却时间", ashe) is null, "no name on the card: unknown");
            T.Check(AbilityAugments.Resolve(overloaded, "万箭齐发 和 鹰击长空", ashe) is null, "two names: ambiguous, unknown");
            T.Check(AbilityAugments.FromCardText("冰川裂隙", [new("Q", "冰川"), new("R", "冰川裂隙")])?.Slot == "R", "longer name wins");
            T.Equal("R", AbilityAugments.FromCardText("会重置魔氵去水晶箭的冷却时间", ashe)?.Slot, "OCR split character (法 → 氵去) tolerated");
            T.Check(AbilityAugments.FromCardText("会重置魔法的冷却时间", ashe) is null, "too different: unknown");
            T.Equal(2, AbilityAugments.SubstringDistance("魔法水晶箭", "重置魔氵去水晶箭的"), "substring edit distance");
            T.Equal("Q", AbilityAugments.Resolve(E("ARAM_BreadAndButter", "你的某技能获得100技能加速。"), null, ashe)?.Slot, "Bread and Butter is Q (data value QAbilityHaste)");
            T.Equal("E", AbilityAugments.Resolve(E("ARAM_BreadAndCheese", "你的某技能获得100技能加速。"), "", ashe)?.Slot, "Bread and Cheese is E");
            T.Check(AbilityAugments.Resolve(E("ARAM_Deft", "获得60%攻击速度。"), "魔法水晶箭", ashe) is null, "not an ability augment");

            var data = c.Data with { Augments = [.. c.Data.Augments, overloaded] };
            var cat = new AugmentCatalog(data);
            var slots = new Dictionary<string, ChampionAbility> { ["Overloaded"] = ashe[3] };
            T.Equal("使用其它技能会重置终极技能（R「魔法水晶箭」）的冷却时间。", AbilityAugments.Fact(cat, "Overloaded", slots).Effect, "resolved for the prompt");
            T.Equal(UltimateRelation.Affects, EffectText.Ultimate(AbilityAugments.Fact(cat, "Overloaded", slots).Effect), "resolved R reads as ultimate-related");
            T.Check(AbilityAugments.Fact(cat, "Overloaded", null).Effect.Contains("某技能"), "unresolved stays 某技能");
            var kitFact = new ChampionFact("Ashe", "艾希", null, [new("P", "冰霜射击", "普攻造成缓速。"), .. ashe.Select(x => x with { Description = new string('长', 100) })]);
            var lines = kitFact.KitLines()!;
            T.Check(lines[0] == "被动「冰霜射击」：普攻造成缓速。" && lines[4].StartsWith("R「魔法水晶箭」") && lines[4].EndsWith("…") && lines[4].Length < 90, string.Join(" | ", lines));
            T.Equal("R", AbilityAugments.Resolve(overloaded, "重置冰霜射击和魔法水晶箭", kitFact.Kit!)?.Slot, "passive never chosen as the target ability");
        });

        await T.Case("ultimate tags: config verified against catalog text, ranks, labels, rule ranking", async () =>
        {
            var cat = CatalogTests.Excerpt();
            var warnings = new List<string>();
            cat.UltimateTags = UltimateTags.Load("config/augment-ultimate.json", cat, warnings);
            T.Check(warnings.All(w => w.Contains("不在当前目录")), "only entries outside the 12-entry excerpt skipped: " + string.Join("; ", warnings.Where(w => !w.Contains("不在当前目录"))));
            T.Equal(30, cat.UltimateTags.Get("ARAM_StuckInHereWithMe")?.UltimateHaste, "+30 ultimate haste verified in text");
            AugmentEntry A(string id) => cat.Get(id)!;
            T.Equal(0, cat.UltimateTags.Evaluate(A("ARAM_UltimateRevolution"), null)!.Rank, "refresh: frequency");
            T.Equal(0, cat.UltimateTags.Evaluate(A("ArcaneAxiom"), null)!.Rank, "refund: frequency");
            T.Equal(1, cat.UltimateTags.Evaluate(A("ARAM_UltimateUnstoppable"), null)!.Rank, "cast effect");
            T.Equal(5, cat.UltimateTags.Evaluate(A("ARAM_SkilledSniper"), null)!.Rank, "non-ultimate refund");
            T.Check(cat.UltimateTags.Evaluate(A("ARAM_ItsCritical"), null) is null, "unrelated: no tag");
            var titans = A("TitansPulse");   // ability augment (某技能), not in the file: effect if ultimate
            T.Equal(3, cat.UltimateTags.Evaluate(titans, null)!.Rank, "unknown slot");
            T.Equal(1, cat.UltimateTags.Evaluate(titans, new("R", "魔法水晶箭"))!.Rank, "on the ultimate");
            T.Check(cat.UltimateTags.Evaluate(titans, new("W", "万箭齐发"))!.Label.Contains("不影响大招"), "on W: unrelated");
            foreach (var id in new[] { "ARAM_UltimateRevolution", "ARAM_UltimateUnstoppable", "ARAM_SkilledSniper", "TitansPulse" })
            {
                var t = cat.UltimateTags.Evaluate(A(id), null)!;
                T.Equal(t.Rank, UltimateTags.RankOf(t.Label), "label round-trips to rank: " + t.Label);
            }

            var bad = Path.Combine(Path.GetTempPath(), "lolai-tags-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(bad, """{"schemaVersion":1,"entries":[{"id":"ARAM_StuckInHereWithMe","kind":"frequency","ultimateHaste":45,"note":"x"}]}""");
            var w2 = new List<string>();
            var stale = UltimateTags.Load(bad, cat, w2);
            File.Delete(bad);
            T.Check(stale.Get("ARAM_StuckInHereWithMe")!.UltimateHaste is null && w2.Single().Contains("45"), "number not in this patch's text: dropped with warning");

            var fact = AbilityAugments.Fact(cat, "ARAM_StuckInHereWithMe", null);
            T.Check(fact.UltimateHaste == 30 && fact.Ultimate!.StartsWith("提升大招频率"), "fact carries tag and haste");
            var s = new AugmentSession(cat.Version, "Ashe", true);
            s.ObserveOptions(1, ["ARAM_ItsCritical", "ARAM_SkilledSniper", "ARAM_UltimateUnstoppable", "ArcaneAxiom"]);
            var ctx = AnalysisContext.Build(cat, s.Snapshot(), new("Ashe", "艾希", null), 9, [], [], [], Prefs[0], null);
            T.Check(ctx.ToPromptJson().Contains("\"ultimate\":\"提升大招频率"), "label in the prompt");
            var outcome = await new AugmentAnalyzer(new FakeAiProvider(), new()).AnalyzeAsync(ctx, default);
            T.Check(outcome.Result!.Ranking.SequenceEqual(["ArcaneAxiom", "ARAM_UltimateUnstoppable", "ARAM_ItsCritical", "ARAM_SkilledSniper"]),
                "rule ranking: frequency > effect > unrelated > excludes: " + string.Join(",", outcome.Result.Ranking));
        });

        await T.Case("champion combos: config validated, matched on offered augments, sent to the prompt", () =>
        {
            var cat = CatalogTests.Excerpt();
            var warnings = new List<string>();
            ChampionCombos.Load("config/champion-combos.json", cat, warnings);
            T.Check(warnings.All(w => w.Contains("不在当前目录")), "shipped file: only entries outside the excerpt skipped: " + string.Join("; ", warnings));
            var path = Path.Combine(Path.GetTempPath(), "lolai-combos-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, """
                {"schemaVersion":1,"entries":[
                  {"champion":"Ashe","augments":["ArcaneAxiom"],"skillPoints":"E4","note":"n","simulated":"1.5秒","verification":"web+simulated","sources":["https://example.org/a"]},
                  {"champion":"Ashe","augments":["ARAM_ItsCritical"],"skillPoints":"x","note":"n","simulated":"s","verification":"web+simulated","sources":[]},
                  {"champion":"Ashe","augments":["ARAM_SkilledSniper"],"skillPoints":"x","note":"n","simulated":"s","verification":"guess","sources":[]},
                  {"champion":"Ashe","kind":"alternative","style":"暴击","augments":["ARAM_ItsCritical"],"skillPoints":"R优先","note":"n","simulated":"s","verification":"web+text","sources":["https://example.org/b"]},
                  {"champion":"Ashe","kind":"other","augments":["ARAM_ItsCritical"],"skillPoints":"x","note":"n","simulated":"s","verification":"web+text","sources":["https://example.org/b"]},
                  {"champion":"Jinx","augments":["ArcaneAxiom"],"skillPoints":"x","note":"n","simulated":"s","verification":"simulated","sources":[]}]}
                """);
            var w2 = new List<string>();
            cat.Combos = ChampionCombos.Load(path, cat, w2);
            File.Delete(path);
            T.Equal(3, cat.Combos.Entries.Count, "web entry without sources, unknown verification and unknown kind dropped: " + string.Join("; ", w2));
            T.Equal(1, cat.Combos.Match("ashe", ["ArcaneAxiom", "X"]).Length, "matched by champion (case-insensitive) and augment");
            T.Equal("[其它玩法：暴击]", ChampionCombos.Describe(cat.Combos.Match("Ashe", ["ARAM_ItsCritical"]).Single(), cat)[..9], "alternative playstyle labelled");
            T.Check(!ChampionCombos.Describe(cat.Combos.Match("Ashe", ["ARAM_ItsCritical"]).Single(), cat).Contains("模拟："), "alternatives carry no simulation");
            T.Equal(0, cat.Combos.Match("Ashe", ["ARAM_UltimateUnstoppable"]).Length, "no combo for these options");
            var s = new AugmentSession(cat.Version, "Ashe", true);
            s.ObserveOptions(1, ["ARAM_ItsCritical", "ArcaneAxiom", "ARAM_SkilledSniper"]);
            var prompt = AnalysisContext.Build(cat, s.Snapshot(), new("Ashe", "艾希", null), 9, [], [], [], null, null).ToPromptJson();
            T.Check(prompt.Contains("\"combos\":[") && prompt.Contains("加点：E4") && prompt.Contains("网络来源，机制已用数据模拟核对") && prompt.Contains("[大招频率："), prompt);
            var none = new AugmentSession(cat.Version, "Ashe", true);
            none.ObserveOptions(1, ["ARAM_SkilledSniper", "ARAM_UltimateUnstoppable"]);
            T.Check(!AnalysisContext.Build(cat, none.Snapshot(), new("Ashe", "艾希", null), 9, [], [], [], null, null).ToPromptJson().Contains("combos"), "omitted when nothing matches");
            return Task.CompletedTask;
        });

        await T.Case("strategy: first two augments set the direction; projections at current haste", () =>
        {
            var cat = CatalogTests.Excerpt();
            cat.UltimateTags = UltimateTags.Load("config/augment-ultimate.json", cat, []);
            var path = Path.Combine(Path.GetTempPath(), "lolai-strategy-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, """
                {"schemaVersion":1,"entries":[
                  {"champion":"Ashe","kind":"alternative","style":"暴击流","augments":["ARAM_ItsCritical"],"skillPoints":"x","note":"n","simulated":"s","verification":"web+text","sources":["https://example.org/b"]}]}
                """);
            cat.Combos = ChampionCombos.Load(path, cat, []);
            File.Delete(path);
            string D(params string[] ids) => UltimateStrategy.Direction(cat, "Ashe", ids.Select((id, i) => new AugmentChoice(i + 1, id)));
            T.Check(D("ARAM_ItsCritical").StartsWith("未定调"), "one pick: not locked");
            T.Check(D("ARAM_SkilledSniper", "ArcaneAxiom").StartsWith("主线：无限大招"), "frequency augment in the first two: ultimate");
            T.Check(D("ARAM_ItsCritical", "ARAM_SkilledSniper").Contains("暴击流"), "alternative combo in the first two: special playstyle");
            T.Check(D("ARAM_ItsCritical", "ArcaneAxiom").StartsWith("主线：无限大招"), "ultimate outranks the alternative");
            T.Check(D("ARAM_SkilledSniper", "ARAM_UltimateUnstoppable", "ArcaneAxiom").StartsWith("主线：常规最优"), "a third-round ultimate card does not change the direction");

            SpellTiming[] sp = [new("Q", [0, 0, 0, 0, 0, 0]), new("W", [0, 18, 14.5, 11, 7.5, 4]),
                new("E", [5, 5, 5, 5, 5, 5], [2, 2, 2, 2, 2, 2], [100, 90, 80, 70, 60, 50]), new("R", [100, 100, 80, 60])];
            var archmage = UltimateStrategy.Projection(sp, "Ashe", 70, 60, 0, 1, [], "ARAM_Archmage", false)!;
            T.Check(archmage.StartsWith("大招约每26.1秒→") && archmage.Contains("当前技能急速70"), archmage);
            T.Check(UltimateStrategy.Projection(sp, "Ashe", 70, 60, 0, 1, [], "ARAM_ItsCritical", false) is null, "unmodeled option: no projection");
            T.Check(UltimateStrategy.Projection(sp, "Ashe", 70, 60, 0, 1, [], "Overloaded", false) is null, "Overloaded not on R: no projection");
            var recursion = UltimateStrategy.Projection(sp, "Ashe", 70, 60, 0, 1, [], "ARAM_Recursion", false)!;
            T.Check(recursion.Contains("→20.7秒"), "Recursion +60 haste: 60×100/(100+130+60) = 20.7 s: " + recursion);
            return Task.CompletedTask;
        });

        await T.Case("ultimate simulator: cooldown formula, Archmage threshold, resets, charges", () =>
        {
            // Synthetic spells: R 100/80/60, E 90/80/70/60/50 (plain cooldown), W 10.
            SpellTiming[] sp = [new("W", [0, 10, 10, 10, 10, 10]), new("E", [0, 90, 80, 70, 60, 50]), new("R", [0, 100, 80, 60])];
            int[] ranks = [5, 4, 3];
            var none = UltimateSimulator.Run(sp, ranks, 100, 0, new());
            T.Check(Math.Abs(none.MeanInterval - 30) < 0.3, $"no augments: R every 60×100/200 = 30 s ({none.MeanInterval:0.00})");
            T.Check(Math.Abs(UltimateSimulator.Run(sp, ranks, 100, 50, new()).MeanInterval - 24) < 0.3, "ultimate haste only on R: 60×100/250 = 24 s");
            var rE = new HashSet<string> { "R", "E" };
            double Loop(double ah, int eRank) => UltimateSimulator.Run(sp, [5, eRank, 3], ah, 0, new(Archmage: true), RefundPool.OnCooldownOnly, cast: rE).MeanInterval;
            // R↔E refunds of 30% base sustain both when 0.3 ≥ 100/(100+AH) and bases match: AH ≥ 233 with E rank 4 (60 = 60).
            T.Check(Loop(240, 4) < 2 && Loop(150, 4) > 4, $"Archmage loop threshold near 233 AH ({Loop(240, 4):0.0}s vs {Loop(150, 4):0.0}s)");
            T.Check(Loop(240, 4) < Loop(240, 5) && Loop(240, 4) < Loop(240, 1), $"E rank 4 (base = R base) beats 5 and 1 ({Loop(240, 4):0.0}/{Loop(240, 5):0.0}/{Loop(240, 1):0.0})");
            var rev = UltimateSimulator.Run(sp, ranks, 100, 0, new(UltimateRevolution: true));
            T.Check(rev.UltimatesPerMinute > none.UltimatesPerMinute + 0.6, $"Ultimate Revolution adds a cast per 75 s ({rev.UltimatesPerMinute:0.00} vs {none.UltimatesPerMinute:0.00})");
            var over = UltimateSimulator.Run(sp, ranks, 100, 0, new(OverloadedOnR: true));
            T.Check(over.MeanInterval < 6, $"Overloaded on R: every other cast resets R ({over.MeanInterval:0.0}s)");
            SpellTiming[] teemo = [new("R", [0, 0.25, 0.25, 0.25], [3, 3, 4, 5], [0, 35, 30, 25])];
            var shrooms = UltimateSimulator.Run(teemo, [3], 0, 0, new());
            T.Check(Math.Abs(shrooms.MeanInterval - 25) < 0.5, $"charge R: one charge per 25 s at rank 3 ({shrooms.MeanInterval:0.0}s)");
        });

        await T.Case("effect text: non-ultimate and cannot-use-ultimate are not ultimate synergy", () =>
        {
            T.Equal(UltimateRelation.Affects, EffectText.Ultimate(c.Get("ARAM_UltimateRevolution")!.Description), "revolution");
            T.Equal(UltimateRelation.ExcludesUltimate, EffectText.Ultimate(c.Get("ARAM_SkilledSniper")!.Description), "sniper: 非终极技能");
            T.Equal(UltimateRelation.Blocks, EffectText.Ultimate("获得额外技能伤害、治疗、护盾和技能加速，但你无法使用终极技能。"), "back to basics (synthetic text)");
            T.Equal(UltimateRelation.None, EffectText.Ultimate(c.Get("ARAM_CelestialBody")!.Description), "celestial body");
            T.Equal(UltimateRelation.Affects, EffectText.Ultimate("非常强大。施放终极技能后获得护盾。"), "非 not adjacent");
        });

        await T.Case("live client JSON: level, stats, ultimate rank, teams; IDs not retained", () =>
        {
            var game = GameSession.Parse("""
            {"activePlayer":{"riotId":"Synthetic#NA1","level":8,"currentGold":1604.3,
              "abilities":{"R":{"abilityLevel":2,"displayName":"x"}},
              "championStats":{"abilityHaste":25.0,"abilityPower":0,"attackDamage":120.5,"attackSpeed":1.234,"critChance":0.25,"maxHealth":1500}},
             "gameData":{"gameMode":"KIWI","gameTime":600},
             "allPlayers":[
              {"riotId":"Synthetic#NA1","championName":"???","rawChampionName":"game_character_displayname_Ashe","team":"CHAOS","level":8,"items":[{"itemID":3031},{"itemID":220013}]},
              {"riotId":"Ally#NA1","championName":"x","rawChampionName":"game_character_displayname_Sivir","team":"CHAOS","level":7,"items":[]},
              {"riotId":"Foe#NA1","championName":"x","rawChampionName":"game_character_displayname_Akshan","team":"ORDER","level":8,"items":[],"runes":null}]}
            """);
            T.Check(game.IsMayhem && game.SelfLevel == 8 && game.UltimateRank == 2 && game.SelfStats!.AbilityHaste == 25, "parsed");
            T.Check(game.Self!.ChampionKey == "Ashe" && game.Allies.Single().ChampionKey == "Sivir" && game.Enemies.Single().ChampionKey == "Akshan", "teams by raw key");
            var s = new AugmentSession(c.Version, "Ashe", true);
            s.ObserveOptions(1, ["ARAM_UltimateRevolution"]);
            var ctx = AnalysisContext.Build(c, s.Snapshot(), new("Ashe", "艾希", new("魔法水晶箭", "100/80/60", null, "")), game.SelfLevel,
                game.Allies.Select(p => p.ChampionKey), game.Enemies.Select(p => p.ChampionKey), [], null, null, game.SelfStats, game.UltimateRank);
            var json = ctx.ToPromptJson();
            T.Check(json.Contains("\"abilityHaste\":25") && json.Contains("\"ultimateRank\":2") && !json.Contains("Synthetic") && !json.Contains("#"), json);
            T.Check(ctx.UltimateCooldownEstimate()!.StartsWith("64秒"), "80 × 100/125 = 64");
            var teemo = ctx with { Champion = new("Teemo", null, new("毒性陷阱", "0.25", 3, "")), UltimateRank = 1 };
            T.Check(teemo.UltimateCooldownEstimate() is null, "no cooldown estimate for charge-based ultimates");
            T.Check(ctx.Hash("m", "p") != (ctx with { Stats = game.SelfStats! with { AbilityHaste = 40 } }).Hash("m", "p"), "stats in hash");
        });

        await T.Case("analyzer: fake provider end-to-end, repeated analysis uses cache", async () =>
        {
            var fake = new FakeAiProvider();
            var analyzer = new AugmentAnalyzer(fake, new());
            var ctx = Context(c, prior: ["ARAM_escAPADe"], fromStart: true);
            var first = await analyzer.AnalyzeAsync(ctx, default);
            T.Equal(AnalysisStatus.Completed, first.Status, first.Message);
            T.Check(first.Result!.Options.Select(o => o.Id).SequenceEqual(ctx.OptionIds), "keyed by offered IDs in order");
            T.Check(!first.Result.InsufficientData && first.Result.Ranking.SequenceEqual(["ARAM_UltimateRevolution", "ARAM_StuckInHereWithMe", "ARAM_CelestialBody"]),
                "fake ranks ultimate-related effects first for an ultimate preference: " + string.Join(",", first.Result.Ranking));
            T.Check(first.Result.Options[0].Synergies.Contains("终极技能"), "ultimate preference noted");
            var again = await analyzer.AnalyzeAsync(ctx with { Revision = ctx.Revision + 5 }, default);
            T.Check(again.Status == AnalysisStatus.Cached && fake.Calls == 1 && analyzer.CallsThisSession == 1, "no second request");
        });

        await T.Case("analyzer: identical in-flight requests coalesce", async () =>
        {
            var gate = new TaskCompletionSource();
            var slow = new SlowProvider(gate.Task);
            var analyzer = new AugmentAnalyzer(slow, new());
            var ctx = Context(c);
            var a = analyzer.AnalyzeAsync(ctx, default);
            var b = analyzer.AnalyzeAsync(ctx, default);
            gate.SetResult();
            var results = await Task.WhenAll(a, b);
            T.Check(slow.Calls == 1 && results.All(r => r.Status == AnalysisStatus.Completed), "one call");
        });

        await T.Case("analyzer: per-session budget, reset on new session", async () =>
        {
            var analyzer = new AugmentAnalyzer(new FakeAiProvider(), new(MaxCallsPerSession: 1));
            T.Equal(AnalysisStatus.Completed, (await analyzer.AnalyzeAsync(Context(c), default)).Status, "first");
            var second = await analyzer.AnalyzeAsync(Context(c, "Jinx"), default);
            T.Check(second.Status == AnalysisStatus.BudgetExhausted && !second.HasResult, "budget exhausted");
            analyzer.ResetSession();
            T.Equal(AnalysisStatus.Completed, (await analyzer.AnalyzeAsync(Context(c, "Jinx"), default)).Status, "after reset");
        });

        await T.Case("analyzer: rejects unknown, duplicate, missing IDs, bad ranking, malformed output", async () =>
        {
            var ctx = Context(c);
            var ids = ctx.OptionIds;
            string Result(IEnumerable<string> optionIds, string[] ranking, bool insufficient = false) => new JsonObject
            {
                ["options"] = new JsonArray([.. optionIds.Select(id => (JsonNode)new JsonObject
                    { ["id"] = id, ["strengths"] = "a", ["tradeoffs"] = "b", ["synergies"] = "c", ["uncertainty"] = "d" })]),
                ["ranking"] = new JsonArray([.. ranking.Select(r => (JsonNode)JsonValue.Create(r)!)]),
                ["rankingBasis"] = "x", ["insufficientData"] = insufficient
            }.ToJsonString();
            bool Valid(string text) => AugmentAnalyzer.TryValidate(text, ctx, ctx.ToPromptJson(), out _, out _);
            T.Check(Valid(Result(ids, [ids[2], ids[0], ids[1]])), "valid full ranking");
            T.Check(Valid(Result(ids, [], true)), "valid insufficient");
            T.Check(!Valid(Result([ids[0], ids[1], "ARAM_ItsCritical"], [])), "unoffered ID");
            T.Check(!Valid(Result([ids[0], ids[0], ids[1]], [])), "duplicate ID");
            T.Check(!Valid(Result([ids[0], ids[1]], [])), "missing option");
            T.Check(!Valid(Result(ids, [ids[0]])), "partial ranking");
            T.Check(!Valid(Result(ids, [ids[0], ids[0], ids[1]])), "duplicate ranking");
            T.Check(!Valid(Result(ids, [ids[0], ids[1], ids[2]], true)), "insufficient with ranking");
            T.Check(!Valid("{not json"), "malformed json");
            T.Check(!Valid("""{"options":[]}"""), "missing fields");

            var fake = new FakeAiProvider { Override = _ => "{oops" };
            var outcome = await new AugmentAnalyzer(fake, new()).AnalyzeAsync(ctx, default);
            T.Check(outcome.Status == AnalysisStatus.Invalid && !outcome.HasResult, "malformed provider result surfaced");
        });

        await T.Case("analyzer: numbers absent from verified input are flagged", () =>
        {
            var ctx = Context(c);
            var text = new JsonObject
            {
                ["options"] = new JsonArray([.. ctx.OptionIds.Select((id, i) => (JsonNode)new JsonObject
                    { ["id"] = id, ["strengths"] = i == 0 ? "冷却75秒刷新" : "提升 37% 伤害", ["tradeoffs"] = "", ["synergies"] = "", ["uncertainty"] = "" })]),
                ["ranking"] = new JsonArray(), ["rankingBasis"] = "", ["insufficientData"] = true
            }.ToJsonString();
            T.Check(AugmentAnalyzer.TryValidate(text, ctx, ctx.ToPromptJson(), out var r, out _), "valid");
            T.Check(r!.Warnings.Length == 2 && r.Warnings.All(w => w.Contains("37")), "75 is verified, 37 is flagged");
        });

        await T.Case("analyzer: stale result detectable after reroll", async () =>
        {
            var s = new AugmentSession(c.Version, "Ashe", true);
            s.ObserveOptions(1, ["ARAM_UltimateRevolution", "ARAM_CelestialBody"]);
            var ctx = AnalysisContext.Build(c, s.Snapshot(), new("Ashe", null, null), null, [], [], [], null, null);
            var outcome = await new AugmentAnalyzer(new FakeAiProvider(), new()).AnalyzeAsync(ctx, default);
            s.ObserveOptions(1, ["ARAM_UltimateRevolution", "ARAM_ItsCritical"]);
            T.Check(outcome.Revision != s.Snapshot().Revision, "reroll invalidates result");
        });

        await T.Case("openai: request shape, store=false, strict schema, usage breakdown", async () =>
        {
            var http = new FakeHttp((_, _) => Task.FromResult(FakeHttp.Json(Completed(FakeText(Context(c))))));
            var provider = new OpenAiResponsesProvider(new HttpClient(http), new("sk-test-not-real", "gpt-5.4-mini", "low", TimeSpan.FromSeconds(5)));
            var analyzer = new AugmentAnalyzer(provider, new());
            var outcome = await analyzer.AnalyzeAsync(Context(c), default);
            T.Equal(AnalysisStatus.Completed, outcome.Status, outcome.Message);
            T.Equal(new AiUsage(812, 512, 180, 64), outcome.Usage, "usage");
            var (request, body) = http.Requests.Single();
            T.Equal("https://api.openai.com/v1/responses", request.RequestUri!.ToString(), "endpoint");
            T.Equal("Bearer", request.Headers.Authorization!.Scheme, "auth header");
            using var doc = JsonDocument.Parse(body!);
            var root = doc.RootElement;
            T.Check(!root.GetProperty("store").GetBoolean() && root.GetProperty("max_output_tokens").GetInt32() == 800, "store=false, 800 tokens");
            T.Check(root.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean(), "strict schema");
            T.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString(), "reasoning effort");
            T.Check(!body!.Contains("sk-test-not-real"), "key never in body");
            var input = root.GetProperty("input").GetString()!;
            T.Check(input.Length < 1600, $"compact input {input.Length} chars");
        });

        await T.Case("openai: 401, 403, 429, timeout, token limit, refusal, missing key", async () =>
        {
            async Task<AiErrorKind?> Kind(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, string key = "k")
            {
                var p = new OpenAiResponsesProvider(new HttpClient(new FakeHttp(respond)), new(key, "m", null, TimeSpan.FromMilliseconds(200)));
                var outcome = await new AugmentAnalyzer(p, new()).AnalyzeAsync(Context(c), default);
                return outcome.Error;
            }
            Task<HttpResponseMessage> Status(HttpStatusCode code) => Task.FromResult(FakeHttp.Json("""{"error":{"message":"x"}}""", code));
            T.Equal(AiErrorKind.Unauthorized, await Kind((_, _) => Status(HttpStatusCode.Unauthorized)), "401");
            T.Equal(AiErrorKind.Forbidden, await Kind((_, _) => Status(HttpStatusCode.NotFound)), "404 model");
            T.Equal(AiErrorKind.RateLimited, await Kind((_, _) => Status(HttpStatusCode.TooManyRequests)), "429");
            T.Equal(AiErrorKind.Timeout, await Kind(async (_, ct) => { await Task.Delay(5000, ct); return FakeHttp.Json("{}"); }), "timeout");
            T.Equal(AiErrorKind.TokenLimit, await Kind((_, _) => Task.FromResult(FakeHttp.Json(
                """{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"usage":{"input_tokens":700,"output_tokens":300,"output_tokens_details":{"reasoning_tokens":300}}}"""))), "token budget");
            T.Equal(AiErrorKind.Refusal, await Kind((_, _) => Task.FromResult(FakeHttp.Json(
                """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"no"}]}]}"""))), "refusal");
            T.Equal(AiErrorKind.Malformed, await Kind((_, _) => Task.FromResult(FakeHttp.Json("not json"))), "malformed body");
            T.Equal(AiErrorKind.MissingKey, await Kind((_, _) => throw new Exception("must not send"), key: ""), "missing key");
        });

        await T.Case("openai: failed calls still count usage; no automatic retry", async () =>
        {
            var http = new FakeHttp((_, _) => Task.FromResult(FakeHttp.Json("""{"error":{}}""", HttpStatusCode.TooManyRequests)));
            var analyzer = new AugmentAnalyzer(new OpenAiResponsesProvider(new HttpClient(http), new("k", "m", null, TimeSpan.FromSeconds(5))), new());
            await analyzer.AnalyzeAsync(Context(c), default);
            T.Check(http.Requests.Count == 1 && analyzer.CallsThisSession == 1, "exactly one request");
        });

        await T.Case("pricing: only configured prices produce estimates", () =>
        {
            var p = new AiPricing(1m, 0.1m, 4m);
            T.Equal(0.000812m - 0.000512m + 0.0000512m + 0.00072m, p.Estimate(new(812, 512, 180, 64)), "estimate");
        });
    }

    // Offline review scenarios: Sivir plus each preferred ultimate champion, using verified
    // excerpt effects and the deterministic fake provider. Output is printed for manual review.
    public static async Task Scenarios()
    {
        var c = CatalogTests.Excerpt();
        await T.Case("scenarios: Sivir + preferred ultimate champions (fake provider, printed for review)", async () =>
        {
            var analyzer = new AugmentAnalyzer(new FakeAiProvider(), new(MaxCallsPerSession: 20));
            foreach (var champ in new[] { "Sivir", "Ashe", "Teemo", "Caitlyn", "Jinx", "Karthus" })
            {
                var ctx = Context(c, champ, prior: ["ARAM_escAPADe"], options: ["ARAM_UltimateRevolution", "ARAM_SkilledSniper", "ARAM_StuckInHereWithMe"]);
                var outcome = await analyzer.AnalyzeAsync(ctx, default);
                T.Equal(AnalysisStatus.Completed, outcome.Status, champ);
                var expectsUlt = champ != "Sivir";
                T.Check(outcome.Result!.Options[0].Synergies.Contains("大招频率偏好相关") == expectsUlt, $"{champ} preference handling");
                T.Check(!outcome.Result.Options[1].Synergies.Contains("偏好相关") &&
                    outcome.Result.Options[1].Synergies.Contains("非终极技能") == expectsUlt, $"{champ}: 狙击精英 (non-ultimate) is not ultimate synergy");
                T.Check((outcome.Result.Ranking.Length > 0) == expectsUlt && (!expectsUlt || outcome.Result.Ranking[^1] == "ARAM_SkilledSniper"), $"{champ} rule ranking");
                Console.WriteLine($"      {champ}: input≈{ctx.ToPromptJson().Length} chars | " +
                    string.Join(" | ", outcome.Result.Options.Select(o => $"{c.DisplayName(o.Id)}: {o.Synergies}")));
            }
        });
    }

    sealed class SlowProvider(Task gate) : IAiProvider
    {
        public int Calls;
        public string Name => "slow";
        public string Model => "slow";
        public bool IsBillable => false;
        public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await gate;
            return await new FakeAiProvider().CompleteAsync(request, ct);
        }
    }

    static string FakeText(AnalysisContext ctx) =>
        new FakeAiProvider().CompleteAsync(new("", ctx.ToPromptJson(), "s", new(), 300), default).Result.Text;

    static string Completed(string text) => new JsonObject
    {
        ["status"] = "completed",
        ["output"] = new JsonArray(new JsonObject
        {
            ["type"] = "message",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text })
        }),
        ["usage"] = new JsonObject
        {
            ["input_tokens"] = 812, ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 512 },
            ["output_tokens"] = 180, ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 64 }
        }
    }.ToJsonString();
}
