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
    Console.WriteLine("PASS: session parsing, identity, items, teams, gold");
    return 0;
}

try
{
    using var client = new LiveClient(Environment.GetEnvironmentVariable("LOLAI_RIOT_CERT_SHA256"));
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var session = await client.ReadAsync(ct.Token);
    Console.WriteLine($"{session.Mode} | {session.GameTime:F0}s | gold {session.Gold:F0}");
    foreach (var p in session.Players)
        Console.WriteLine($"{p.Team} | {p.Champion} | {string.Join(",", p.ItemIds)}{(p.IsSelf ? " | self" : "")}");
    if (session.Self is null) Console.WriteLine("Self identity could not be matched; check API schema.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"Probe unavailable: {e.Message}");
    Console.Error.WriteLine("Start Practice Tool. Check trusted TLS configuration if certificate validation fails.");
    return 1;
}
