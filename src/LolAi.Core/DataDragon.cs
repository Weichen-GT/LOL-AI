using System.Text.Json;
using System.Text.RegularExpressions;

namespace LolAi.Core;

// Attack/Magic: Data Dragon "info" ratings (0-10), used to tell physical from magic damage champions.
public sealed record ChampionRef(string Key, int NumericId, string Name, string Title, string[] Tags, int Attack = 0, int Magic = 0);
// Charge data (per rank 1..3) comes from the champion's CommunityDragon bin for the same patch.
public sealed record UltimateInfo(string Name, string Cooldown, int? MaxCharges, string Description,
    int[]? ChargesByRank = null, double[]? RechargeByRank = null);
public sealed record ItemRef(int Id, string? Name, bool Verified);

// Completed-item facts from Data Dragon (patch + locale), used as recommendation candidates.
// Ultimate: passive text about the ultimate (ultimate haste, refunds) — not part of the stat block.
// RequiredChampion: champion-exclusive items (e.g. Kalista, Gangplank) are only offered to that champion.
public sealed record ItemInfo(int Id, string Name, int Gold, string[] Tags, string Stats, string PlainText, bool Boots,
    string? Ultimate = null, bool UltimateHaste = false, string? RequiredChampion = null, int[]? Components = null)
{
    // Every component in the recipe tree (Data Dragon "from", recursively), e.g. 暴风之剑 and 长剑 for 无尽之刃.
    public int[] Parts => Components ?? [];
}

// Data Dragon champion/item names for one patch, using the NA client Chinese locale.
// Mode-specific item IDs absent from Data Dragon stay unverified; no prefix stripping or name guessing.
public sealed partial class DataDragon(SafeDownloader downloader, string root)
{
    public const string Locale = "zh_MY";
    readonly Dictionary<string, ChampionRef> champions = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, string> items = new();
    readonly Dictionary<int, ItemInfo> completed = new();
    public string Version { get; private set; } = "";
    public IReadOnlyCollection<ChampionRef> Champions => champions.Values;

    string Cdn(string path) => $"https://ddragon.leagueoflegends.com/cdn/{Version}/{path}";
    string CachePath(string file) => Path.Combine(root, "ddragon", Version, Locale, file);

    public async Task LoadAsync(string version, CancellationToken ct)
    {
        if (!VersionPattern().IsMatch(version)) throw new ArgumentException("Invalid Data Dragon version.");
        Version = version;
        using var c = JsonDocument.Parse(await downloader.GetCachedAsync(new(Cdn($"data/{Locale}/champion.json")), CachePath("champion.json"), 1 << 23, ct));
        using var i = JsonDocument.Parse(await downloader.GetCachedAsync(new(Cdn($"data/{Locale}/item.json")), CachePath("item.json"), 1 << 23, ct));
        champions.Clear();
        items.Clear();
        completed.Clear();
        byName = null;
        foreach (var p in c.RootElement.GetProperty("data").EnumerateObject())
        {
            var v = p.Value;
            champions[p.Name] = new(p.Name, int.TryParse(v.GetProperty("key").GetString(), out var n) ? n : 0,
                v.GetProperty("name").GetString() ?? p.Name, v.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                v.TryGetProperty("tags", out var tg) ? [.. tg.EnumerateArray().Select(x => x.GetString() ?? "")] : [],
                Rating(v, "attack"), Rating(v, "magic"));
        }
        var data = i.RootElement.GetProperty("data");
        foreach (var p in data.EnumerateObject())
        {
            if (!int.TryParse(p.Name, out var id)) continue;
            var v = p.Value;
            items[id] = v.GetProperty("name").GetString() ?? p.Name;
            if (Completed(id, v, data) is { } info) completed[id] = info;
        }
    }

    static int Rating(JsonElement champion, string key) =>
        champion.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object &&
        info.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : 0;

    public ChampionProfile? Profile(string key) => FindChampion(key) is { } c ? ChampionProfile.From(c.Tags, c.Attack, c.Magic) : null;

    // Accepts a stable key ("Ashe"), a raw Live Client key, a numeric ID, or a localized name.
    public ChampionRef? FindChampion(string text)
    {
        const string prefix = "game_character_displayname_";
        var key = text.Trim();
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) key = key[prefix.Length..];
        if (champions.TryGetValue(key, out var c)) return c;
        if (int.TryParse(key, out var n)) return champions.Values.FirstOrDefault(x => x.NumericId == n);
        var norm = TextNormalizer.Title(key);
        var byName = champions.Values.Where(x => TextNormalizer.Title(x.Name) == norm).ToArray();
        return byName.Length == 1 ? byName[0] : null;
    }

    // Howling Abyss (map 12) purchasable end items: legendary (>= 2200 gold, builds into nothing) and
    // tier-2 boots. Data Dragon has no Mayhem-specific shop list; IDs outside this set stay unverified.
    // An upgrade path counts only if its target is sold on map 12: tier-2 boots "build into" Summoner's Rift-only
    // tier-3 boots, and are the final boots in ARAM.
    static bool OnMap12(JsonElement data, string id) => data.TryGetProperty(id, out var t) &&
        t.TryGetProperty("maps", out var m) && m.TryGetProperty("12", out var on) && on.GetBoolean();

    static ItemInfo? Completed(int id, JsonElement v, JsonElement data)
    {
        if (id >= 10000 || !v.TryGetProperty("maps", out var maps) || !maps.TryGetProperty("12", out var m12) || !m12.GetBoolean()) return null;
        var gold = v.GetProperty("gold");
        if (!gold.GetProperty("purchasable").GetBoolean() || (v.TryGetProperty("into", out var into) && into.EnumerateArray().Any(x => OnMap12(data, x.GetString() ?? "")))) return null;
        var tags = v.TryGetProperty("tags", out var t) ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
        var total = gold.GetProperty("total").GetInt32();
        var boots = tags.Contains("Boots");
        if (tags.Contains("Consumable") || (!boots && total < 2200) || (boots && total < 900)) return null;
        var desc = v.GetProperty("description").GetString() ?? "";
        if (desc.Contains("重创")) tags = [.. tags, "GrievousWounds"];   // anti-heal (zh_MY wording), not a Data Dragon tag
        var statsMatch = StatsBlock().Match(desc);
        var stats = statsMatch.Success ? Spaces().Replace(HtmlTag().Replace(BreakTag().Replace(statsMatch.Groups[1].Value, "，"), ""), " ").Trim(' ', '，') : "";
        // Ultimate-related passive: the sentence containing "终极技能" (e.g. "获得30终极技能加速。").
        var plain = Spaces().Replace(HtmlTag().Replace(BreakTag().Replace(desc, "。"), ""), " ");
        string? ultimate = null;
        var at = plain.IndexOf("终极技能", StringComparison.Ordinal);
        if (at >= 0)
        {
            var start = Math.Max(plain.LastIndexOf('。', at) + 1, at - 30);
            var end = plain.IndexOf('。', at);
            ultimate = plain[start..(end < 0 ? Math.Min(plain.Length, at + 40) : end)].Trim();
        }
        var ultimateHaste = ultimate is not null && (ultimate.Contains("终极技能加速") || ultimate.Contains("终极技能急速"));
        return new(id, v.GetProperty("name").GetString() ?? id.ToString(), total, tags, stats,
            v.TryGetProperty("plaintext", out var pt) ? pt.GetString() ?? "" : "", boots, ultimate, ultimateHaste,
            v.TryGetProperty("requiredChampion", out var rc) ? rc.GetString() : null, [.. Recipe(v, data, 0).Distinct()]);
    }

    static IEnumerable<int> Recipe(JsonElement v, JsonElement data, int depth)
    {
        if (depth > 4 || !v.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Array) yield break;
        foreach (var f in from.EnumerateArray())
        {
            if (!int.TryParse(f.GetString(), out var id)) continue;
            yield return id;
            if (data.TryGetProperty(id.ToString(), out var sub))
                foreach (var deeper in Recipe(sub, data, depth + 1)) yield return deeper;
        }
    }

    public IReadOnlyCollection<ItemInfo> CompletedItems => completed.Values;
    // Mode copies of an item (e.g. 22xxxx/77xxxx in Mayhem) map to the map-12 completed item with the same name,
    // so a bought item counts as owned whatever ID the Live Client reports. Unknown or ambiguous IDs stay as they are.
    public int Canonical(int id)
    {
        if (completed.ContainsKey(id) || !items.TryGetValue(id, out var name)) return id;
        byName ??= completed.Values.GroupBy(i => i.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Id);
        return byName.TryGetValue(name, out var canonical) ? canonical : id;
    }
    Dictionary<string, int>? byName;
    public ItemInfo? CompletedItem(int id) => completed.GetValueOrDefault(id);
    // Augments that require or upgrade specific items; empty until loaded from config.
    public AugmentItems AugmentItems { get; set; } = AugmentItems.Empty;
    // One-of-a-kind item groups (config/item-groups.json); empty until loaded.
    public ItemGroups ItemGroups { get; set; } = ItemGroups.Empty;

    public ItemRef Item(int id) => items.TryGetValue(id, out var name) ? new(id, name, true) : new(id, null, false);

    // Passive and Q/W/E/R (client locale) from the champion detail file: names resolve ability augments,
    // descriptions give the analyzer the champion's kit.
    public async Task<ChampionAbility[]> AbilitiesAsync(string championKey, CancellationToken ct)
    {
        if (!champions.ContainsKey(championKey) || !KeyPattern().IsMatch(championKey)) return [];
        using var doc = JsonDocument.Parse(await downloader.GetCachedAsync(
            new(Cdn($"data/{Locale}/champion/{championKey}.json")), CachePath($"champion-{championKey}.json"), 1 << 22, ct));
        var champ = doc.RootElement.GetProperty("data").GetProperty(championKey);
        static string Text(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string Plain(string html) => Spaces().Replace(HtmlTag().Replace(BreakTag().Replace(html, " "), ""), " ").Trim();
        var list = new List<ChampionAbility>();
        if (champ.TryGetProperty("passive", out var passive)) list.Add(new("P", Text(passive, "name"), Plain(Text(passive, "description"))));
        string[] slots = ["Q", "W", "E", "R"];
        list.AddRange(champ.GetProperty("spells").EnumerateArray().Take(4).Select((s, n) => new ChampionAbility(slots[n], Text(s, "name"), Plain(Text(s, "description")))));
        return [.. list.Where(a => a.Name.Length > 0)];
    }

    public async Task<UltimateInfo?> UltimateAsync(string championKey, CancellationToken ct)
    {
        if (!champions.ContainsKey(championKey) || !KeyPattern().IsMatch(championKey)) return null;
        using var doc = JsonDocument.Parse(await downloader.GetCachedAsync(
            new(Cdn($"data/{Locale}/champion/{championKey}.json")), CachePath($"champion-{championKey}.json"), 1 << 22, ct));
        var spells = doc.RootElement.GetProperty("data").GetProperty(championKey).GetProperty("spells");
        if (spells.GetArrayLength() < 4) return null;
        var r = spells[3];
        int? charges = r.TryGetProperty("maxammo", out var ammo) && int.TryParse(ammo.GetString(), out var a) && a > 0 ? a : null;
        var desc = HtmlTag().Replace(r.GetProperty("description").GetString() ?? "", "");
        var info = new UltimateInfo(r.GetProperty("name").GetString() ?? "R", r.GetProperty("cooldownBurn").GetString() ?? "?",
            charges, desc.Length > 160 ? desc[..160] + "…" : desc);
        if (charges is null) return info;
        try { return await WithChargesAsync(info, championKey, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException)
        { return info; }   // charge recovery stays unknown rather than guessed
    }

    // Charge-based ultimates (e.g. Teemo R): Data Dragon's cooldown is a cast lockout, not recovery.
    // Reads mMaxAmmo / mAmmoRechargeTime (index 1..3 = rank 1..3) from the patch's champion bin.
    async Task<UltimateInfo> WithChargesAsync(UltimateInfo info, string championKey, CancellationToken ct)
    {
        var lower = championKey.ToLowerInvariant();
        var patch = string.Join('.', Version.Split('.').Take(2));
        using var doc = JsonDocument.Parse(await downloader.GetCachedAsync(
            new($"https://raw.communitydragon.org/{patch}/game/data/characters/{lower}/{lower}.bin.json"),
            CachePath($"bin-{lower}.json"), 1 << 24, ct));
        var root = doc.RootElement;
        var record = root.EnumerateObject().First(p => p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("__type", out var t) && t.GetString() == "CharacterRecord").Value;
        var names = record.GetProperty("spellNames");
        if (names.GetArrayLength() < 4) return info;
        var spellPath = $"Characters/{championKey}/Spells/{names[3].GetString()}";
        var spell = root.EnumerateObject().First(p => p.Name.Equals(spellPath, StringComparison.OrdinalIgnoreCase)).Value.GetProperty("mSpell");
        static double[]? Ranks(JsonElement spell, string key) =>
            spell.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() >= 4
                ? [.. arr.EnumerateArray().Skip(1).Take(3).Select(x => x.GetDouble())] : null;
        var maxAmmo = Ranks(spell, "mMaxAmmo");
        var recharge = Ranks(spell, "mAmmoRechargeTime");
        return info with { ChargesByRank = maxAmmo?.Select(x => (int)x).ToArray(), RechargeByRank = recharge };
    }

    // Q/W/E/R cooldowns, charges and charge recharge by rank (index = rank, 0 unused) from the patch's champion bin.
    public async Task<SpellTiming[]> SpellTimingsAsync(string championKey, CancellationToken ct)
    {
        if (!champions.ContainsKey(championKey) || !KeyPattern().IsMatch(championKey)) return [];
        var lower = championKey.ToLowerInvariant();
        var patch = string.Join('.', Version.Split('.').Take(2));
        using var doc = JsonDocument.Parse(await downloader.GetCachedAsync(
            new($"https://raw.communitydragon.org/{patch}/game/data/characters/{lower}/{lower}.bin.json"),
            CachePath($"bin-{lower}.json"), 1 << 24, ct));
        return SpellTiming.FromBin(doc.RootElement, championKey);
    }

    public string? IconPath(string kind, string file) =>
        Version.Length == 0 || !IconFile().IsMatch(file) || kind is not ("champion" or "item") ? null : Cdn($"img/{kind}/{file}");

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")] private static partial Regex VersionPattern();
    [GeneratedRegex(@"^[A-Za-z0-9]+$")] private static partial Regex KeyPattern();
    [GeneratedRegex(@"^[A-Za-z0-9_]+\.png$")] private static partial Regex IconFile();
    [GeneratedRegex(@"<[^>]{1,80}>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"<stats>(.*?)</stats>", RegexOptions.Singleline)] private static partial Regex StatsBlock();
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)] private static partial Regex BreakTag();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
