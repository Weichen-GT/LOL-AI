# Offline augment session context

`AugmentSession` (src/LolAi.Core) records opaque catalog IDs (e.g. `ARAM_UltimateUnstoppable`) for one manually defined offline session. Construct a new instance for a new match, patch or champion; the app's 新对局 button does this. It holds no account IDs, files, network calls or AI tokens.

- Observe a numbered round with one to four verified IDs (Mayhem usually shows three, sometimes four); repeating identical options is deduplicated.
- Changing an option (reroll) increments the revision; confirmations and AI results from older revisions are rejected or discarded.
- A choice is recorded only after explicit confirmation of an offered ID at the matching revision. Seeing a card is never treated as selecting it.
- `ConfirmManual(round, id)` records an earlier round entered by the user (rounds before the open round only; the same augment cannot be recorded twice). `RemoveConfirmed(round)` supports correction.
- History is complete only when every earlier round is confirmed. A late start counts only after the user enters the missing rounds. Unknown choices are never invented.
- Snapshot arrays are independent copies.

`AnalysisContext.Build` combines a snapshot with catalog effects, champion and ultimate facts, level, ally and enemy champion keys, raw item IDs, preference guidance and bounded notes into an immutable, de-identified record with a canonical hash.

Tests: `dotnet run --project src/LolAi.Probe -- --self-test` (original cases) and `dotnet run --project src/LolAi.Tests` (manual entry, correction, completeness, context hashing and stale detection). Sessions are in memory only; nothing is persisted or exported.
