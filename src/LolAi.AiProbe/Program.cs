using System.Text;
using LolAi.Core;

// One explicit, billable OpenAI request with a SYNTHETIC offline scenario, using the same
// provider, prompt, schema and validation as the app. No game data, screenshots or retries.
Console.OutputEncoding = Encoding.UTF8;
var options = OpenAiOptions.FromEnvironment();
if (options is null)
{
    Console.Error.WriteLine("Missing OPENAI_API_KEY. Set it locally in PowerShell (see docs/AI_SETUP.md).");
    return 1;
}

var catalog = AugmentCatalog.Parse(File.ReadAllText("config/catalog-excerpts/kiwi-16.24-zh_my-excerpt.json"));
catalog.UltimateTags = UltimateTags.Load("config/augment-ultimate.json", catalog, []);
using var ddClient = SafeDownloader.CreateClient();
var ddDownloader = new SafeDownloader(ddClient);
var dataDragon = new DataDragon(ddDownloader, CatalogStore.DefaultRoot);
await dataDragon.LoadAsync(await new CatalogStore(ddDownloader, CatalogStore.DefaultRoot).GetRealmVersionAsync(CancellationToken.None), CancellationToken.None);

if (args.Contains("--items"))
{
    // One billable item request: real Data Dragon items, SYNTHETIC Ashe game (allies/enemies/items invented).
    var dd = dataDragon;
    TeamMember M(string key) => new(key, dd.FindChampion(key)?.Tags ?? []);
    var ashe = dd.FindChampion("Ashe")!;
    var itemContext = ItemAdvisor.BuildContext(catalog.Data.Patch, new ChampionFact("Ashe", ashe.Name, await dd.UltimateAsync("Ashe", CancellationToken.None)),
        ashe.Tags, 9, null, [M("Sivir"), M("Karthus")], [M("Brand"), M("Lux"), M("Malphite"), M("Zed")], [dd.Item(3006)],
        [AbilityAugments.Fact(catalog, "ARAM_StuckInHereWithMe", null)],
        Preferences.Load("config/champion-preferences.json").First(p => p.ChampionKey == "Ashe"), dd.CompletedItems);
    using var itemHttp = OpenAiResponsesProvider.CreateClient();
    var advisor = new ItemAdvisor(new OpenAiResponsesProvider(itemHttp, options));
    Console.WriteLine($"Items | {options.Model} | {itemContext.Candidates.Length} candidates | input {itemContext.ToPromptJson().Length} chars | synthetic game");
    var items = await advisor.RecommendAsync(itemContext, CancellationToken.None);
    Console.WriteLine($"{(items.Ok ? "OK" : "FAILED")}: {items.Message} | usage input {items.Usage.InputTokens}, output {items.Usage.OutputTokens} (reasoning {items.Usage.ReasoningTokens})");
    foreach (var pick in items.Advice?.Picks ?? []) Console.WriteLine($"- {pick.Name} ({pick.Id}): {pick.Reason}");
    if (items.Advice is { } adv) Console.WriteLine("Basis: " + adv.Basis + string.Concat(adv.Warnings.Select(w => "\nWARN: " + w)));
    return items.Ok ? 0 : 1;
}
var session = new AugmentSession(catalog.Version, "Ashe", true);
session.ConfirmManual(1, "ARAM_escAPADe");
session.ObserveOptions(2, ["ARAM_UltimateRevolution", "ARAM_StuckInHereWithMe", "ARAM_CelestialBody"]);
var preference = Preferences.Load("config/champion-preferences.json").First(p => p.ChampionKey == "Ashe");
var context = AnalysisContext.Build(catalog, session.Snapshot(),
    new("Ashe", "艾希", await dataDragon.UltimateAsync("Ashe", CancellationToken.None), await dataDragon.AbilitiesAsync("Ashe", CancellationToken.None)),
    7, [], ["Brand", "Zed"], [], preference, "合成测试场景，非真实对局");

using var http = OpenAiResponsesProvider.CreateClient();
var analyzer = new AugmentAnalyzer(new OpenAiResponsesProvider(http, options), AnalyzerOptions.FromEnvironment());
Console.WriteLine($"Model {options.Model} | reasoning {options.ReasoningEffort ?? "(not sent)"} | input {context.ToPromptJson().Length} chars | synthetic offline test");
var outcome = await analyzer.AnalyzeAsync(context, CancellationToken.None);
var u = outcome.Usage;
Console.WriteLine($"{outcome.Status}: {outcome.Message}");
Console.WriteLine($"Usage: input {u.InputTokens} (cached {u.CachedInputTokens}), output {u.OutputTokens} (reasoning {u.ReasoningTokens})");
if (AiPricing.FromEnvironment() is { } pricing) Console.WriteLine($"Estimated cost (configured prices): ${pricing.Estimate(u):0.00000}");
if (outcome.Result is not { } r) return 1;
foreach (var o in r.Options)
    Console.WriteLine($"- {catalog.DisplayName(o.Id)}: 优势 {o.Strengths} | 取舍 {o.Tradeoffs} | 协同 {o.Synergies} | 不确定 {o.Uncertainty}");
Console.WriteLine(r.Ranking.Length > 0 ? "Ranking: " + string.Join(" > ", r.Ranking.Select(catalog.DisplayName)) + " | " + r.RankingBasis : "No ranking (insufficient data).");
foreach (var w in r.Warnings) Console.WriteLine("WARN: " + w);
return 0;
