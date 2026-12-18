using System.Text.Json;

namespace LolAi.Core;

// One-of-a-kind item groups from the game data (config/item-groups.json): e.g. only one Last Whisper item
// or one hydra. A confirmed augment can raise a group's limit (Quest_UltraHydra allows three hydras).
public sealed record ItemGroup(string Id, string Name, int Max, int[] Items, Dictionary<string, int>? AugmentMax = null);

public sealed class ItemGroups
{
    readonly ItemGroup[] groups;
    public static ItemGroups Empty { get; } = new([]);
    public IReadOnlyList<ItemGroup> Groups => groups;
    public ItemGroups(IEnumerable<ItemGroup> list) => groups = [.. list];

    sealed record File(int SchemaVersion, ItemGroup[] Groups);

    public static ItemGroups Load(string path)
    {
        var file = JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty item group file.");
        if (file.SchemaVersion != 1) throw new InvalidDataException("Unsupported item group schema.");
        if (file.Groups.Any(g => g.Max < 1 || g.Items.Length < 2)) throw new InvalidDataException("Invalid item group.");
        return new(file.Groups);
    }

    public int Max(ItemGroup g, IEnumerable<string> augmentIds) =>
        g.AugmentMax is { } raise ? augmentIds.Select(a => raise.GetValueOrDefault(a)).Append(g.Max).Max() : g.Max;

    // The group that adding `item` to `build` would overfill, or null when it is allowed.
    public ItemGroup? Conflict(int item, IEnumerable<int> build, IEnumerable<string> augmentIds)
    {
        var have = build as ICollection<int> ?? [.. build];
        var augments = augmentIds as ICollection<string> ?? [.. augmentIds];
        foreach (var g in groups)
            if (g.Items.Contains(item) && have.Count(g.Items.Contains) >= Max(g, augments)) return g;
        return null;
    }

    public string? NameOf(int item) => groups.FirstOrDefault(g => g.Items.Contains(item))?.Name;
}
