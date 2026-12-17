namespace LolAi.Core;

// Offline, manually confirmed session history. IDs are opaque catalog identifiers,
// not OCR strings. This class does not observe or interact with a running game.
public sealed record AugmentChoice(int Round, string Id);
public sealed record AugmentSnapshot(string CatalogVersion, string ChampionKey,
    bool HistoryComplete, AugmentChoice[] Confirmed, int? OpenRound,
    int Revision, string[] Options);

public sealed class AugmentSession
{
    // ARAM Mayhem usually offers three cards but can offer four.
    public const int MaxOptions = 4;
    private readonly SortedDictionary<int, string> confirmed = new();
    private string[] options = [];
    private int? openRound;
    private int revision;
    private readonly bool startedFromFirstRound;
    public string CatalogVersion { get; }
    public string ChampionKey { get; }

    public AugmentSession(string catalogVersion, string championKey, bool startedFromFirstRound)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(championKey);
        CatalogVersion = catalogVersion;
        ChampionKey = championKey;
        this.startedFromFirstRound = startedFromFirstRound;
    }

    public int ObserveOptions(int round, IEnumerable<string> verifiedIds)
    {
        if (round < 1 || confirmed.ContainsKey(round) ||
            (openRound is int current && round < current) ||
            (confirmed.Count > 0 && round <= confirmed.Keys.Max()))
            throw new InvalidOperationException("Out-of-order or already confirmed round.");
        var next = verifiedIds.ToArray();
        if (next.Length is < 1 or > MaxOptions || next.Any(string.IsNullOrWhiteSpace) ||
            next.Distinct(StringComparer.Ordinal).Count() != next.Length)
            throw new ArgumentException($"Expected one to {MaxOptions} distinct verified catalog IDs.");
        if (openRound == round && options.SequenceEqual(next, StringComparer.Ordinal))
            return revision;
        openRound = round;
        options = next;
        return ++revision;
    }

    public bool TryConfirm(int round, int observedRevision, string id)
    {
        if (openRound != round || revision != observedRevision ||
            !options.Contains(id, StringComparer.Ordinal))
            return false;
        confirmed.Add(round, id);
        openRound = null;
        options = [];
        revision++;
        return true;
    }

    // Manually recorded earlier choice (e.g. read from a scoreboard or the user's memory).
    // Only rounds before the open round may be entered; an existing entry must be removed first.
    public bool ConfirmManual(int round, string id)
    {
        if (round < 1 || string.IsNullOrWhiteSpace(id) || confirmed.ContainsKey(round) ||
            (openRound is int current && round >= current) || confirmed.ContainsValue(id))
            return false;
        confirmed.Add(round, id);
        revision++;
        return true;
    }

    // Manual correction of a wrongly recorded choice; history becomes incomplete until re-entered.
    public bool RemoveConfirmed(int round)
    {
        if (!confirmed.Remove(round)) return false;
        revision++;
        return true;
    }

    public AugmentSnapshot Snapshot()
    {
        var last = Math.Max(openRound ?? 0, confirmed.Count == 0 ? 0 : confirmed.Keys.Max());
        var required = openRound.HasValue ? last - 1 : last;
        // Complete only when every earlier round is confirmed; a late start counts only once the
        // user has explicitly entered the earlier rounds. Unknown choices are never invented.
        var complete = (startedFromFirstRound || required > 0) && confirmed.Count == required &&
            confirmed.Keys.Select((r, i) => r == i + 1).All(x => x);
        return new(CatalogVersion, ChampionKey, complete,
            confirmed.Select(x => new AugmentChoice(x.Key, x.Value)).ToArray(),
            openRound, revision, options.ToArray());
    }
}
