using System.Text.Json;

namespace LolAi.Core;

public sealed record AugmentItemLink(string Id, string Kind, int[] Items, string Note);

// Augments that require or upgrade specific items (config/augment-items.json): quests ("own X and Y")
// and upgrades ("X becomes stronger"). Item IDs are checked against Data Dragon's map-12 completed items.
public sealed class AugmentItems
{
    readonly Dictionary<string, AugmentItemLink> links;
    public static AugmentItems Empty { get; } = new([]);
    public IReadOnlyCollection<AugmentItemLink> Links => links.Values;
    AugmentItems(IEnumerable<AugmentItemLink> list) => links = list.ToDictionary(l => l.Id, StringComparer.Ordinal);

    sealed record File(int SchemaVersion, AugmentItemLink[] Entries);

    public static AugmentItems Load(string path, AugmentCatalog catalog, Func<int, ItemInfo?> completedItem, List<string> warnings)
    {
        var file = JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty augment item file.");
        if (file.SchemaVersion != 1) throw new InvalidDataException("Unsupported augment item schema.");
        var kept = new List<AugmentItemLink>();
        foreach (var l in file.Entries)
        {
            if (catalog.Get(l.Id) is null) { warnings.Add($"海克斯装备关联：{l.Id} 不在当前目录中，已忽略"); continue; }
            var items = l.Items.Where(id => completedItem(id) is not null).ToArray();
            foreach (var bad in l.Items.Except(items)) warnings.Add($"海克斯装备关联：{l.Id} 的装备 {bad} 不是嚎哭深渊可购买的成装，已忽略");
            if (items.Length > 0) kept.Add(l with { Items = items });
        }
        return new(kept);
    }

    public AugmentItemLink? Get(string augmentId) => links.GetValueOrDefault(augmentId);
}
