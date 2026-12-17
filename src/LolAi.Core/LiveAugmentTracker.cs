namespace LolAi.Core;

public enum LiveEventKind { None, NewRound, Reroll, ScreenClosed }
public sealed record LiveEvent(LiveEventKind Kind, string[] Options);

// Turns per-frame recognition results into augment-screen events. Only frames where every visible
// card was recognized confidently count as options. A changed set while the screen stays open is a
// reroll of the same round; a set appearing after the screen closed is a new round. Closing the
// screen never implies which card was taken (that is confirmed by the user).
public sealed class LiveAugmentTracker(int framesToClose = 2)
{
    string[] current = [];
    int misses;
    public bool ScreenVisible { get; private set; }
    public IReadOnlyList<string> Current => current;

    // ids: confidently recognized option IDs in screen order; null when no cards were seen.
    // partial: cards were seen but at least one was not confidently recognized.
    public LiveEvent Observe(string[]? ids, bool partial)
    {
        if (partial) { misses = 0; return new(LiveEventKind.None, current); }
        if (ids is null || ids.Length == 0)
        {
            if (!ScreenVisible || ++misses < framesToClose) return new(LiveEventKind.None, current);
            ScreenVisible = false;
            return new(LiveEventKind.ScreenClosed, current);
        }
        misses = 0;
        var same = ids.SequenceEqual(current, StringComparer.Ordinal);
        if (ScreenVisible)
            return same ? new(LiveEventKind.None, current) : new(LiveEventKind.Reroll, current = [.. ids]);
        ScreenVisible = true;
        current = [.. ids];
        return new(LiveEventKind.NewRound, current);
    }

    // NewRound with the same set as a still-open round (OCR flicker) is ignored by the controller.
    public void Reset()
    {
        current = [];
        misses = 0;
        ScreenVisible = false;
    }
}
