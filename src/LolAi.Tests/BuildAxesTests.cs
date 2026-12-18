using System.IO;
using System.Text.Json.Nodes;
using LolAi.Core;

namespace LolAi.Tests;

// Augment build axes, champion fit, reroll advice, and enemy-aware item scoring.
internal static class BuildAxesTests
{
    public static async Task Run()
    {
        var c = CatalogTests.Excerpt();
        var warnings = new List<string>();
        c.Axes = AugmentAxes.Load("config/augment-axes.json", c, warnings);
        var prefs = Preferences.Load("config/champion-preferences.json");

        await T.Case("axes: config loads against the catalog; every excerpt augment is classified", () =>
        {
            T.Equal(12, c.Axes.Count, "excerpt entries classified");
            T.Check(warnings.All(w => w.Contains("不在当前目录")), "only IDs outside the excerpt are reported: " + warnings.FirstOrDefault(w => !w.Contains("不在当前目录")));
            T.Check(c.Axes.Get("ARAM_ItsCritical")!.SequenceEqual([BuildAxis.CRIT]) && c.Axes.Get("TitansPulse")!.SequenceEqual([BuildAxis.TANK, BuildAxis.SKILL]), "parsed axes");
        });

        await T.Case("axes: champion profiles from role tags and attack/magic ratings", () =>
        {
            var ashe = ChampionProfile.From(["Marksman", "Support"], 7, 2);
            T.Check(ashe.Primary.SequenceEqual([BuildAxis.AD, BuildAxis.AS, BuildAxis.CRIT]) && ashe.DamageType == "物理伤害英雄", ashe.Summary);
            T.Check(!ashe.Secondary.Contains(BuildAxis.AP) && ashe.Secondary.Contains(BuildAxis.ALLY), "support secondary without AP: " + ashe.Summary);
            var malphite = ChampionProfile.From(["Tank", "Fighter"], 5, 7);
            T.Check(malphite.Primary.Contains(BuildAxis.AP) && !malphite.Primary.Contains(BuildAxis.AD) && !malphite.Secondary.Contains(BuildAxis.AD), "AP tank by ratings: " + malphite.Summary);
            var apMarksman = ChampionProfile.From(["Marksman", "Assassin"], 5, 7);
            T.Check(apMarksman.Primary.SequenceEqual([BuildAxis.AP, BuildAxis.AS, BuildAxis.CRIT]), "Marksman-tagged AP champion: " + apMarksman.Summary);
            T.Check(ChampionProfile.From(["Mage"]).Primary.SequenceEqual([BuildAxis.AP, BuildAxis.SKILL]), "no ratings: from tags");
            T.Equal("物理/魔法混合", ChampionProfile.From(["Fighter"], 6, 6).DamageType, "mixed");
        });

        await T.Case("axes: fit ranks (fits, partial, secondary, universal, mechanic, unrelated, wrong damage type)", () =>
        {
            var ashe = ChampionProfile.From(["Marksman", "Support"], 7, 2);
            var brand = ChampionProfile.From(["Mage"], 2, 9);
            AxisFit F(string axes, ChampionProfile p) => AugmentAxes.Fit([.. axes.Split(',').Select(Enum.Parse<BuildAxis>)], p);
            T.Equal(new AxisFit(0, "契合：暴击"), F("CRIT", ashe), "crit for a marksman");
            T.Equal(new AxisFit(3, "不契合：法强，你是物理伤害英雄"), F("AP", ashe), "AP card for an AD champion");
            T.Check(F("AP,AS,CRIT", ashe) is { Rank: 1 } partial && partial.Label.StartsWith("部分契合：普攻攻速、暴击"), "Zealot-like card: partial");
            T.Check(F("SKILL", ashe) is { Rank: 1, Label: "次要契合：技能" }, "secondary role");
            T.Equal(new AxisFit(1, "通用"), F("ANY", ashe), "universal");
            T.Equal(1, F("SPECIAL", ashe).Rank, "mechanic-specific: neutral, model checks the kit");
            T.Equal(new AxisFit(2, "无关：坦度"), F("TANK", brand), "tank card for a mage");
            T.Equal(3, F("AD", brand).Rank, "AD card for a mage");
            foreach (var label in new[] { "契合：暴击", "部分契合：x", "通用", "无关：坦度", "不契合：法强" })
                T.Check(AugmentAxes.RankOf(label) == AugmentAxes.Fit(label switch
                {
                    "契合：暴击" => [BuildAxis.CRIT], "无关：坦度" => [BuildAxis.TANK], "不契合：法强" => [BuildAxis.AP],
                    "通用" => [BuildAxis.ANY], _ => [BuildAxis.AP, BuildAxis.AS]
                }, label == "无关：坦度" ? brand : ashe).Rank, "label rank round trip: " + label);
        });

        AnalysisContext Ctx(string champion, string[] options, ChampionProfile profile)
        {
            var s = new AugmentSession(c.Version, champion, true);
            s.ObserveOptions(1, options);
            return AnalysisContext.Build(c, s.Snapshot(), new(champion, champion, null, Profile: profile), 9, [], ["Brand"], [],
                prefs.FirstOrDefault(p => p.ChampionKey == champion), null);
        }

        await T.Case("augments: fit and profile reach the prompt; rule provider ranks by fit without a preference", async () =>
        {
            var sivir = ChampionProfile.From(["Marksman"], 9, 1);
            var ctx = Ctx("Sivir", ["ARAM_CelestialBody", "ARAM_ItsCritical", "ARAM_ThreadtheNeedle"], sivir);
            var json = ctx.ToPromptJson();
            T.Check(json.Contains("\"profile\":\"物理伤害英雄；主要：物理、普攻攻速、暴击\"") && json.Contains("\"fit\":\"契合：暴击\"") && json.Contains("\"fit\":\"无关：坦度\""), json);
            var analyzer = new AugmentAnalyzer(new FakeAiProvider(), new AnalyzerOptions());
            var r = (await analyzer.AnalyzeAsync(ctx, default)).Result!;
            T.Check(r.Ranking.SequenceEqual(["ARAM_ItsCritical", "ARAM_ThreadtheNeedle", "ARAM_CelestialBody"]) && r.Reroll is null, string.Join(",", r.Ranking) + " reroll=" + r.Reroll);
            T.Check(r.RankingBasis.Contains("契合度"), r.RankingBasis);
            T.Check(AugmentAnalyzer.Instructions.Contains("实时属性") && !AugmentAnalyzer.Instructions.Contains("赛后保存"), "stale post-game wording removed");
        });

        await T.Case("augments: reroll suggested only when no card suits (rule provider), worst card named", async () =>
        {
            var brand = ChampionProfile.From(["Mage"], 2, 9);
            var analyzer = new AugmentAnalyzer(new FakeAiProvider(), new AnalyzerOptions());
            var bad = (await analyzer.AnalyzeAsync(Ctx("Brand", ["ARAM_CelestialBody", "ARAM_escAPADe", "SteadfastPresence"], brand), default)).Result!;
            T.Equal("ARAM_escAPADe", bad.Reroll, "all unrelated or wrong type: reroll the wrong-damage-type card");
            var ok = (await analyzer.AnalyzeAsync(Ctx("Brand", ["ARAM_CelestialBody", "ARAM_escAPADe", "ARAM_WithHaste"], brand), default)).Result!;
            T.Check(ok.Reroll is null && ok.Ranking[0] == "ARAM_WithHaste", "a fitting card: pick it, no reroll");
            // Ultimate priority after the direction is locked: no ultimate-related card → reroll.
            var s = new AugmentSession(c.Version, "Ashe", true);
            foreach (var (round, id) in new[] { (1, "ARAM_UltimateRevolution"), (2, "ARAM_StuckInHereWithMe") })
                T.Check(s.TryConfirm(round, s.ObserveOptions(round, [id]), id), "prior");
            s.ObserveOptions(3, ["ARAM_ItsCritical", "ARAM_escAPADe", "ARAM_CelestialBody"]);
            c.UltimateTags = UltimateTags.Load("config/augment-ultimate.json", c, []);
            var ctx = AnalysisContext.Build(c, s.Snapshot(), new("Ashe", "艾希", new UltimateInfo("R", "100/80/60", null, "x"), Profile: ChampionProfile.From(["Marksman"], 7, 2)),
                11, [], [], [], prefs.First(p => p.ChampionKey == "Ashe"), null);
            T.Check(ctx.Strategy!.StartsWith("主线：无限大招"), ctx.Strategy);
            var ult = (await analyzer.AnalyzeAsync(ctx, default)).Result!;
            T.Check(ult.Reroll is not null && ctx.OptionIds.Contains(ult.Reroll), "ultimate direction, no ultimate card: reroll " + ult.Reroll);
            c.UltimateTags = UltimateTags.Empty;
        });

        await T.Case("augments: decisive rounds answered by rule without a request; close calls go to the model", async () =>
        {
            var brand = ChampionProfile.From(["Mage"], 2, 9);
            var fake = new FakeAiProvider();
            var analyzer = new AugmentAnalyzer(fake, new AnalyzerOptions());
            var one = await analyzer.AnalyzeAsync(Ctx("Brand", ["ARAM_CelestialBody", "ARAM_escAPADe", "ARAM_WithHaste"], brand), default);
            T.Check(one.Result!.Ranking[0] == "ARAM_WithHaste" && fake.Calls == 0 && analyzer.CallsThisSession == 0 && analyzer.RuleAnswers == 1 &&
                one.Result.RankingBasis.StartsWith("规则：唯一契合"), "only fitting card: no request; " + one.Result.RankingBasis);
            var sivir = ChampionProfile.From(["Marksman"], 9, 1);
            await analyzer.AnalyzeAsync(Ctx("Sivir", ["ARAM_CelestialBody", "ARAM_ItsCritical", "ARAM_ThreadtheNeedle"], sivir), default);
            T.Equal(1, fake.Calls, "two plausible cards: the model decides");
        });

        await T.Case("augments: reroll validation (offered card or empty; absent tolerated)", () =>
        {
            var ctx = Ctx("Sivir", ["ARAM_CelestialBody", "ARAM_ItsCritical"], ChampionProfile.From(["Marksman"], 9, 1));
            string R(string? reroll)
            {
                var o = new JsonObject
                {
                    ["options"] = new JsonArray([.. ctx.OptionIds.Select(id => (JsonNode)new JsonObject
                        { ["id"] = id, ["strengths"] = "s", ["tradeoffs"] = "t", ["synergies"] = "y", ["uncertainty"] = "u" })]),
                    ["ranking"] = new JsonArray([.. ctx.OptionIds.Select(id => (JsonNode)JsonValue.Create(id)!)]),
                    ["rankingBasis"] = "b", ["insufficientData"] = false
                };
                if (reroll is not null) o["reroll"] = reroll;
                return o.ToJsonString();
            }
            bool Ok(string text, out AnalysisResult? r) => AugmentAnalyzer.TryValidate(text, ctx, ctx.ToPromptJson(), out r, out _);
            T.Check(Ok(R("ARAM_CelestialBody"), out var a) && a!.Reroll == "ARAM_CelestialBody", "offered card");
            T.Check(Ok(R(""), out var b) && b!.Reroll is null, "empty: no reroll");
            T.Check(Ok(R(null), out var n) && n!.Reroll is null, "absent: no reroll");
            T.Check(!Ok(R("ARAM_WithHaste"), out _), "card not offered rejected");
            T.Check(AugmentAnalyzer.Schema()["required"]!.AsArray().Any(x => (string?)x == "reroll"), "schema requires reroll (strict mode)");
        });

        await T.Case("items: enemy damage from ratings and builds; penetration vs stacked resists; anti-heal vs healers", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "lolai-axes-" + Guid.NewGuid().ToString("N"));
            try
            {
                var dd = await ItemTests.SyntheticDataDragon(root);
                T.Check(dd.FindChampion("Brand") is { Attack: 2, Magic: 9 }, "champion ratings parsed");
                T.Check(dd.CompletedItem(3033)!.Tags.Contains("GrievousWounds") && !dd.CompletedItem(3031)!.Tags.Contains("GrievousWounds"), "anti-heal tag from 重创");
                double S(int id, string[] tags, TeamMember[] enemies, bool ult = false) =>
                    ItemAdvisor.Score(dd.CompletedItems, tags, enemies, [], ult, []).FirstOrDefault(x => x.Item.Id == id).Score;
                TeamMember E(string key, int atk, int mag, string[]? items = null) => new(key, dd.FindChampion(key)?.Tags ?? ["Fighter"], atk, mag, items);
                // Three Fighter-tagged champions that the ratings say deal magic damage: magic resist, not armor.
                var apFighters = new[] { E("A", 2, 9), E("B", 3, 8), E("C", 2, 8) };
                T.Check(S(3065, ["Tank"], apFighters) > S(3065, ["Tank"], [E("A", 9, 2), E("B", 8, 3), E("C", 8, 2)]), "ratings decide the damage type, not only tags");
                // Builds pull the estimate: a Marksman-tagged enemy building AP items counts as magic damage.
                T.Check(S(3065, ["Tank"], [E("A", 5, 5, ["SpellDamage", "SpellDamage"]), E("B", 5, 5, ["SpellDamage"]), E("C", 5, 5, ["SpellDamage"])]) >
                    S(3065, ["Tank"], [E("A", 5, 5), E("B", 5, 5), E("C", 5, 5)]), "AP builds raise magic resist");
                var armored = new[] { E("A", 7, 2, ["Armor", "Health"]), E("B", 7, 2, ["Armor"]), E("C", 7, 2, ["Armor"]) };
                T.Check(S(3033, ["Marksman"], armored) > S(3033, ["Marksman"], [E("A", 7, 2), E("B", 7, 2), E("C", 7, 2)]), "stacked armor raises armor penetration");
                var healers = new[] { E("A", 7, 2, ["LifeSteal"]), E("B", 7, 2, ["SpellVamp"]), E("C", 7, 2) };
                T.Check(S(3033, ["Marksman"], healers) > S(3033, ["Marksman"], [E("A", 7, 2), E("B", 7, 2), E("C", 7, 2)]), "healers raise anti-heal");
                T.Check(S(3033, ["Marksman"], healers, ult: true) == S(3033, ["Marksman"], [], ult: true), "ultimate priority still ignores enemies");
                var ctx = ItemAdvisor.BuildContext("16.24", new ChampionFact("Sivir", null, null), ["Marksman"], 9, null, [],
                    [new("Brand", ["Mage"], 2, 9, ["SpellDamage"], ["中娅沙漏"])], [], [], null, dd.CompletedItems);
                T.Check(ctx.ToPromptJson().Contains("Brand(Mage)[中娅沙漏]") && ItemAdvisor.Instructions.Contains("重创"), "enemy builds in the item prompt");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
    }
}
