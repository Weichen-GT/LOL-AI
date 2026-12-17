using System.IO;
using System.Net.Http;
using System.Net;
using System.Text.Json;
using LolAi.Core;

namespace LolAi.Tests;

internal static class CatalogTests
{
    public const string ExcerptPath = "config/catalog-excerpts/kiwi-16.24-zh_my-excerpt.json";
    public static AugmentCatalog Excerpt() => AugmentCatalog.Parse(File.ReadAllText(ExcerptPath));

    // Synthetic CommunityDragon-shaped data. IDs are explicitly synthetic (SYN_*).
    public static readonly string Bin = """
    {
      "Maps/ModeSpecificData/Augments/SYN_Alpha": {"AugmentNameId":"SYN_Alpha","NameTra":"Kiwi_SYN_Alpha_Name","DescriptionTra":"SYN_Alpha_Tooltip",
        "RootSpell":"Maps/ModeSpecificData/Augments/SYN_Alpha/Spell","AugmentLargeIconPath":"assets/ux/kiwi/augments/icons/syn_alpha_large.tex",
        "AugmentPlatformId":9001,"rarity":2,"__type":"AugmentData"},
      "Maps/ModeSpecificData/Augments/SYN_Alpha/Spell": {"mSpell":{"DataValues":[
        {"name":"Duration","values":[3.0,3.0,3.0]},{"name":"Ratio","values":[0.25,0.25]},{"name":"Scaling","values":[1.0,2.0]}]}},
      "Maps/ModeSpecificData/Augments/SYN_Beta": {"AugmentNameId":"SYN_Beta","NameTra":"Kiwi_SYN_Beta_Name","DescriptionTra":"Missing_Key",
        "AugmentPlatformId":9002,"__type":"AugmentData"},
      "Maps/ModeSpecificData/Augments/SYN_Gamma": {"AugmentNameId":"SYN_Gamma","NameTra":"Kiwi_SYN_Gamma_Name","DescriptionTra":"SYN_Gamma_Tooltip",
        "AugmentPlatformId":9003,"rarity":1,"__type":"AugmentData"},
      "Maps/ModeSpecificData/Augments/SYN_Unlisted": {"AugmentNameId":"SYN_Unlisted","NameTra":"Kiwi_SYN_Gamma_Name","AugmentPlatformId":9004,"__type":"AugmentData"}
    }
    """;

    public static readonly string Strings = """
    {"entries":{
      "kiwi_syn_alpha_name":"合成甲","syn_alpha_tooltip":"持续@Duration@秒，<status>提升</status>@Ratio*100@%。<br>额外@Scaling@层，{{Spellname}}强化。%i:scaleAD%",
      "kiwi_syn_beta_name":"合成乙","kiwi_syn_gamma_name":"合成丙","syn_gamma_tooltip":"获得移动速度。"},"version":1}
    """;

    public static string ClientList(string alpha, string beta) => $$"""
    [{"id":9001,"nameTRA":"{{alpha}}","rarity":"kPrismatic","augmentDisplayTags":["kDamage"]},
     {"id":9002,"nameTRA":"{{beta}}","rarity":"kSilver","augmentDisplayTags":[]},
     {"id":9003,"nameTRA":"合成丙","rarity":"kGold","augmentDisplayTags":["kSpeed"]}]
    """;

    public static readonly string Lists = """
    [{"modeName":"CHERRY","augmentList":[]},{"modeName":"KIWI","augmentList":[
      "Maps/ModeSpecificData/Augments/SYN_Alpha","Maps/ModeSpecificData/Augments/SYN_Beta","Maps/ModeSpecificData/Augments/SYN_Gamma",
      "Maps/ModeSpecificData/Augments/SYN_NotInBin"]}]
    """;

    static AugmentCatalogData BuildSynthetic()
    {
        using var bin = JsonDocument.Parse(Bin);
        using var zhMy = JsonDocument.Parse(ClientList("合成甲", "合成乙"));
        using var zhCn = JsonDocument.Parse(ClientList("综合甲", "合成甲"));
        var strings = JsonDocument.Parse(Strings).RootElement.GetProperty("entries").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        var lists = JsonDocument.Parse(Lists).RootElement[1].GetProperty("augmentList").EnumerateArray().Select(x => x.GetString()!).ToArray();
        return CatalogBuilder.Build(new("16.24", "16.24.1+synthetic", "kiwi", "zh_my", "synthetic", bin.RootElement, lists, strings,
            new Dictionary<string, JsonElement> { ["zh_my"] = zhMy.RootElement.Clone(), ["zh_cn"] = zhCn.RootElement.Clone() }));
    }

    public static async Task Run()
    {
        await T.Case("catalog: excerpt loads with verified 16.24 zh_MY fixture titles", () =>
        {
            var c = Excerpt();
            T.Equal("16.24/kiwi/zh_my", c.Version, "version");
            T.Check(!c.Data.Synthetic && c.Data.Source.Contains("raw.communitydragon.org/16.24/"), "pinned source");
            T.Equal("ARAM_UltimateUnstoppable", c.Match("终极无阻").Single?.Id, "card 1");
            T.Equal("ARAM_escAPADe", c.Match("赴险如夷").Single?.Id, "card 2");
            T.Check(c.Get("ARAM_UltimateUnstoppable")!.Description.Contains("3秒"), "Mayhem value 3s (Arena table says 2s)");
            T.Equal(AugmentCatalog.SchemaVersion, c.Data.SchemaVersion, "excerpt built with current builder");
            T.Check(c.Get("TitansPulse")!.Description.Contains("11级起3") && c.Get("TitansPulse")!.UnresolvedValues.Length == 0, "level breakpoints resolved");
        });

        await T.Case("catalog: strict normalized matching, aliases, ambiguity, near and unknown", () =>
        {
            var c = Excerpt();
            T.Equal(TitleMatchKind.Exact, c.Match(" 终 极 无 阻 ").Kind, "spacing");
            T.Equal(TitleMatchKind.Exact, c.Match("终极无阻。").Kind, "punctuation");
            var alias = c.Match("终极不可阻挡");
            T.Check(alias.Kind == TitleMatchKind.Alias && alias.Locale == "zh_cn" && alias.IsConfident, "zh_CN alias");
            T.Equal(TitleMatchKind.Alias, c.Match("Ultimate Unstoppable").Kind, "en_US alias");
            var dup = c.Match("坚定不移");
            T.Check(dup.Kind == TitleMatchKind.Ambiguous && dup.Candidates.Length == 2 && !dup.IsConfident && dup.Single is null, "duplicate title");
            var near = c.Match("终极无租");
            T.Check(near.Kind == TitleMatchKind.Near && !near.IsConfident, "one substitution is near, not exact");
            T.Check(c.Match("赴险如夷外").Kind != TitleMatchKind.Exact, "extra character is not exact");
            T.Equal(TitleMatchKind.Unknown, c.Match("你好世界").Kind, "unknown");
            T.Equal(TitleMatchKind.Unknown, c.Match("无阻").Kind, "short fragments never near-match");
            T.Check(c.Search("终极").Count() >= 2 && c.Search("escapade").Single().Id == "ARAM_escAPADe", "manual search");
        });

        await T.Case("catalog builder: mode values, unresolved placeholders, missing text, list filter", () =>
        {
            var data = BuildSynthetic();
            T.Equal(3, data.Augments.Length, "listed augments only");
            var alpha = data.Augments.Single(a => a.Id == "SYN_Alpha");
            T.Equal("持续3秒，提升25%。\n额外?层，某技能强化。", alpha.Description, "resolved description");
            T.Check(alpha.UnresolvedValues.SequenceEqual(["Scaling"]), "level-indexed value stays unresolved; spell name is a label");
            T.Equal(AugmentRarity.Prismatic, alpha.Rarity, "rarity");
            T.Equal("assets/ux/kiwi/augments/icons/syn_alpha_large.png", alpha.IconPath, "icon");
            T.Equal("综合甲", alpha.Names["zh_cn"], "alias locale name");
            var beta = data.Augments.Single(a => a.Id == "SYN_Beta");
            T.Check(!beta.EffectKnown && beta.Description == "", "missing description marked unknown");
            T.Check(data.Notes.Any(n => n.Contains("1 listed")), "missing bin entry noted");
            var catalog = new AugmentCatalog(data);
            // zh_CN name of Beta equals zh_MY name of Alpha: primary locale wins, no cross-locale confusion.
            T.Equal("SYN_Alpha", catalog.Match("合成甲").Single?.Id, "primary first");
            var roundTrip = AugmentCatalog.Parse(catalog.Serialize());
            T.Equal(catalog.Version, roundTrip.Version, "round trip");
        });

        await T.Case("catalog builder: spell calculations, hashed names, multipliers, keywords", () =>
        {
            var values = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Trigger"] = [0.5, 0.5], ["ArmorRatio"] = [2.2], ["Varies"] = [1, 2]
            };
            JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
            var calcs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["Amp"] = J("""{"mFormulaParts":[{"mNumber":0.3,"__type":"NumberCalculationPart"}],"mDisplayAsPercent":true}"""),
                [CatalogBuilder.BinHash("HiddenName")] = J("""{"mFormulaParts":[{"mNumber":8,"__type":"NumberCalculationPart"}]}"""),
                ["Threshold"] = J("""{"mMultiplier":{"mNumber":100,"__type":"NumberCalculationPart"},"mFormulaParts":[{"mDataValue":"Trigger","__type":"NamedDataValueCalculationPart"}]}"""),
                ["Hit"] = J("""{"mFormulaParts":[{"mStat":1,"mStatFormula":2,"mDataValue":"ArmorRatio","__type":"StatByNamedDataValueCalculationPart"},{"mStartValue":25,"mEndValue":125,"__type":"ByCharLevelInterpolationCalculationPart"}]}"""),
                ["Steps"] = J("""{"mFormulaParts":[{"mLevel1Value":2,"mBreakpoints":[{"mLevel":11,"mAdditionalBonusAtThisLevel":1}],"__type":"ByCharLevelBreakpointsCalculationPart"}]}"""),
                ["Range"] = J("""{"mFormulaParts":[{"mNumber":75,"__type":"NumberCalculationPart"}],"mRangedMultiplier":{"mNumber":0.667,"__type":"NumberCalculationPart"}}"""),
                ["Weird"] = J("""{"mFormulaParts":[{"__type":"{2b25a73a}"}]}""")
            };
            var strings = new Dictionary<string, string> { ["item_keyword_onhit"] = "%i:OnHit% <OnHit>命中</OnHit>" };
            var unresolved = new List<string>();
            var text = CatalogBuilder.Resolve("@Amp@|@HiddenName@|@Threshold@%|@Hit@|@Steps@|@Range@|@Weird@|@Varies@|{{ Item_Keyword_OnHit }}",
                values, unresolved, calcs, strings);
            T.Equal("30%|8|50%|220%额外物理防御 + 25–125（随等级）|2，11级起3|75（远程 50）|?|?|命中", text, "evaluated");
            T.Check(unresolved.SequenceEqual(["Weird", "Varies"]), "unknown shapes stay unresolved: " + string.Join(",", unresolved));
            T.Equal("{2a606923}", CatalogBuilder.BinHash("MissileDamagePercent"), "CommunityDragon FNV-1a name hash");
        });

        await T.Case("catalog: duplicate IDs and bad schema rejected", () =>
        {
            var data = BuildSynthetic();
            T.Throws<InvalidDataException>(() => new AugmentCatalog(data with { Augments = [data.Augments[0], data.Augments[0]] }), "dup id");
            T.Throws<InvalidDataException>(() => new AugmentCatalog(data with { SchemaVersion = 99 }), "schema");
        });

        await T.Case("downloader: host, scheme, path and query allowlist", () =>
        {
            T.Check(SafeDownloader.IsAllowed(new("https://raw.communitydragon.org/16.24/game/maps/modespecificdata/kiwi.bin.json")), "kiwi bin");
            T.Check(SafeDownloader.IsAllowed(new("https://ddragon.leagueoflegends.com/cdn/16.24.1/data/zh_MY/champion/Teemo.json")), "champion detail");
            T.Check(!SafeDownloader.IsAllowed(new("http://raw.communitydragon.org/16.24/content-metadata.json")), "http");
            T.Check(!SafeDownloader.IsAllowed(new("https://raw.communitydragon.org/latest/content-metadata.json")), "latest never used");
            T.Check(!SafeDownloader.IsAllowed(new("https://evil.example/16.24/content-metadata.json")), "host");
            T.Check(!SafeDownloader.IsAllowed(new("https://raw.communitydragon.org/16.24/content-metadata.json?x=1")), "query");
            T.Check(!SafeDownloader.IsAllowed(new("https://raw.communitydragon.org/16.24/../secret.json")), "traversal");
        });

        await T.Case("downloader: size bound, redirects and non-200 rejected", async () =>
        {
            var uri = new Uri("https://raw.communitydragon.org/16.24/content-metadata.json");
            var big = new SafeDownloader(new HttpClient(new FakeHttp((_, _) => Task.FromResult(FakeHttp.Json(new string('x', 5000))))));
            await T.Throws<InvalidDataException>(() => big.GetBytesAsync(uri, 1000, default), "oversize");
            var redirect = new SafeDownloader(new HttpClient(new FakeHttp((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://evil.example/") } }))));
            await T.Throws<HttpRequestException>(() => redirect.GetBytesAsync(uri, 1000, default), "redirect");
            await T.Throws<InvalidOperationException>(() => big.GetBytesAsync(new("https://evil.example/x.json"), 1000, default), "blocked before request");
        });

        await T.Case("catalog store: build, atomic cache, offline fallback, no cross-patch substitution", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "lolai-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                var online = true;
                var content = "16.24.1+synthetic";
                var http = new FakeHttp((req, _) =>
                {
                    if (!online) throw new HttpRequestException("offline");
                    var p = req.RequestUri!.AbsolutePath;
                    string body = p switch
                    {
                        "/realms/na.json" => """{"v":"16.24.1"}""",
                        "/16.24/content-metadata.json" => $$"""{"version":"{{content}}"}""",
                        "/16.24/game/maps/modespecificdata/kiwi.bin.json" => Bin,
                        "/16.24/plugins/rcp-be-lol-game-data/global/default/v1/augment-lists.json" => Lists,
                        "/16.24/game/zh_my/data/menu/en_us/lol.stringtable.json" => Strings,
                        "/16.24/plugins/rcp-be-lol-game-data/global/zh_my/v1/cherry-augments.json" => ClientList("合成甲", "合成乙"),
                        "/16.24/plugins/rcp-be-lol-game-data/global/zh_cn/v1/cherry-augments.json" => ClientList("综合甲", "综合乙"),
                        "/16.24/plugins/rcp-be-lol-game-data/global/default/v1/cherry-augments.json" => ClientList("Alpha", "Beta"),
                        _ => throw new HttpRequestException("unexpected " + p)
                    };
                    return Task.FromResult(FakeHttp.Json(body));
                });
                var store = new CatalogStore(new SafeDownloader(new HttpClient(http)), root);
                var first = await store.LoadAsync(true, null, default);
                T.Check(!first.FromCache && first.Catalog.Augments.Count == 3 && first.RealmVersion == "16.24.1", "built");
                T.Check(File.Exists(store.CatalogPath("16.24")) && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(), "atomic write");
                var calls = http.Requests.Count;
                var second = await store.LoadAsync(true, null, default);
                T.Check(second.FromCache && http.Requests.Count == calls + 1, "cache hit needs only realm check");
                online = false;
                var offline = await store.LoadAsync(true, null, default);
                T.Check(offline.FromCache && offline.Warnings.Any(w => w.Contains("缓存")), "offline fallback warns");
                T.Equal("Alpha", offline.Catalog.Get("SYN_Alpha")!.Names["en_us"], "en_us alias");
                online = true;
                content = "16.25.1+synthetic";
                await T.Throws<InvalidDataException>(() => store.BuildAsync("16.24", null, default), "content version mismatch rejected");
                var empty = new CatalogStore(new SafeDownloader(new HttpClient(new FakeHttp((_, _) => throw new HttpRequestException("offline")))),
                    Path.Combine(root, "empty"));
                await T.Throws<InvalidOperationException>(() => empty.LoadAsync(true, null, default), "no cache and offline");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });

        await T.Case("catalog: patch mapping is strict", () =>
        {
            T.Equal("16.24", CatalogStore.PatchOf("16.24.1"), "patch");
            T.Throws<InvalidDataException>(() => CatalogStore.PatchOf("latest"), "latest");
        });
    }
}
