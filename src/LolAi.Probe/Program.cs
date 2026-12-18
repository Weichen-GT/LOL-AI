using LolAi.Core;

if (args.Contains("--self-test"))
{
    var json = """
    {"activePlayer":{"riotId":"Demo#NA1","currentGold":1234},"gameData":{"gameMode":"ARAM","gameTime":42},
    "allPlayers":[{"riotIdGameName":"Demo","riotIdTagLine":"NA1","championName":"Wukong","team":"ORDER","items":[{"itemID":3071}]},
    {"riotId":"Opponent#NA1","championName":"Brand","team":"CHAOS","items":[]}]}
    """;
    var session = GameSession.Parse(json);
    if (session.Self?.Champion != "Wukong" || session.Self.ItemIds.Single() != 3071 ||
        session.Enemies.Single().Champion != "Brand" || session.Gold != 1234 || session.Mode != "ARAM")
        throw new Exception("Game session test failed.");
    var mayhem = GameSession.Parse("""
    {"activePlayer":{"riotId":"Synthetic#NA1","currentGold":1413},"gameData":{"gameMode":"KIWI","gameTime":344},
    "allPlayers":[{"riotId":"SyntheticOpponent#NA1","championName":"汎","rawChampionName":"game_character_displayname_Vayne","team":"ORDER","items":[{"itemID":3153}]},
    {"riotId":"Synthetic#NA1","championName":"希维尔","rawChampionName":"game_character_displayname_Sivir","team":"CHAOS","items":[{"itemID":6676},{"itemID":220013}]}]}
    """);
    if (!mayhem.IsMayhem || session.IsMayhem || mayhem.Self?.Champion != "希维尔" ||
        mayhem.Enemies.Single().RawChampion != "game_character_displayname_Vayne" ||
        !mayhem.Self.ItemIds.Contains(220013))
        throw new Exception("Mayhem localization or mode test failed.");
    Console.WriteLine("PASS: session parsing, identity, items, teams, gold, KIWI mode and localized names");
    AugmentSessionTests.Run();
    return 0;
}

if (args.Length >= 1 && args[0] == "--catalog")
{
    // Builds (or loads cached) the patch-pinned Mayhem catalog under LocalAppData/LolAi.
    // Optional: --excerpt <out.json> <id>... writes a small verified excerpt for offline tests.
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = SafeDownloader.CreateClient();
    var store = new CatalogStore(new SafeDownloader(http), CatalogStore.DefaultRoot);
    var load = await store.LoadAsync(true, new Progress<string>(Console.WriteLine), CancellationToken.None);
    var c = load.Catalog;
    foreach (var w in load.Warnings) Console.WriteLine("WARN: " + w);
    Console.WriteLine($"Catalog {c.Version} | content {c.Data.ContentVersion} | realm {load.RealmVersion} | {c.Augments.Count} augments | cached={load.FromCache}");
    Console.WriteLine($"Effects known: {c.Augments.Count(a => a.EffectKnown)}; fully resolved: {c.Augments.Count(a => a.EffectKnown && a.UnresolvedValues.Length == 0)}");
    foreach (var n in c.Data.Notes) Console.WriteLine("NOTE: " + n);
    var dupes = c.Augments.GroupBy(a => TextNormalizer.Title(a.Name(c.Data.PrimaryLocale))).Where(g => g.Count() > 1);
    foreach (var g in dupes) Console.WriteLine($"Duplicate title {g.First().Name(c.Data.PrimaryLocale)}: {string.Join(", ", g.Select(a => a.Id))}");
    // Ultimate classification checked against this catalog: unknown IDs and numbers absent from the text.
    var tagWarnings = new List<string>();
    c.UltimateTags = UltimateTags.Load("config/augment-ultimate.json", c, tagWarnings);
    foreach (var w in tagWarnings) Console.WriteLine("WARN: " + w);
    var axisWarnings = new List<string>();
    c.Axes = AugmentAxes.Load("config/augment-axes.json", c, axisWarnings);
    foreach (var w in axisWarnings) Console.WriteLine("WARN: " + w);
    Console.WriteLine($"Build axes: {c.Axes.Count}/{c.Augments.Count} augments classified");
    var abilityAugments = c.Augments.Count(AbilityAugments.NeedsSlot);
    Console.WriteLine($"Ultimate tags: {c.UltimateTags.Entries.Count} entries kept; {c.UltimateTags.Entries.Count(e => e.UltimateHaste is not null || e.AbilityHaste is not null)} with verified haste; " +
        $"{abilityAugments} ability augments (某技能), {AbilityAugments.FixedSlotCount} with a fixed slot");
    foreach (var g in c.Augments.Select(a => (a, t: c.UltimateTags.Evaluate(a, null))).Where(x => x.t is not null).GroupBy(x => x.t!.Rank).OrderBy(g => g.Key))
        Console.WriteLine($"  rank {g.Key}: {string.Join("、", g.Select(x => x.a.Name(c.Data.PrimaryLocale)))}");
    if (args.Length >= 3 && args[1] == "--excerpt")
    {
        var ids = args[3..];
        var picked = ids.Select(id => c.Get(id) ?? throw new ArgumentException($"Unknown ID {id}")).ToArray();
        var excerpt = new AugmentCatalog(c.Data with
        {
            Notes = [.. c.Data.Notes, $"Excerpt of {picked.Length} entries for offline regression tests; not a complete catalog."],
            Augments = picked
        });
        File.WriteAllText(args[2], excerpt.Serialize() + Environment.NewLine);
        Console.WriteLine($"Wrote excerpt with {picked.Length} entries to {args[2]}");
    }
    return 0;
}

if (args.Length >= 2 && args[0] == "--ult-combos")
{
    // Every combination of up to --size modeled augments, simulated with the best ranks / held-back abilities.
    // Item haste, AP and bonus attack speed default to the champion's best ultimate item plan (Data Dragon stats).
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = SafeDownloader.CreateClient();
    var downloader = new SafeDownloader(http);
    var realm = await new CatalogStore(downloader, CatalogStore.DefaultRoot).GetRealmVersionAsync(CancellationToken.None);
    var dd = new DataDragon(downloader, CatalogStore.DefaultRoot);
    await dd.LoadAsync(realm, CancellationToken.None);
    var champ = dd.FindChampion(args[1]) ?? throw new ArgumentException("unknown champion");
    string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    var fact = new ChampionFact(champ.Key, champ.Name, await dd.UltimateAsync(champ.Key, CancellationToken.None));
    var route = Opt("--route");
    var plans = UltimatePlanner.Plan(dd.CompletedItems, champ.Tags, [], fact);
    var plan = plans.FirstOrDefault(p => route is null || p.Route == route) ?? plans[0];
    double Sum(string pattern) => plan.Items.Sum(i => System.Text.RegularExpressions.Regex.Matches(i.Stats, pattern)
        .Sum(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
    var ap = Opt("--ap") is { } apText ? double.Parse(apText) : Sum(@"(\d+)\s*魔法攻击");
    var bonusAs = Opt("--as") is { } asText ? double.Parse(asText) : Sum(@"(\d+)%\s*攻击速度");
    var input = new ComboInput(Opt("--ah") is { } a ? double.Parse(a) : plan.AbilityHaste, Opt("--uh") is { } u ? double.Parse(u) : plan.UltimateHaste,
        ap, bonusAs, Opt("--aps") is { } aps ? double.Parse(aps) : Math.Round(0.65 * (1 + bonusAs / 100), 2));
    var pool = Opt("--pool") == "cd" ? RefundPool.CooldownAbilitiesOnly : RefundPool.OnCooldownOnly;
    var spells = await dd.SpellTimingsAsync(champ.Key, CancellationToken.None);
    Console.WriteLine($"{champ.Key} | route {plan.Route}: {string.Join(" + ", plan.Items.Select(i => i.Name))}");
    Console.WriteLine($"  items: AH {input.ItemAbilityHaste} UH {input.ItemUltimateHaste} AP {input.AbilityPower} bonus AS {input.BonusAttackSpeedPercent}% attacks/s {input.AttacksPerSecond} | refund pool {pool}");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var results = UltimateCombos.Search(spells, input, int.Parse(Opt("--size") ?? "3"), pool,
        usable: m => m.Id != "Overloaded" || args.Contains("--overloaded"));
    string Ranks(int[] r) => string.Join(" ", spells.Select((sp, i) => $"{sp.Slot}{r[i]}"));
    var baseline = results.First(r => r.Augments.Length == 0);
    Console.WriteLine($"  {results.Length} combinations in {watch.Elapsed.TotalSeconds:0}s; no augments: R every {baseline.Plan.Result.MeanInterval:0.0}s");
    foreach (var r in results.Take(int.Parse(Opt("--top") ?? "12")))
        Console.WriteLine($"  {r.Plan.Result.MeanInterval,6:0.0}s  {r.Names}  | AH {r.AbilityHaste:0} UH {r.UltimateHaste:0} | {Ranks(r.Plan.Ranks)} cast {string.Join("+", r.Plan.Cast)}");
    Console.WriteLine("  best single augments:");
    foreach (var r in results.Where(r => r.Augments.Length == 1).Take(5))
        Console.WriteLine($"  {r.Plan.Result.MeanInterval,6:0.0}s  {r.Names}");
    return 0;
}

if (args.Length >= 2 && args[0] == "--ult-sim")
{
    // Ultimate-frequency simulation on real 16.24 spell data. Options: --ah N, --uh N,
    // --aug archmage,revolution,awakening,overloaded,punch, --aps N (attacks/s for punch), --pool all
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = SafeDownloader.CreateClient();
    var downloader = new SafeDownloader(http);
    var realm = await new CatalogStore(downloader, CatalogStore.DefaultRoot).GetRealmVersionAsync(CancellationToken.None);
    var dd = new DataDragon(downloader, CatalogStore.DefaultRoot);
    await dd.LoadAsync(realm, CancellationToken.None);
    var champ = dd.FindChampion(args[1]) ?? throw new ArgumentException("unknown champion");
    string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    double ah = double.Parse(Opt("--ah") ?? "0"), uh = double.Parse(Opt("--uh") ?? "0");
    var set = (Opt("--aug") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    var aug = new SimAugments(set.Contains("archmage"), set.Contains("revolution"), set.Contains("awakening"), set.Contains("overloaded"),
        set.Contains("punch"), double.Parse(Opt("--aps") ?? "0"));
    var pool = Opt("--pool") switch { "all" => RefundPool.AllLearnedAbilities, "oncd" => RefundPool.OnCooldownOnly, _ => RefundPool.CooldownAbilitiesOnly };
    IReadOnlySet<string>? castSlots = Opt("--cast") is { } cs ? cs.Split(',').ToHashSet() : null;
    var spells = await dd.SpellTimingsAsync(champ.Key, CancellationToken.None);
    foreach (var sp in spells)
        Console.WriteLine($"  {sp.Slot}: base by rank {string.Join("/", Enumerable.Range(1, sp.MaxRank).Select(k => sp.Base(k)))}" + (sp.MaxAmmo is null ? "" : $" (charges {string.Join("/", Enumerable.Range(1, sp.MaxRank).Select(sp.Charges))})"));
    Console.WriteLine($"{champ.Key} | AH {ah} UH {uh} | {string.Join(",", set)} | pool {pool}");
    string Ranks(int[] r) => string.Join(" ", spells.Select((sp, i) => $"{sp.Slot}{r[i]}"));
    var maxed = spells.Select(sp => sp.Slot == "R" ? 3 : 5).ToArray();
    var m = UltimateSimulator.Run(spells, maxed, ah, uh, aug, pool);
    Console.WriteLine($"  all maxed ({Ranks(maxed)}): {m.UltimatesPerMinute:0.0} R/min, every {m.MeanInterval:0.0}s");
    foreach (var spec in (Opt("--ranks") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        var rk = spec.Split(',').Select(int.Parse).ToArray();
        var res = UltimateSimulator.Run(spells, rk, ah, uh, aug, pool, cast: castSlots);
        Console.WriteLine($"  given {Ranks(rk)}{(castSlots is null ? "" : " casting " + string.Join("+", castSlots))}: {res.UltimatesPerMinute:0.0} R/min, every {res.MeanInterval:0.0}s");
    }
    if (Opt("--ranks") is null)
    {
        var plans = UltimateSimulator.BestPlans(spells, ah, uh, aug, pool);
        foreach (var p in plans.Take(3))
            Console.WriteLine($"  best {Ranks(p.Ranks)} casting {string.Join("+", p.Cast)}: {p.Result.UltimatesPerMinute:0.0} R/min, every {p.Result.MeanInterval:0.0}s");
        var top = plans[0];
        var topCast = top.Cast.ToHashSet();
        Console.WriteLine("  ability haste sweep (best plan): " + string.Join("  ", new[] { 0, 50, 100, 150, 200, 233, 300, 400 }
            .Select(h => $"{h}:{UltimateSimulator.Run(spells, top.Ranks, h, uh, aug, pool, cast: topCast).MeanInterval:0.0}s")));
    }
    return 0;
}

if (args.Length == 2 && args[0] == "--items")
{
    // Rule-based item pre-selection for a champion (no AI call), using real Data Dragon items.
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = SafeDownloader.CreateClient();
    var downloader = new SafeDownloader(http);
    var realm = await new CatalogStore(downloader, CatalogStore.DefaultRoot).GetRealmVersionAsync(CancellationToken.None);
    var dd = new DataDragon(downloader, CatalogStore.DefaultRoot);
    await dd.LoadAsync(realm, CancellationToken.None);
    var champ = dd.FindChampion(args[1]) ?? throw new ArgumentException("unknown champion");
    var catalogForLinks = (await new CatalogStore(downloader, CatalogStore.DefaultRoot).LoadAsync(true, null, CancellationToken.None)).Catalog;
    var linkWarnings = new List<string>();
    dd.AugmentItems = AugmentItems.Load("config/augment-items.json", catalogForLinks, dd.CompletedItem, linkWarnings);
    foreach (var w in linkWarnings) Console.WriteLine("WARN: " + w);
    Console.WriteLine($"Augment item links: {dd.AugmentItems.Links.Count} kept");
    var pref = Preferences.Load("config/champion-preferences.json").FirstOrDefault(p => p.ChampionKey == champ.Key);
    var scored = ItemAdvisor.Score(dd.CompletedItems, champ.Tags, [], [], pref?.PreferredPlaystyle.StartsWith("ultimate") == true, [], champ.Key);
    Console.WriteLine($"{realm} {champ.Key} ({string.Join("/", champ.Tags)}) preference={pref?.PreferredPlaystyle ?? "none"}");
    foreach (var (item, score, why) in scored.Take(8))
        Console.WriteLine($"  {score,5:0.0}  {item.Name} ({item.Id})  [{string.Join(",", why)}]{(item.Ultimate is null ? "" : "  ult: " + item.Ultimate)}");
    var kitFact = new ChampionFact(champ.Key, champ.Name, null, await dd.AbilitiesAsync(champ.Key, CancellationToken.None));
    foreach (var line in kitFact.KitLines() ?? []) Console.WriteLine("  kit: " + line);
    Console.WriteLine($"  kit prompt size: {string.Concat(kitFact.KitLines() ?? []).Length} chars");
    if (Preferences.UltimatePriority(pref))
    {
        var fact = new ChampionFact(champ.Key, champ.Name, await dd.UltimateAsync(champ.Key, CancellationToken.None));
        foreach (var plan in UltimatePlanner.Plan(dd.CompletedItems, champ.Tags, [], fact))
            Console.WriteLine($"  plan [{plan.Route}]: {string.Join(" + ", plan.Items.Select(i => i.Name))} | AH {plan.AbilityHaste} UH {plan.UltimateHaste} | {plan.Projection}" +
                (plan.Passives.Length == 0 ? "" : " | " + string.Join("；", plan.Passives)));
    }
    return 0;
}

if (args.Length == 2 && args[0] == "--ultimate")
{
    // Prints the verified ultimate facts (Data Dragon + CommunityDragon charges) for a champion key.
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = SafeDownloader.CreateClient();
    var downloader = new SafeDownloader(http);
    var realm = await new CatalogStore(downloader, CatalogStore.DefaultRoot).GetRealmVersionAsync(CancellationToken.None);
    var dd = new DataDragon(downloader, CatalogStore.DefaultRoot);
    await dd.LoadAsync(realm, CancellationToken.None);
    var u = await dd.UltimateAsync(args[1], CancellationToken.None);
    Console.WriteLine(u is null ? "unknown champion" : $"{realm} {args[1]} R={u.Name} cooldown={u.Cooldown} maxCharges={u.MaxCharges} " +
        $"chargesByRank={string.Join("/", u.ChargesByRank ?? [])} rechargeByRank={string.Join("/", u.RechargeByRank ?? [])}");
    return 0;
}

var diagnostic = args.Contains("--local-diagnostic");
try
{
    var pin = Environment.GetEnvironmentVariable("LOLAI_RIOT_CERT_SHA256");
    if (diagnostic && string.IsNullOrWhiteSpace(pin))
        Console.Error.WriteLine("Diagnostic only: TLS peer identity is not verified for the fixed local Riot endpoint.");
    using var client = new LiveClient(pin, diagnostic);
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var session = await client.ReadAsync(ct.Token);
    Console.WriteLine($"{session.Mode}{(session.IsMayhem ? " (Mayhem)" : "")} | {session.GameTime:F0}s | gold {session.Gold:F0}");
    foreach (var p in session.Players)
        Console.WriteLine($"{p.Team} | {p.Champion} | {string.Join(",", p.ItemIds)}{(p.IsSelf ? " | self" : "")}");
    if (session.Self is null) Console.WriteLine("Self identity could not be matched; check API schema.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"Probe unavailable: {e.GetBaseException().Message}");
    Console.Error.WriteLine("Start Practice Tool. For self-signed TLS diagnostics only, run with --local-diagnostic.");
    return 1;
}
