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
