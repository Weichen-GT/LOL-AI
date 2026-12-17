# LOL-AI (Mayhem AI)

Local-first Windows companion for League of Legends ARAM Mayhem (NA, Simplified Chinese client text). **Live overlay:** during an ARAM Mayhem game, the top-right overlay recognizes augment cards and recommends one, based on your champion, both teams, items, stats and the augments you already have. An offline screenshot workflow is also included. It never reads game memory or controls the game.

## Quick start (Windows 11)

```powershell
publish\LolAi.Windows.exe                  # or: dotnet run --project src/LolAi.Windows
```

One command: the small **LOL-AI 海克斯助手** window opens, loads data and starts the live overlay automatically, using OpenAI when `OPENAI_API_KEY` is set and the free rule-based mode otherwise. Then play Mayhem in borderless mode. It watches the game window by itself: when augment cards appear, the top-right overlay shows **推荐** with short reasons and **出装建议** (next 3 items). You never need to take screenshots.

Your pick is recorded automatically when you click a card. **Alt+Shift+1/2/3/4** (from the left; Mayhem can show four cards) records it manually or corrects a wrong automatic record (the game doesn't expose your pick) · Alt+Shift+I refresh items · Alt+Shift+S optionally save a frame for calibration · Alt+Shift+F10 close the overlay. See [docs/LIVE_OVERLAY.md](docs/LIVE_OVERLAY.md).

`powershell -ExecutionPolicy Bypass -File scripts\publish.ps1` rebuilds the self-contained `publish\LolAi.Windows.exe` (no SDK needed to run it).

Advanced: `--offline` opens the screenshot analysis window described below.

The offline window:

This opens the offline analysis window:

1. **截图识别**: open a saved PNG/JPEG of the augment selection screen. Windows OCR (Simplified Chinese) finds the card titles at any resolution or layout (1–4 cards) and matches them strictly against the patch catalog. Unknown or ambiguous cards must be corrected manually. You can also drag a box around a title to re-read it.
2. **本局记录与上下文**: choose a champion and confirm the current round's options. Enter earlier choices manually, then record the choice you actually made. Optionally add allies, enemies, raw item IDs and short notes. History completeness is tracked and reported.
   - **导入对局 JSON…** fills the champion, level, items, allies and enemies from a *saved* Live Client file. It also adds ability haste, other stats and the ultimate rank. Save the file with `curl.exe -k -s https://127.0.0.1:2999/liveclientdata/allgamedata -o game.json`, and use it after the game for offline review only. Player names and Riot IDs are used only to find you and are never kept or sent. The file contains no augments; those still come from screenshots or manual entry. Don't commit these files.
3. **离线分析**: preview exactly what would be sent, then click 分析.
   - 演示 uses a deterministic rule-based provider: free, offline, not AI.
   - OpenAI requires `OPENAI_API_KEY` and an explicit consent checkbox.

   Results show each option's catalog effect, strengths, trade-offs, synergies and uncertainty. They also show a comparative order only when the evidence supports one, plus token usage. Re-analysing identical input is served from cache, with no new request.

Click **演示数据** for a synthetic scenario that needs no screenshot or API key. The first start downloads the 16.24 catalog (~50 MB, cached in `%LOCALAPPDATA%\LolAi`). With no network and no cache, a 12-entry excerpt is used and clearly labeled.

Other entry points:

```powershell
dotnet run --project src/LolAi.Windows -- --overlay                                  # separate static demo overlay (Alt+Shift+F10 closes)
dotnet run --project src/LolAi.OcrProbe -- "C:\path\shot.png" [--dump]              # CLI recognition report, cold/warm timing, raw OCR dump
dotnet run --project src/LolAi.Probe -- --catalog                                   # build/inspect the patch catalog
dotnet run --project src/LolAi.AiProbe                                              # one billable synthetic OpenAI request (needs key)
```

## Tests

```powershell
dotnet run --project src/LolAi.Tests              # 53 unit/integration/synthetic-OCR/live/item tests; fake providers, no network
dotnet run --project src/LolAi.Probe -- --self-test
dotnet run --project src/LolAi.OcrProbe -- --self-test
dotnet build src/LolAi.Windows -c Release; src\LolAi.Windows\bin\Release\net10.0-windows10.0.19041.0\LolAi.Windows.exe --smoke-test smoke.png
```

OCR tests are reported as SKIP when the Simplified Chinese OCR capability is not installed.

## Feature status

| Area | Status |
| --- | --- |
| Patch-pinned Mayhem catalog (zh_MY + zh_CN/en_US aliases, mode-specific values, icons, cache, offline fallback) | Implemented, tested; see [docs/CATALOG.md](docs/CATALOG.md) |
| Screenshot recognition (Windows OCR, layout detection, contrast/icon-suppression passes, manual region, icon corroboration) | Implemented. Tested on **synthetic** renders only: 27/27 titles, warm median ~0.2 s. **Real screenshot accuracy not yet verified.** |
| Session memory (confirmed choices, rerolls/revisions, manual entry/correction, completeness) | Implemented, tested; in memory only |
| AI analysis (OpenAI Responses, strict schema, store=false, validation, cache, coalescing, budget, usage) | Implemented, tested with mocks. **Real API call not yet run by the user.** |
| Integrated WPF app | Implemented; UI smoke test drives demo → analysis → cache → record |
| Static overlay | Demo only (unchanged); no window tracking yet |
| Live overlay: augment detection + recommendation | Implemented; tested with synthetic frames and a stand-in game window. **Not yet run in a real game.** |
| Item recommendations (live + offline) | Implemented; rule pre-filter over Data Dragon map-12 items, provider ranks 3. Mayhem-specific shop list not available from Riot data. |

## Known blockers

- Real-world OCR accuracy needs your own screenshots. Run `LolAi.OcrProbe` on the original 716x855 cropped fixture and on full-resolution selection screens (not committed).
- OpenAI verified with the user's key: `gpt-5.4-mini`, reasoning `none`, about 700–1,100 input and 120–400 output tokens per request (`docs/AI_SETUP.md`).
- Catalog/icon redistribution terms are not legally reviewed (`docs/CATALOG.md`).
- Riot-root TLS for the local Live Client API is implemented but not yet checked against a real game certificate.

## Scope and privacy

Personal-use tool. Live augment and item recommendations are in scope. It uses only the localhost Live Client API and screen capture: no game memory reads, injection, hooks, automated input, hidden information, anti-cheat interaction or invented win rates. Personal use does not change Riot's Terms of Service; use at your own account risk.

Screenshots are processed locally and never uploaded. AI input contains only catalog effects, champion and item facts, confirmed choices and your notes: no account names, Riot IDs or images. Sessions are in memory only. Never commit API keys, raw screenshots, player identifiers or machine-specific configuration.

More: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) · [docs/OCR_SETUP.md](docs/OCR_SETUP.md) · [docs/AI_SETUP.md](docs/AI_SETUP.md) · [docs/AUGMENT_SESSION.md](docs/AUGMENT_SESSION.md) · [TODO.md](TODO.md)
