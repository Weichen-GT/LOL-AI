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
