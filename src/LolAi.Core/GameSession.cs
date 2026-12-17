using System.Text.Json;

namespace LolAi.Core;

public sealed record Player(string Champion, string RawChampion, string Team, bool IsSelf, int[] ItemIds);
public sealed record GameSession(string Mode, double GameTime, double Gold, Player[] Players)
{
    // KIWI is the mode observed in the NA Mayhem diagnostic; retain the raw value.
    public bool IsMayhem => string.Equals(Mode, "KIWI", StringComparison.OrdinalIgnoreCase);
    public Player? Self => Players.FirstOrDefault(p => p.IsSelf);
    public IEnumerable<Player> Enemies => Self is { } self
        ? Players.Where(p => p.Team != self.Team) : Enumerable.Empty<Player>();

    public static GameSession Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var active = root.GetProperty("activePlayer");
        var game = root.GetProperty("gameData");
        string identity = Identity(active);
        var players = root.GetProperty("allPlayers").EnumerateArray().Select(p =>
            new Player(Text(p, "championName"), Text(p, "rawChampionName"), Text(p, "team"),
                identity.Length > 0 && Identity(p) == identity,
                p.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                    ? items.EnumerateArray().Where(i => i.TryGetProperty("itemID", out var id)
                        && id.TryGetInt32(out _)).Select(i => i.GetProperty("itemID").GetInt32()).ToArray()
                    : Array.Empty<int>())).ToArray();
        return new(Text(game, "gameMode"), Number(game, "gameTime"), Number(active, "currentGold"), players);
    }

    static string Identity(JsonElement p) {
        var id = Text(p, "riotId");
        if (id.Length > 0) return id;
        var name = Text(p, "riotIdGameName");
        var tag = Text(p, "riotIdTagLine");
        if (name.Length > 0 && tag.Length > 0) return name + "#" + tag;
        return Text(p, "summonerName");
    }

    static string Text(JsonElement p, string key) =>
        p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
    static double Number(JsonElement p, string key) =>
        p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var n) ? n : 0;
}
