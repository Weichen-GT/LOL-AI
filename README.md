# LOL-AI (Mayhem AI)

Local-first Windows companion for League of Legends ARAM Mayhem (NA, Simplified Chinese client text). **Live overlay:** during an ARAM Mayhem game, the top-right overlay recognizes augment cards and recommends one, based on your champion, both teams, items, stats and the augments you already have. An offline screenshot workflow is also included. It never reads game memory or controls the game.

## Quick start (Windows 11)

```powershell
publish\LolAi.Windows.exe                  # or: dotnet run --project src/LolAi.Windows
```

One command: the small **LOL-AI 海克斯助手** window opens, loads data and starts the live overlay automatically, using OpenAI when `OPENAI_API_KEY` is set and the free rule-based mode otherwise. Then play Mayhem in borderless mode. It watches the game window by itself: when augment cards appear, the top-right overlay shows **推荐** with short reasons and **出装建议** (next 3 items). You never need to take screenshots.

Your pick is recorded automatically when you click a card. **Alt+Shift+1/2/3/4** (from the left; Mayhem can show four cards) records it manually or corrects a wrong automatic record (the game doesn't expose your pick) · Alt+Shift+I refresh items · Alt+Shift+S optionally save a frame for calibration · Alt+Shift+F10 close the overlay. See [docs/LIVE_OVERLAY.md](docs/LIVE_OVERLAY.md).

`powershell -ExecutionPolicy Bypass -File scripts\publish.ps1` rebuilds the self-contained `publish\LolAi.Windows.exe` (no SDK needed to run it).

## How recommendations are made

No win rates, pick rates or other statistics are used: there is no reliable Mayhem data source, so the model is forbidden to invent them. Recommendations are mechanical reasoning over verified patch data.

**Augments** (`src/LolAi.Core/AugmentAnalyzer.cs`): the model (`gpt-5.4-mini`) receives your champion and ultimate (cooldown, or charges and recharge time), level and stats, an estimated ultimate cooldown (ordinary ability haste only), both teams, your items, confirmed earlier augments with full effects (history flagged incomplete when picks are missing), the offered cards with their 16.24 effect text (unknown values marked `?`), and your playstyle preference. For each card it returns strengths, trade-offs, synergies/conflicts and uncertainty, plus a full ranking with a one-sentence reason for the top pick. It reports insufficient data rather than guessing; numbers in the output that are absent from the input are flagged. Without a key, the free rule mode only orders cards by whether their effect involves the ultimate, and only for ultimate-preference champions.

**Items** (`src/LolAi.Core/ItemAdvisor.cs`): a deterministic scorer first selects about 15 candidates from Data Dragon map-12 completed items:
- role weights (e.g. marksman: crit/attack speed/AD; mage: AP/magic penetration; tank: health/resists);
- enemy profile (>=2 mages: magic resist; >=3 physical: armor; >=2 tanks: penetration);
- keywords in your augments' effects (暴击, 攻击速度, 技能加速 …);
- ultimate preference (extra ability-haste weight; a large bonus for role-fitting items with ultimate haste, a smaller one for other ultimate passives);
- owned items, a second pair of boots and other champions' exclusive items are excluded.

The model then picks 3 candidates in order with a short reason each.

**Ultimate-priority champions** (Ashe, Teemo, Caitlyn, Jinx, Karthus, Blitzcrank; `config/champion-preferences.json`): by owner decision, ultimate frequency comes first and the enemy composition is ignored for both augments and items. Augments that raise ultimate frequency rank first (by size of gain), then ones that strengthen the ultimate, then unrelated ones; anything that blocks the ultimate is last. For items, `UltimatePlanner` builds up to 3 full-build routes from the role-fitting ultimate core (ultimate haste, refunds, cast triggers), high-haste filler and haste boots, never mixing damage types, with a projected rank-3 ultimate cooldown from items only. Example: `dotnet run --project src/LolAi.Probe -- --items Ashe`.

**Augment knowledge** (all 239 augments reviewed for 16.24):
- *Ability augments* (36, shown as 某技能 in the data) act on one ability the game picks per champion. The live overlay reads the card's description and matches the champion's Q/W/E/R names, so the model sees e.g. "终极技能（R「魔法水晶箭」）"; unresolved stays marked unknown.
- *Ultimate classification* (`config/augment-ultimate.json`): which augments raise ultimate frequency, strengthen it, exclude it or block it. Numbers are checked against the loaded patch text.
- *Item links* (`config/augment-items.json`): quest and upgrade augments name their items; those items are recommended first and quest items are built into every plan.
- The model also gets the champion's passive and Q/W/E/R descriptions.

**Near-infinite ultimate combos** (`config/champion-combos.json`, `src/LolAi.Core/UltimateSimulator.cs`): a Monte Carlo cast loop on the patch's real Q/W/E/R cooldowns, charges and recharge times (CommunityDragon champion bins) and augment values (kiwi.bin.json). It models Archmage (大法师), Ultimate Revolution, Ultimate Awakening, Overloaded on R, Mystic Punch and the haste augments. For each combination of up to 3 augments it searches level-18 skill points and which basic abilities to hold back. The results are upper bounds (cast times, mana and deaths ignored), with item haste from the default ultimate build. Entries are marked "simulated" or "web+simulated" and list their sources and stated assumptions. When a card in the offer matches an entry, the model receives that entry, including skill points. The file also lists other special playstyles per champion (e.g. Teemo's Ethereal Weapon poison or Blitzcrank's passive-zap build), which are web-sourced and checked against card and kit text. The first two augments (start and level 7) set the direction: near-infinite ultimate, else a special playstyle, else the conventional best. For each later card the model gets the simulated ultimate interval before and after taking it, at your current haste, so it can tell whether switching to an ultimate build still pays off. The overlay is translucent and click-through; Alt+Shift+H hides it. Examples: Ashe with Archmage needs E at rank 4 (60 s recharge = rank-3 R) and about 233 ability haste; E rank 1 does not sustain the loop. Karthus cannot reach a near-infinite ultimate (best about 15 s). Reproduce: `dotnet run --project src/LolAi.Probe -c Release -- --ult-combos Ashe` or `--ult-sim Ashe --ah 233 --aug archmage`.

**Limitations:** reasoning is mechanical, not based on real match outcomes; the item rules are coarse (enemy type from the first role tag only, simple keyword matching); Mayhem-only item variants are excluded; real-game quality of the reasons is not yet verified.

## Offline screenshot analysis

`--offline` opens the offline analysis window:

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
dotnet run --project src/LolAi.Tests              # 63 unit/integration/synthetic-OCR/live/item/simulator tests; fake providers, no network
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
| AI analysis (OpenAI Responses, strict schema, store=false, validation, cache, coalescing, budget, usage) | Implemented, tested with mocks; real calls verified with the user's key on synthetic scenarios (`gpt-5.4-mini`, reasoning `none`, ~700–1,100 input / 120–400 output tokens per request; `docs/AI_SETUP.md`). |
| Integrated WPF app | Implemented; UI smoke test drives demo → analysis → cache → record |
| Overlay placement | Live overlay re-positions to the top right of the game's client area on each update (PerMonitorV2 DPI). Fullscreen, multi-monitor and DPI-change robustness untested. The static `--overlay` demo does not track the game. |
| Live overlay: augment detection (1–4 cards) + recommendation + automatic pick recording from clicks | Implemented; tested with synthetic frames and a stand-in game window at 3440x1440. **Not yet run in a real game.** |
| Item recommendations (live + offline) | Implemented; rule pre-filter over Data Dragon map-12 items, provider ranks 3. Mayhem-specific shop list not available from Riot data. |

## Known blockers

- The live overlay and automatic pick recording have not been run in a real Mayhem game.
- Real-world OCR accuracy needs your own screenshots. Run `LolAi.OcrProbe` on the original 716x855 cropped fixture and on full-resolution selection screens (not committed).
- Catalog/icon redistribution terms are not legally reviewed (`docs/CATALOG.md`).
- Riot-root TLS for the local Live Client API is implemented but not yet checked against a real game certificate.
- Mayhem-specific item IDs (6-digit variants) are excluded; their equivalence to normal items is not verified.

## Scope and privacy

Personal-use tool. Live augment and item recommendations are in scope. It uses only the localhost Live Client API and screen capture: no game memory reads, injection, hooks, automated input, hidden information, anti-cheat interaction or invented win rates. Personal use does not change Riot's Terms of Service; use at your own account risk.

Screenshots are processed locally and never uploaded. AI input contains only catalog effects, champion and item facts, confirmed choices and your notes: no account names, Riot IDs or images. Sessions are in memory only. Never commit API keys, raw screenshots, player identifiers or machine-specific configuration.

More: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) · [docs/OCR_SETUP.md](docs/OCR_SETUP.md) · [docs/AI_SETUP.md](docs/AI_SETUP.md) · [docs/AUGMENT_SESSION.md](docs/AUGMENT_SESSION.md) · [TODO.md](TODO.md)
