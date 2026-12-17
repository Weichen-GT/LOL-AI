using LolAi.Core;

internal static class AugmentSessionTests
{
    public static void Run()
    {
        var s = new AugmentSession("synthetic-v1", "Sivir", true);
        var first = s.ObserveOptions(1, ["demo:a", "demo:b", "demo:c"]);
        Check(s.ObserveOptions(1, ["demo:a", "demo:b", "demo:c"]) == first, "dedup");
        var refreshed = s.ObserveOptions(1, ["demo:d", "demo:b", "demo:c"]);
        Check(first != refreshed && !s.TryConfirm(1, first, "demo:a"), "stale revision");
        Check(!s.TryConfirm(1, refreshed, "demo:a"), "unoffered ID");
        Check(s.Snapshot().Confirmed.Length == 0, "observing is not selecting");
        Check(s.TryConfirm(1, refreshed, "demo:b"), "manual confirmation");
        Check(!s.TryConfirm(1, refreshed, "demo:b"), "duplicate confirmation");
        var second = s.ObserveOptions(2, ["demo:e", "demo:f"]);
        var snap = s.Snapshot();
        Check(snap.HistoryComplete && snap.Confirmed.Single().Id == "demo:b", "previous round");
        snap.Options[0] = "tampered";
        Check(s.TryConfirm(2, second, "demo:e"), "snapshot isolation");
        Check(s.Snapshot().HistoryComplete && s.Snapshot().Confirmed.Length == 2, "complete history");
        s.ObserveOptions(4, ["demo:g"]);
        Check(!s.Snapshot().HistoryComplete, "missed round");
        var late = new AugmentSession("synthetic-v1", "Sivir", false);
        late.ObserveOptions(3, ["demo:h"]);
        Check(!late.Snapshot().HistoryComplete && late.Snapshot().Confirmed.Length == 0, "late start");
        Console.WriteLine("PASS: offline augment history, reroll revisions, confirmation, missed rounds");
    }
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Augment session test failed: " + label);
    }
}
