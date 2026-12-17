# Offline augment session context

`AugmentSession` records opaque verified catalog IDs for a single manually defined offline session. Construct a new instance for a new match or patch. No account IDs, files, network calls or AI tokens are involved.

- Observe a numbered round with one to three verified IDs; repeating identical options is deduplicated.
- Refreshing an option changes the revision; confirmations from older revisions are rejected.
- A choice is recorded only after explicit confirmation of an offered ID and matching revision. Seeing a card is never treated as selecting it.
- Snapshot includes confirmed earlier rounds, current options, catalog version, champion key, and a history completeness flag.
- Starting late or skipping a round yields incomplete history. Unknown choices are not invented.
- Snapshot arrays are independent copies, not writable aliases to stored state.

Test from the repository root: `dotnet run --project src/LolAi.Probe -- --self-test`.

This is an in-memory offline component, not wired to OCR, a patch catalog, live game capture, or an AI service. A session is not persisted across application restarts. All test identifiers are synthetic. Real catalog mapping, recognition accuracy and offline synergy evaluation are separate milestones. No automated live picks, rerolls, or recommendations are enabled.
