using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using LolAi.Core;

namespace LolAi.Tests;

internal static class ItemTests
{
    // SYNTHETIC Data Dragon-shaped data (names/tags resemble real items; stats are illustrative).
    static string Item(string name, int total, string tags, string stats, bool map12 = true, string? into = null, string plain = "",
        string passive = "效果", string? required = null, string? from = null) => $$"""
        {"name":"{{name}}",{{(from is null ? "" : $"\"from\":[\"{from}\"],")}}"description":"<mainText><stats>{{stats}}</stats><br><br>{{passive}}</mainText>","plaintext":"{{plain}}",{{(required is null ? "" : $"\"requiredChampion\":\"{required}\",")}}
         "gold":{"base":500,"purchasable":true,"total":{{total}},"sell":1},"tags":[{{tags}}],"maps":{"11":true,"12":{{(map12 ? "true" : "false")}}}
         {{(into is null ? "" : $",\"into\":[\"{into}\"]")}}}
        """;

    public static readonly string ItemsJson = "{\"data\":{" + string.Join(",",
        "\"3031\":" + Item("无尽之刃", 3500, "\"CriticalStrike\",\"Damage\"", "<attention>75</attention> 物理攻击<br><attention>25%</attention> 暴击机率", from: "1038"),
        "\"3046\":" + Item("幻影之舞", 2650, "\"AttackSpeed\",\"CriticalStrike\",\"NonbootsMovement\"", "<attention>60%</attention> 攻击速度"),
        "\"3156\":" + Item("玛莫提乌斯之噬", 3100, "\"Damage\",\"SpellBlock\",\"LifeSteal\"", "<attention>60</attention> 物理攻击<br><attention>40</attention> 魔法防御"),
        "\"3071\":" + Item("黑色切割者", 3000, "\"Health\",\"Damage\",\"AbilityHaste\",\"ArmorPenetration\"", "<attention>40</attention> 物理攻击<br><attention>20</attention> 技能急速"),
        "\"3089\":" + Item("灭世者的死亡之帽", 3600, "\"SpellDamage\"", "<attention>130</attention> 魔法攻击"),
        "\"3065\":" + Item("振奋盔甲", 2700, "\"Health\",\"SpellBlock\",\"AbilityHaste\"", "<attention>450</attention> 生命<br><attention>60</attention> 魔法防御"),
        "\"1038\":" + Item("暴风之剑", 1300, "\"Damage\"", "<attention>40</attention> 物理攻击", into: "3031"),
        "\"3006\":" + Item("狂战士胫甲", 1100, "\"Boots\",\"AttackSpeed\"", "<attention>25%</attention> 攻击速度"),
        "\"3158\":" + Item("明朗之靴", 900, "\"Boots\",\"AbilityHaste\"", "<attention>10</attention> 技能急速", into: "3171"),
        "\"3171\":" + Item("绯色明悟", 900, "\"Boots\",\"AbilityHaste\"", "<attention>20</attention> 技能急速", map12: false),
        "\"3073\":" + Item("实验海克斯板", 3000, "\"Health\",\"Damage\",\"AttackSpeed\",\"AbilityHaste\"", "<attention>40</attention> 物理攻击<br><attention>450</attention> 生命", passive: "<passive>海克斯充能</passive>获得30终极技能加速。"),
        "\"3118\":" + Item("恶念", 3000, "\"SpellDamage\",\"Mana\",\"AbilityHaste\"", "<attention>90</attention> 魔法攻击", plain: "", passive: "<passive>轻藐</passive>获得20终极技能加速。"),
        "\"2512\":" + Item("猎魔者弩箭", 2800, "\"AttackSpeed\",\"CriticalStrike\",\"NonbootsMovement\"", "<attention>25%</attention> 攻击速度", passive: "<passive>暗夜守望</passive>获得30终极技能加速。"),
        "\"3033\":" + Item("致死宣告", 3000, "\"Damage\",\"ArmorPenetration\"", "<attention>35</attention> 物理攻击", passive: "<passive>重创</passive>施加40%重创效果。"),
        "\"3599\":" + Item("黑色长矛", 0 + 2500, "\"Damage\",\"CriticalStrike\"", "x", required: "Kalista"),
        "\"3999\":" + Item("峡谷专属", 3000, "\"Damage\"", "x", map12: false),
        "\"223031\":" + Item("无尽之刃", 2500, "\"CriticalStrike\"", "x")) + "}}";

    public static readonly string ChampionsJson = """
        {"data":{
          "Ashe":{"key":"22","name":"艾希","title":"寒冰射手","tags":["Marksman","Support"]},
          "Sivir":{"key":"15","name":"希维尔","title":"x","tags":["Marksman"]},
          "Jinx":{"key":"222","name":"金克斯","title":"x","tags":["Marksman"]},
          "Brand":{"key":"63","name":"布兰德","title":"x","tags":["Mage"],"info":{"attack":2,"defense":2,"magic":9,"difficulty":4}},
          "Lux":{"key":"99","name":"拉克丝","title":"x","tags":["Mage","Support"]},
          "Zyra":{"key":"143","name":"婕拉","title":"x","tags":["Mage","Support"]},
          "Malphite":{"key":"54","name":"墨菲特","title":"x","tags":["Tank","Fighter"]},
          "Teemo":{"key":"17","name":"提莫","title":"x","tags":["Marksman","Mage"]},
          "Karthus":{"key":"30","name":"卡尔萨斯","title":"x","tags":["Mage"]},
          "Blitzcrank":{"key":"53","name":"布里茨","title":"x","tags":["Tank","Support"]}}}
        """;

    // SYNTHETIC Data Dragon detail + CommunityDragon bin for a charge-based ultimate.
    const string TeemoDetail = """
        {"data":{"Teemo":{"spells":[{},{},{},{"name":"毒性陷阱","cooldownBurn":"0.25","maxammo":"3","description":"<b>蘑菇</b>"}]}}}
        """;
    const string TeemoBin = """
        {"Characters/Teemo/CharacterRecords/Root":{"__type":"CharacterRecord","spellNames":["TeemoQAbility/TeemoQ","W","E","TeemoRAbility/TeemoR"]},
         "Characters/Teemo/Spells/TeemoRAbility/TeemoR":{"mSpell":{"cooldownTime":[0.25,0.25,0.25,0.25],"mMaxAmmo":[3,3,4,5,3],"mAmmoRechargeTime":[0,35,30,25,0]}}}
        """;

    public static async Task<DataDragon> SyntheticDataDragon(string root)
    {
        var http = new HttpClient(new FakeHttp((req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.EndsWith("/item.json")) return Task.FromResult(FakeHttp.Json(ItemsJson));
            if (p.EndsWith("/champion.json")) return Task.FromResult(FakeHttp.Json(ChampionsJson));
            if (p.EndsWith("/champion/Teemo.json")) return Task.FromResult(FakeHttp.Json(TeemoDetail));
            if (p == "/16.24/game/data/characters/teemo/teemo.bin.json") return Task.FromResult(FakeHttp.Json(TeemoBin));
            throw new HttpRequestException("not served in tests: " + p);
        }));
        var dd = new DataDragon(new SafeDownloader(http), root);
        await dd.LoadAsync("16.24.1", default);
        return dd;
    }

    public static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "lolai-items-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dd = await SyntheticDataDragon(root);
            var c = CatalogTests.Excerpt();
            TeamMember M(string key) => new(key, dd.FindChampion(key)!.Tags, Name: dd.FindChampion(key)!.Name);

            await T.Case("items: completed-item filter (map 12, legendary, boots; no components, other maps, 6-digit)", () =>
            {
                var ids = dd.CompletedItems.Select(i => i.Id).Order().ToArray();
                T.Check(ids.SequenceEqual([2512, 3006, 3031, 3033, 3046, 3065, 3071, 3073, 3089, 3118, 3156, 3158, 3599]), string.Join(",", ids) + " (3158 kept: its upgrade is not sold on map 12)");
                T.Check(dd.CompletedItem(2512) is { UltimateHaste: true, Ultimate: "暗夜守望获得30终极技能加速" }, dd.CompletedItem(2512)!.Ultimate ?? "null");
                T.Check(dd.CompletedItem(3031)!.Ultimate is null && dd.CompletedItem(3599)!.RequiredChampion == "Kalista", "no ult passive; champion-exclusive flagged");
                T.Equal("75 物理攻击，25% 暴击机率", dd.CompletedItem(3031)!.Stats, "stats text");
                T.Check(dd.FindChampion("Ashe")!.Tags.SequenceEqual(["Marksman", "Support"]), "champion tags");
                T.Check(dd.Canonical(223031) == 3031 && dd.Canonical(3046) == 3046 && dd.Canonical(999999) == 999999, "mode copy of an item counts as the map-12 item");
            });

            await T.Case("ultimate charges: Teemo recharge per rank from champion bin; estimate uses recharge, not lockout", async () =>
            {
                var ult = await dd.UltimateAsync("Teemo", default);
                T.Check(ult is { MaxCharges: 3 } && ult.ChargesByRank!.SequenceEqual([3, 4, 5]) && ult.RechargeByRank!.SequenceEqual([35.0, 30, 25]), "charges/recharge");
                var s = new AugmentSession(c.Version, "Teemo", true);
                s.ObserveOptions(1, ["ARAM_UltimateRevolution"]);
                var ctx = AnalysisContext.Build(c, s.Snapshot(), new("Teemo", "提莫", ult), 11, [], [], [], null, null,
                    new ChampionStats(20, null, null, null, null, null, null, null, null), 2);
                T.Check(ctx.UltimateCooldownEstimate()!.StartsWith("每层充能约25秒，最多4层"), ctx.UltimateCooldownEstimate()!);
                var json = ctx.ToPromptJson();
                T.Check(json.Contains("\"rechargeSecondsByRank\":\"35/30/25\"") && !json.Contains("\"cooldown\":\"0.25\""), json);
            });

            await T.Case("items: rule scoring by role, enemy damage profile, augments, preference, ownership", () =>
            {
                var adc = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], false, []);
                T.Check(adc[0].Item.Id is 3031 or 3046, "crit/attack speed first for marksman: " + adc[0].Item.Name);
                T.Check(adc.All(x => x.Item.Id != 3089), "no AP item for marksman");
                var tank = ItemAdvisor.Score(dd.CompletedItems, ["Tank"], [M("Brand"), M("Lux"), M("Zyra")], [], false, []);
                T.Equal(3065, tank[0].Item.Id, "tank vs three mages: magic resist health item");
                var ult = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], true, []);
                var noUlt = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], false, []);
                T.Check(ult.First(x => x.Item.Id == 3071).Score > noUlt.First(x => x.Item.Id == 3071).Score, "ultimate preference boosts haste");
                var crit = new AugmentFact("x", "x", "Gold", "获得50%暴击机率。", true);
                double Ie(AugmentFact[] a) => ItemAdvisor.Score(dd.CompletedItems, ["Fighter"], [], a, false, []).First(x => x.Item.Id == 3031).Score;
                T.Check(Ie([crit]) > Ie([]), "crit augment pulls crit items");
                var ultAdc = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], true, [], "Ashe");
                T.Check(ultAdc.Take(2).Select(x => x.Item.Id).Order().SequenceEqual([2512, 3073]), "ultimate-frequency marksman: the two ultimate-haste AD items first");
                T.Check(ultAdc.All(x => x.Item.Id != 3599), "champion-exclusive item hidden from others");
                var ultMage = ItemAdvisor.Score(dd.CompletedItems, ["Mage"], [], [], true, [], "Karthus");
                T.Equal(3118, ultMage[0].Item.Id, "ultimate-frequency mage: AP ultimate-haste item first");
                T.Check(ultMage.All(x => x.Item.Id != 2512 || x.Score < 3), "AD ultimate-haste item not boosted for a mage");
                T.Check(ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], false, [], "Kalista").Any(x => x.Item.Id == 3599), "offered to its champion");
                var owned = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], false, [3031, 3006]);
                T.Check(owned.All(x => x.Item.Id != 3031 && !x.Item.Boots), "owned items and second boots excluded");
                var mages = new[] { M("Brand"), M("Lux"), M("Zyra") };
                T.Check(ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], mages, [], true, [], "Ashe").Select(x => x.Item.Id)
                    .SequenceEqual(ultAdc.Select(x => x.Item.Id)), "ultimate priority ignores the enemy composition");
            });

            await T.Case("items: ultimate build plans stay in one damage type and project the cooldown", () =>
            {
                UltimatePlan[] Plans(string key, int[]? owned = null) => UltimatePlanner.Plan(dd.CompletedItems, dd.FindChampion(key)!.Tags, owned ?? [],
                    new ChampionFact(key, null, new UltimateInfo("R", "100/80/60", null, "synthetic")));
                var ashe = Plans("Ashe");
                T.Check(ashe.Length > 1 && ashe[0].Items.Any(i => i.Id == 2512) && ashe[0].Items.Any(i => i.Id == 3073), "Ashe: both 30 ultimate-haste AD items: " + string.Join(",", ashe[0].Items.Select(i => i.Id)));
                T.Check(ashe[0].Items.Any(i => i.Id == 3158), "haste boots in the plan");
                T.Check(ashe.All(p => p.Route == "AD" && p.Items.All(i => !i.Tags.Contains("SpellDamage"))), "Ashe: no AP item in any plan");
                T.Check(Plans("Karthus").All(p => p.Route == "AP" && p.Items.All(i => !i.Tags.Contains("CriticalStrike"))), "Karthus: AP only");
                T.Check(Plans("Karthus")[0].Items.Any(i => i.Id == 3118), "Karthus: 恶念 in the top plan");
                T.Check(Plans("Teemo").Select(p => p.Route).Distinct().Count() == 2, "Teemo: both AP and AD routes shown");
                T.Check(Plans("Blitzcrank").All(p => p.Route == "坦克") && Plans("Blitzcrank")[0].Items.Any(i => i.Id == 3073), "Blitzcrank: tank route only, secondary Support adds no AP route");
                var p0 = ashe[0];
                T.Check(p0.UltimateHaste == 60 && p0.Projection!.Contains($"急速合计{p0.AbilityHaste + 60}"), p0.Projection!);
                var expected = (60 * 100.0 / (100 + p0.AbilityHaste + 60)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                T.Check(p0.Projection!.StartsWith($"3级大招冷却约{expected}秒"), "rank-3 cooldown formula");
                T.Check(Plans("Ashe", [2512]).All(p => p.Items.All(i => i.Id != 2512) && p.UltimateHaste >= 30), "owned item counted, not re-offered");
                var withAug = UltimatePlanner.Plan(dd.CompletedItems, dd.FindChampion("Ashe")!.Tags, [],
                    new ChampionFact("Ashe", null, new UltimateInfo("R", "100/80/60", null, "synthetic")), 0, 50)[0];
                var expectedAug = (60 * 100.0 / (100 + p0.AbilityHaste + 60 + 50)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                T.Check(withAug.Projection!.StartsWith($"3级大招冷却约{expectedAug}秒") && withAug.Projection.Contains("其中已选海克斯50"), withAug.Projection);
                T.Equal("3级大招每层充能约12.5秒（基础25秒，急速合计100；仅装备，不含海克斯与返还）",
                    UltimatePlanner.Project(new("R", "0.25", 3, "x", [3, 4, 5], [35, 30, 25]), 60, 40), "charge projection");
            });

            ItemContext Context(int[]? owned = null, string champion = "Ashe") => ItemAdvisor.BuildContext("16.24",
                new ChampionFact(champion, dd.FindChampion(champion)?.Name, null), dd.FindChampion(champion)!.Tags, 9, null,
                [M("Sivir")], [M("Brand"), M("Malphite")], [.. (owned ?? []).Select(dd.Item)], [],
                Preferences.Load("config/champion-preferences.json").FirstOrDefault(p => p.ChampionKey == champion), dd.CompletedItems);

            await T.Case("items: advisor end to end (fake), cache, budget, de-identified prompt", async () =>
            {
                var fake = new FakeAiProvider();
                var advisor = new ItemAdvisor(fake, 2);
                var ctx = Context([3031]);
                T.Check(ctx.Candidates.All(i => i.Id != 3031 && !i.Boots) && ctx.BootOptions!.Length == 2 && !ctx.OwnsBoots, "owned removed; boots decided separately");
                var json = ctx.ToPromptJson();
                T.Check(json.Contains("3031:无尽之刃") && !json.Contains("Brand") && json.Contains("ultimatePlans") && !json.Contains("#") && json.Length < 4000, $"prompt ({json.Length} chars)");
                T.Check(Context(null, "Sivir").ToPromptJson().Contains("布兰德(Mage)"), "enemies kept without ultimate priority");
                T.Check(json.Contains("opponents") && json.Contains("布兰德"), "ultimate priority: enemies only for tactics");
                T.Check(Context([3006]).OwnsBoots && Context([3006]).BootOptions!.Length == 0, "owned boots: no boots decision");
                var first = await advisor.RecommendAsync(ctx, default);
                T.Check(first.Ok && first.Advice!.Picks.Length == 3 && first.Advice.Picks.All(p => ctx.Candidates.Any(x => x.Id == p.Id)), first.Message);
                T.Check(first.Advice!.Boots is { } bt && ctx.BootOptions!.Any(b => b.Id == bt.Id), "boots chosen from the boots options");
                T.Check(first.Advice.Tactics is { } tac && tac.StartsWith("集火 布兰德 > "), "attack priority, carry first: " + first.Advice.Tactics);
                var again = await advisor.RecommendAsync(ctx with { Level = 12 }, default);
                T.Check(again.Cached && fake.Calls == 1, "level drift served from cache");
                await advisor.RecommendAsync(Context([3031, 3046]), default);
                var over = await advisor.RecommendAsync(Context([3031, 3046, 3071]), default);
                T.Check(!over.Ok && over.Message.Contains("上限"), "budget");
            });

            await T.Case("items: augment-linked items (quest/upgrade) verified, prioritized, forced into plans", () =>
            {
                var excerpt = CatalogTests.Excerpt();
                AugmentEntry E(string id, string desc) => new(id, 1, new() { ["zh_my"] = id }, AugmentRarity.Gold, desc, true, [], null, []);
                var cat = new AugmentCatalog(excerpt.Data with { Augments = [.. excerpt.Data.Augments,
                    E("ARAM_Upgrade_IE", "获得500金钱。拥有无尽之刃后……"), E("SYN_Quest", "任务：拥有死亡之帽和中娅沙漏。")] });
                var path = Path.Combine(Path.GetTempPath(), "lolai-links-" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(path, """
                    {"schemaVersion":1,"entries":[
                      {"id":"ARAM_Upgrade_IE","kind":"upgrade","items":[3031],"note":"强化无尽之刃"},
                      {"id":"SYN_Quest","kind":"quest","items":[3089,3157],"note":"任务"},
                      {"id":"NotInCatalog","kind":"quest","items":[3031],"note":"x"}]}
                    """);
                var warnings = new List<string>();
                var links = AugmentItems.Load(path, cat, dd.CompletedItem, warnings);
                File.Delete(path);
                T.Check(warnings.Count == 2 && warnings.Any(w => w.Contains("3157")) && warnings.Any(w => w.Contains("NotInCatalog")), string.Join("; ", warnings));
                T.Check(links.Get("SYN_Quest")!.Items.SequenceEqual([3089]), "unverified item dropped");

                ItemContext Ctx(string champion, string augment) => ItemAdvisor.BuildContext("16.24", new ChampionFact(champion, null, null),
                    dd.FindChampion(champion)!.Tags, 9, null, [], [], [], [AbilityAugments.Fact(cat, augment, null)],
                    Preferences.Load("config/champion-preferences.json").FirstOrDefault(p => p.ChampionKey == champion), dd.CompletedItems, links);
                var sivir = Ctx("Sivir", "ARAM_Upgrade_IE");
                T.Equal(3031, sivir.Candidates[0].Id, "upgraded item listed first");
                T.Check(sivir.ToPromptJson().Contains("ARAM_Upgrade_IE（强化）：无尽之刃；强化无尽之刃"), sivir.ToPromptJson());
                var ashe = Ctx("Ashe", "SYN_Quest");
                T.Check(ashe.Plans!.All(p => p.Items.Any(i => i.Id == 3089)), "quest item forced into every ultimate plan, even off-role");
                T.Equal(3089, ashe.Candidates[0].Id, "quest item first");
            });

            await T.Case("items: one-of-a-kind groups (Last Whisper, hydra quest raises the limit), boots/tactics fields", () =>
            {
                var groups = ItemGroups.Load("config/item-groups.json");
                T.Check(groups.Conflict(3036, [3071], []) is { Name: "最后耳语" } && groups.Conflict(3031, [3071], []) is null, "last whisper group");
                T.Check(groups.Conflict(6698, [3074], []) is not null && groups.Conflict(6698, [3074], ["Quest_UltraHydra"]) is null &&
                    groups.Conflict(3748, [3074, 6698, 3748], ["Quest_UltraHydra"]) is not null, "hydra: one, three with the quest");
                var scored = ItemAdvisor.Score(dd.CompletedItems, ["Marksman"], [], [], false, [3071], null, groups);
                T.Check(scored.All(x => x.Item.Id != 3033), "owned 黑色切割者 removes 致死宣告");
                var ctx = ItemAdvisor.BuildContext("16.24", new ChampionFact("Sivir", "希维尔", null), ["Marksman"], 9, null, [], [M("Brand")], [],
                    [], null, dd.CompletedItems, null, groups);
                T.Check(ctx.Candidates.Any(c => c.Id == 3033) && ctx.Candidates.Any(c => c.Id == 3071) && ctx.ToPromptJson().Contains("\"group\":\"最后耳语\""), "group shown");
                var others = ctx.Candidates.Where(c => c.Id is not (3033 or 3071)).Select(c => c.Id.ToString()).ToArray();
                var text = new JsonObject
                {
                    ["items"] = new JsonArray([.. new[] { "3033", "3071", others[0] }.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["reason"] = "r" })]),
                    ["boots"] = new JsonObject { ["id"] = "", ["reason"] = "先出输出装，第二件后补鞋" }, ["tactics"] = "先集火 布兰德",
                    ["basis"] = "b", ["insufficientData"] = false
                }.ToJsonString();
                T.Check(ItemAdvisor.TryValidate(text, ctx, ctx.ToPromptJson(), out var advice, out var err), err);
                T.Check(advice!.Picks.Length == 3 && advice.Picks.Count(p => p.Id is 3033 or 3071) == 1 && advice.Warnings.Any(w => w.Contains("互斥")),
                    "second Last Whisper item replaced: " + string.Join(",", advice.Picks.Select(p => p.Id)));
                T.Check(advice.Boots is null && advice.BootsNote!.Contains("补鞋") && advice.Tactics == "先集火 布兰德", "no-boots note and tactics kept");
            });

            await T.Case("items: local advice keeps the last picks, refills bought ones, keeps items being built first", () =>
            {
                T.Check(dd.CompletedItem(3031)!.Parts.SequenceEqual([1038]), "recipe components");
                var ctx = Context(null, "Sivir");
                var first = ItemAdvisor.RuleAdvice(ctx, null, dd.CompletedItems);
                T.Check(first.Picks.Length == 3 && first.Tactics!.StartsWith("集火 布兰德 > ") && first.Picks.All(p => p.Reason.Length > 0), "rule advice at start: " + string.Join(",", first.Picks.Select(p => p.Name)));
                var bought = Context([first.Picks[0].Id], "Sivir");
                var next = ItemAdvisor.RuleAdvice(bought, first, dd.CompletedItems);
                T.Check(next.Picks[0].Id == first.Picks[1].Id && next.Picks[1].Id == first.Picks[2].Id && next.Picks.All(p => p.Id != first.Picks[0].Id),
                    "bought pick removed, others kept in order: " + string.Join(",", next.Picks.Select(p => p.Id)));
                var prev = new ItemAdvice([new(3046, "幻影之舞", "x"), new(3031, "无尽之刃", "x"), new(3156, "x", "x")], "b", false, []);
                var building = ItemAdvisor.Building(prev.Picks.Select(p => p.Id), [1038], dd.CompletedItem);
                T.Check(building.SequenceEqual([3031]), "owned 暴风之剑: 无尽之刃 being built");
                var withParts = Context([1038], "Sivir") with { Building = building };
                T.Equal(3031, ItemAdvisor.RuleAdvice(withParts, prev, dd.CompletedItems).Picks[0].Id, "item being built first");
                var ai = new ItemAdvice([new(3046, "幻影之舞", "x"), new(3156, "x", "x"), new(3071, "x", "x")], "b", false, []);
                var kept = ItemAdvisor.KeepBuilding(ai, withParts);
                T.Check(kept.Picks.Select(p => p.Id).SequenceEqual([3031, 3046, 3156]) && kept.Picks[0].Reason.Contains("小件"), "AI answer dropping it gets it back first");
            });

            await T.Case("items: validation rejects non-candidates, duplicates, wrong count, malformed", () =>
            {
                var ctx = Context();
                var ids = ctx.Candidates.Select(x => x.Id.ToString()).ToArray();
                string R(string[] picks, bool insufficient = false) => new JsonObject
                {
                    ["items"] = new JsonArray([.. picks.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["reason"] = "理由" })]),
                    ["basis"] = "b", ["insufficientData"] = insufficient
                }.ToJsonString();
                bool Ok(string text) => ItemAdvisor.TryValidate(text, ctx, ctx.ToPromptJson(), out _, out _);
                T.Check(Ok(R([ids[0], ids[1], ids[2]])), "valid");
                T.Check(!Ok(R([ids[0], ids[1], "3999"])), "not a candidate");
                T.Check(!Ok(R([ids[0], ids[0], ids[1]])), "duplicate");
                T.Check(!Ok(R([ids[0], ids[1]])), "wrong count");
                T.Check(Ok(R([ids[0]], insufficient: true)), "fewer allowed when insufficient");
                T.Check(!Ok("{bad"), "malformed");
            });
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
