using System.Text.Json;

namespace LolAi.Core;

public sealed record Player(string Champion, string RawChampion, string Team, bool IsSelf, int[] ItemIds, int? Level = null)
{
    // Stable champion key from rawChampionName (e.g. "Akshan"); localized names may be garbled or differ.
    public string ChampionKey
    {
        get
        {
            const string prefix = "game_character_displayname_";
            return RawChampion.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? RawChampion[prefix.Length..]
                : RawChampion.Length > 0 ? RawChampion : Champion;
        }
    }
}

// Subset of activePlayer.championStats relevant to augment review. Absent fields stay null.
public sealed record ChampionStats(double? AbilityHaste, double? AbilityPower, double? AttackDamage,
    double? AttackSpeed, double? CritChance, double? MaxHealth, double? Armor, double? MagicResist, double? MoveSpeed);

public sealed record GameSession(string Mode, double GameTime, double Gold, Player[] Players,
    int? SelfLevel = null, ChampionStats? SelfStats = null, int? UltimateRank = null)
{
    // KIWI is the mode observed in the NA Mayhem diagnostic; retain the raw value.
    public bool IsMayhem => string.Equals(Mode, "KIWI", StringComparison.OrdinalIgnoreCase);
    public Player? Self => Players.FirstOrDefault(p => p.IsSelf);
    public IEnumerable<Player> Enemies => Self is { } self
        ? Players.Where(p => p.Team != self.Team) : Enumerable.Empty<Player>();
    public IEnumerable<Player> Allies => Self is { } self
        ? Players.Where(p => p.Team == self.Team && !p.IsSelf) : Enumerable.Empty<Player>();

    // Parses Live Client allgamedata JSON. Account identifiers are used only to find "self"
    // and are not retained in the result.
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
                    : Array.Empty<int>(),
                Int(p, "level"))).ToArray();
        ChampionStats? stats = null;
        if (active.TryGetProperty("championStats", out var s) && s.ValueKind == JsonValueKind.Object)
            stats = new(Opt(s, "abilityHaste"), Opt(s, "abilityPower"), Opt(s, "attackDamage"), Opt(s, "attackSpeed"),
                Opt(s, "critChance"), Opt(s, "maxHealth"), Opt(s, "armor"), Opt(s, "magicResist"), Opt(s, "moveSpeed"));
        int? ultRank = active.TryGetProperty("abilities", out var a) && a.ValueKind == JsonValueKind.Object &&
            a.TryGetProperty("R", out var r) && r.ValueKind == JsonValueKind.Object ? Int(r, "abilityLevel") : null;
        return new(Text(game, "gameMode"), Number(game, "gameTime"), Number(active, "currentGold"), players,
            Int(active, "level"), stats, ultRank);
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
    static double Number(JsonElement p, string key) => Opt(p, key) ?? 0;
    static double? Opt(JsonElement p, string key) =>
        p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var n) ? n : null;
    static int? Int(JsonElement p, string key) =>
        p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
}
