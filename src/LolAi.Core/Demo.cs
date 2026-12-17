namespace LolAi.Core;

public static class Demo
{
    public static GameSession Session => new("ARAM", 420, 1800, [
        new("Wukong", "game_character_displayname_MonkeyKing", "ORDER", true, [3071, 6610]),
        new("Brand", "game_character_displayname_Brand", "CHAOS", false, []),
        new("Kai'Sa", "game_character_displayname_Kaisa", "CHAOS", false, []),
        new("Jax", "game_character_displayname_Jax", "CHAOS", false, []),
        new("Volibear", "game_character_displayname_Volibear", "CHAOS", false, []),
        new("Lee Sin", "game_character_displayname_LeeSin", "CHAOS", false, [])
    ]);
}
