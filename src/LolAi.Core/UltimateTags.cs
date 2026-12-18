using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolAi.Core;

[JsonConverter(typeof(JsonStringEnumConverter<UltimateTagKind>))]
public enum UltimateTagKind
{
    [JsonStringEnumMemberName("frequency")] Frequency,
    [JsonStringEnumMemberName("frequency_if_ultimate")] FrequencyIfUltimate,
    [JsonStringEnumMemberName("effect")] Effect,
    [JsonStringEnumMemberName("effect_if_ultimate")] EffectIfUltimate,
    [JsonStringEnumMemberName("against_if_ultimate")] AgainstIfUltimate,
    [JsonStringEnumMemberName("excludes")] Excludes,
    [JsonStringEnumMemberName("blocks")] Blocks
}

public sealed record UltimateTagEntry(string Id, UltimateTagKind Kind, int? UltimateHaste, int? AbilityHaste, string Note);

// How an augment relates to the ultimate, for the ultimate-priority playstyle. Rank orders options
// (lower is better); haste values are verified flat amounts that count toward the cooldown projection.
public sealed record UltimateTag(int Rank, string Label, int UltimateHaste, int AbilityHaste);

// Hand classification of Mayhem augments (config/augment-ultimate.json). Unlisted ability augments
// default to "effect if it is the ultimate"; other unlisted augments are unrelated. Every number in the
// file must appear in the loaded catalog's effect text, or it is dropped (patch changes cannot go stale).
public sealed class UltimateTags
{
    public const int Unrelated = 4;
    readonly Dictionary<string, UltimateTagEntry> entries;
    public static UltimateTags Empty { get; } = new([]);
    public IReadOnlyCollection<UltimateTagEntry> Entries => entries.Values;

    UltimateTags(IEnumerable<UltimateTagEntry> list) => entries = list.ToDictionary(e => e.Id, StringComparer.Ordinal);

    sealed record File(int SchemaVersion, UltimateTagEntry[] Entries);

    public static UltimateTags Load(string path, AugmentCatalog catalog, List<string> warnings)
    {
        var file = JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty ultimate tag file.");
        if (file.SchemaVersion != 1) throw new InvalidDataException("Unsupported ultimate tag schema.");
        var kept = new List<UltimateTagEntry>();
        foreach (var e in file.Entries)
        {
            if (catalog.Get(e.Id) is not { } a) { warnings.Add($"大招分类：{e.Id} 不在当前目录中，已忽略"); continue; }
            int? Check(int? value, string what)
            {
                if (value is not int v) return null;
                if (a.EffectKnown && a.Description.Contains(v.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)) return v;
                warnings.Add($"大招分类：{e.Id} 的{what} {v} 与当前版本文本不符，已忽略该数值");
                return null;
            }
            kept.Add(e with { UltimateHaste = Check(e.UltimateHaste, "终极技能急速"), AbilityHaste = Check(e.AbilityHaste, "技能急速") });
        }
        return new(kept);
    }

    public UltimateTagEntry? Get(string id) => entries.GetValueOrDefault(id);

    // Rank of a label produced by Evaluate (the rule provider sees only the prompt JSON).
    public static int RankOf(string? label) => label switch
    {
        null => Unrelated,
        _ when label.StartsWith("提升大招频率") || label.StartsWith("作用于大招，提升") => 0,
        _ when label.StartsWith("增强大招效果") || label.StartsWith("作用于大招，增强") => 1,
        _ when label.StartsWith("若作用于大招则提升") => 2,
        _ when label.StartsWith("可能作用于大招") => 3,
        _ when label.StartsWith("若作用于大招会降低") || label.StartsWith("不提升大招频率") => 5,
        _ when label.StartsWith("作用于大招，会降低") => 6,
        _ when label.StartsWith("无法使用大招") => 7,
        _ => Unrelated
    };

    public UltimateTag? Evaluate(AugmentEntry a, ChampionAbility? slot)
    {
        var e = entries.GetValueOrDefault(a.Id);
        var kind = e?.Kind ?? (AbilityAugments.NeedsSlot(a) ? UltimateTagKind.EffectIfUltimate : (UltimateTagKind?)null);
        if (kind is null) return null;
        var note = e?.Note is { Length: > 0 } n ? "：" + n : "";
        var isR = slot?.Slot == "R";
        var other = slot is not null && !isR ? $"作用于{slot.Slot}技能「{slot.Name}」，不影响大招" : null;
        int uh = e?.UltimateHaste ?? 0, ah = e?.AbilityHaste ?? 0;
        return kind switch
        {
            UltimateTagKind.Frequency => new(0, "提升大招频率" + note, uh, ah),
            UltimateTagKind.FrequencyIfUltimate => isR ? new(0, "作用于大招，提升大招频率" + note, uh, ah)
                : other is not null ? new(Unrelated, other, 0, 0) : new(2, "若作用于大招则提升大招频率（卡面技能未识别）" + note, 0, 0),
            UltimateTagKind.Effect => new(1, "增强大招效果" + note, 0, 0),
            UltimateTagKind.EffectIfUltimate => isR ? new(1, "作用于大招，增强大招效果" + note, 0, 0)
                : other is not null ? new(Unrelated, other, 0, 0) : new(3, "可能作用于大招（卡面技能未识别）" + note, 0, 0),
            UltimateTagKind.AgainstIfUltimate => isR ? new(6, "作用于大招，会降低大招频率" + note, 0, 0)
                : other is not null ? new(Unrelated, other, 0, 0) : new(5, "若作用于大招会降低大招频率（卡面技能未识别）" + note, 0, 0),
            UltimateTagKind.Excludes => new(5, "不提升大招频率" + note, 0, 0),
            UltimateTagKind.Blocks => new(7, "无法使用大招" + note, 0, 0),
            _ => null
        };
    }
}
