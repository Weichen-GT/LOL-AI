# LOL-AI — implementation checklist and coding-agent handoff

## Mission and scope

Deliver an end-to-end Windows tool for ARAM Mayhem: (1) a top-right overlay that, when augment cards appear, recommends which card to take based on my champion, both team compositions and my existing augments; (2) item recommendations based on team compositions and augments. The player is on NA with Chinese game text; display accurate Simplified Chinese names, icons and brief explanations. Augments first, then items; teamfight analysis deferred. Reuse existing .NET 10 C#/WPF code. Do not restart from scratch or stop at separate probes.

**Scope (owner decision, 2026-12-16):** personal use. The earlier Riot developer-policy gate is removed: live in-game augment picks/rerolls and item recommendations shown in the top-right overlay are in scope. Hard technical limits remain: data only from the localhost Live Client API and screen capture of the game window; no game memory reads, injection, hooks into game internals, automated inputs, anti-cheat bypass or hidden information; no invented win rates. Personal use does not change Riot's Terms of Service; the owner accepts any account risk.

## Starting point (verified at commit 59225531ee9c1855b137693df83dcb3ab9669f13)

- [x] C# .NET 10 core, WPF demo overlay, GitHub Windows CI.
- [x] Riot API parser and one-shot local diagnostic tested by user: mode KIWI, Map12, ten players, self identity, gold, time and item IDs.
- [x] Raw champion keys observed (e.g. game_character_displayname_Akshan); localized names can differ from zh_CN, and PowerShell curl can misdecode UTF-8.
- [x] User confirmed activePlayer.fullRunes empty; player runes null; no explicit augment fields in inspected schema. Do not assume all future schemas identical.
- [x] Offline cropped two-card fixture geometry and Windows.Media.Ocr CLI; Windows CI passed compilation and geometry tests, not real OCR accuracy.
- [x] In-memory AugmentSession with manually confirmed choices, revision tracking and incomplete history; synthetic tests passed.
- [x] OpenAI Responses API synthetic connectivity probe; actual user API success not established.
- [x] Preferences config for Ashe, Teemo, Caitlyn, Jinx, Karthus.
- [ ] No integrated usable analysis app yet.

Existing files: src/LolAi.Core/{GameSession,LiveClient,AugmentSession}.cs; src/LolAi.Windows/{Overlay,AssetCatalog,Program}.cs; src/LolAi.OcrProbe/Program.cs; src/LolAi.AiProbe/Program.cs; src/LolAi.Probe/; config/ocr-fixtures/; config/champion-preferences.json. See docs/ for earlier observations and setup. Latest verified CI: https://github.com/Weichen-GT/LOL-AI/actions/runs/49965314427 .

## P0 — deliver one working vertical slice

### 1. Patch-specific augment catalog
- [ ] Investigate actual NA patch and CommunityDragon augment assets, source schemas, available locales, Mayhem applicability and reuse/redistribution terms. Do not assume Arena and Mayhem augment tables are identical. Record exact verified source URLs and patch mapping; use Data Dragon for champion/item assets.
  - Done except terms: sources, schemas, NA realm 16.24.1 → CDragon 16.24, KIWI list vs Arena, **NA Chinese client = zh_MY** (fixture titles verified), Arena vs Mayhem value differences recorded in docs/CATALOG.md. **Blocker:** redistribution terms not legally reviewed; only a 12-entry test excerpt is committed.
- [x] Implement versioned catalog loader with stable augment ID, localized title(s), aliases, rarity, full verified effect, limitations, icon reference, source and patch. Preserve mode-specific overrides; unavailable effects must be marked unknown.
- [x] Support zh_CN and observed client locale variants; strict normalized matching first, ambiguous matches require confirmation. Do not invent IDs, descriptions, balance changes or translations. Keep synthetic data explicitly labeled.
- [x] Cache assets under LocalAppData/LolAi by patch/mode/locale with atomic writes, bounded downloads, validated HTTPS host/path, stale-version warning; no silent latest-version substitution. Test offline fallback and duplicate names.
- [ ] Verify mode-specific item IDs independently (e.g. 220013 raw name key Item_2052_Name); name fallback is not proof of effect equivalence. Preserve raw IDs. Avoid guessing from garbled display names.
  - Partial: raw IDs preserved end to end; IDs absent from Data Dragon zh_MY are sent as `未验证`. 220013 is present in Data Dragon 16.24.1 zh_MY with a shared name; effect equivalence not verified.

### 2. Screenshot recognition — highest functional priority
- [x] Extract reusable OCR service from LolAi.OcrProbe; use Windows.Media.Ocr with Chinese OCR language check, UTF-8, crop, upscale, contrast preprocessing, cancellation and timing. Support PNG/JPEG and clear unsupported format errors.
- [x] Read saved screenshots using file picker. Implement card detection across differing layouts (1–3 visible options), relative title/icon/description regions, calibrated crop fallback and manual crop/entry fallback.
- [ ] Start with existing cropped fixture at 716x855; verify actual image dimensions before using coordinates. Its second card is clipped; do not infer missing cards. Expected labels in fixture are manual transcriptions to validate against source, not catalog IDs. Original image is not in repository; user can supply locally.
  - Labels validated against source (zh_MY → `ARAM_UltimateUnstoppable`, `ARAM_escAPADe`); geometry and title-relative icon box checked by `LolAi.OcrProbe --self-test`. **Blocker:** the original image is not available to the agent; user to run `dotnet run --project src/LolAi.OcrProbe -- <image>`.
- [x] Build icon comparison against verified catalog assets where available (e.g. normalized perceptual hash), use as corroboration, not sole proof. Report unknown/ambiguous instead of silently choosing a near match.
- [x] Build regression cases for Chinese spacing, duplicate/ambiguous titles, cropped images, alternate resolutions, rerolled cards, low contrast, false-positive non-card screenshots. Use synthetic or authorized de-identified static fixtures only.
- [ ] Measure actual recognition accuracy and latency on Windows; aspirational target >=99% exact recognized names and <500ms per recognition after engine/asset warmup, not a claimed guarantee. Report sample size, failures and unknown rate. Require correct matches on supplied fixture before considering it validated.
  - Synthetic only (Windows 11, zh-Hans-CN OCR, 2026-12-16): 12 rendered screenshots, 27/27 expected titles exact, 0 false positives, 1 ambiguous correctly flagged; warm median ~0.13–0.23 s, max ~0.53 s. **Not validated on real game screenshots.**

### 3. Shared session context
- [x] Connect recognized catalog IDs to AugmentSession for offline replay/manual entry. Explicitly confirm actual selected ID; never equate a visible card or disappearing card with selection. Reroll changes revision; reject stale selections/results.
- [x] Combine champion stable key, level, allies/enemies, raw item IDs, selected augments, visible options, round, history completeness, relevant stats, and preferences into one immutable analysis snapshot. Accept manually entered/recorded context; strip player IDs. Existing API parser may be extended for optional level/stats/items metadata with schema tests.
- [x] Support missing history and manual correction; never invent previous choices. Reset on new session. In-memory default, no persistent player history; optional local explicit replay export only with user approval, de-identified.
- [x] Preferences: Ashe 22, Teemo 17, Caitlyn 51, Jinx 222, Karthus 30, Blitzcrank 53 favor frequent ultimates. **Owner decision 2026-12-17:** for these six, ultimate frequency is a priority (not a soft hint) and the enemy composition is ignored. Distinguish Teemo charge recovery vs cooldown, ordinary haste vs ultimate haste, resets vs cooldown reduction; no zero-cooldown promise. Preferences are not hard constraints.

### 4. AI analysis service (offline only)
- [x] Extract reusable IAugmentAnalyzer/IAiProvider from AiProbe; use injectable HttpClient, configurable model (existing default gpt-5.4-mini; verify availability and supported parameters), OPENAI_API_KEY environment variable, Responses API, store=false, bounded timeout, cancellation; never log secrets or raw screenshots.
  - Not verified: `gpt-5.4-mini` availability and `reasoning.effort=low` support (needs the user's key; `LOLAI_OPENAI_REASONING=none-sent` omits the parameter).
- [x] Build deterministic fake provider for CI and missing-key demo. Optional real provider explicitly selected by user; never require a paid API call to test build.
- [x] Input only verified relevant mechanics, champion info, confirmed prior augment effects, candidate effects, item IDs/relevant stats and preference. Mark unknowns and incomplete history; no entire databases, conversation history, account names or images.
- [x] Return validated structured results, keyed by actual offered IDs: brief Simplified Chinese strengths, tradeoffs, synergies/conflicts, uncertainty, and offline comparative ranking if evidence supports it. Reject unknown IDs, duplicates, stale revisions and fabricated mechanics. Show insufficient data rather than authoritative guesses. No invented scores/win rates; distinguish mechanics from predictions.
- [ ] Include tests for conflicting effects, diminishing returns, build transitions, incomplete history, duplicate/reroll requests, malformed provider results, timeouts, missing key, HTTP 429/401 and token budget exhaustion.
  - Done: incomplete history, duplicate/reroll, malformed, timeout, missing key, 401/403/404/429, token limit, refusal, budget, coalescing, stale. Open: conflicting effects, diminishing returns and build transitions need real-model evaluation cases.
- [ ] Manual offline review scenarios for Sivir and each preferred ultimate champion; use verified mechanics or explicitly synthetic test cases.
  - Scenario cases exist (`LolAi.Tests` prints them) using verified 16.24 excerpt effects with the fake provider; human review of real-model output pending a user API run.

### 5. Token and cost control
- [x] Deduplicate identical context with canonical hash (catalog version, model, prompt/schema version, champion, preferences, confirmed choices, offered IDs, relevant stats/items and history completeness); bounded in-memory cache; no cross-patch reuse. Coalesce duplicate in-flight requests.
- [x] Only explicit offline analysis actions trigger calls. Cancel/discard obsolete results on new snapshot; no periodic AI polling.
- [x] Configurable max output tokens (initial 300), compact input goal ~800 tokens where sufficient, short Chinese output, low reasoning only if supported. Preserve critical mechanics rather than truncate blindly. Initial max 12 calls/session configurable; fail gracefully when budget exhausted.
- [x] Read actual response usage: input, cached input, output and reasoning breakdown when available; totals per session. Cost estimates only from verified configurable pricing, not hardcoded promises. No hidden calls or automatic paid retries. Prompt caching optional, not assumed savings.

### 6. Integrated WPF app — deliver this before secondary features
- [x] Add normal interactive offline analysis window: open image, recognize cards, correct unknowns, enter champion and previous choices, review context, click Analyze, display results with verified icons, name and short reasons; visible offline status.
- [x] Allow demo with synthetic data + fake provider, then real offline screenshot/recorded context with explicit AI opt-in. Missing API key still permits OCR and reference display.
- [ ] Top-right click-through overlay shows live augment and item recommendations: follow the game window bounds/DPI/monitor, no focus stealing, hide when not applicable; Alt+Shift+F10 closes. No automated game input.
  - Overlay kept as `--overlay` and a button in the app; window bounds/DPI tracking not implemented.
- [x] User setup: Windows 11 x64, i7-13700F, 32 GB RAM, RTX 4060 Ti 16 GB, 3440x1440 monitor, prior 2560x1080 borderless configuration; detect runtime geometry rather than hardcoding. Local OCR sufficient; no GPU requirement.
- [x] Add a reliable startup command, setup/readme and troubleshooting: .NET 10 SDK, Chinese OCR capability, missing assets, API errors. UI tasks must not block; cancellation/disposal; actionable status.
- [x] Default normal TLS or independently verified certificate pin. Investigate Riot published root/custom trust with tests; one-shot diagnostic bypass remains explicitly diagnostic only, fixed loopback endpoint, no proxy/redirect, no API key. Never disable global TLS or reuse handler for cloud.
  - Not changed in this pass; the offline app does not use the Live Client API. Riot-root trust still to implement and test.

## P0 definition of done / acceptance

- [ ] Clean clone builds on Windows .NET 10; all existing and new tests pass in Windows CI.
  - Builds and all tests pass locally (Windows 11, .NET 10.0.405); CI workflow updated. GitHub CI run for this change: pending push.
- [x] From one documented command, offline app opens and processes a saved screenshot or synthetic fixture; no manual chaining of CLI probes.
- [x] User can confirm/correct recognized cards and record a prior choice; later analysis includes that confirmed choice and reports incomplete history correctly.
- [ ] Fake provider demonstrates end-to-end output; optional real API test by user, with measured usage. No AI request on repeated identical analysis.
  - Fake provider end to end and cache-hit verified (tests + UI smoke test). Real API run and measured usage pending (user).
- [ ] Actual Windows screenshot OCR is verified by user or authorized test environment; report limitations if not available. Do not mark completed solely from compilation.
  - Verified on this Windows machine with synthetic renders only; real screenshots pending (user).
- [x] No secrets, account identifiers, raw private screenshots, or local absolute user paths committed; no game memory/injection/automated input.
- [ ] Update README with exact launch/test commands, screenshots only if authorized, feature status, known blockers and scope. Provide commit/PR links and test evidence.
  - README updated (commands, status, blockers, scope). Commit/PR links: pending.

## P0.5 — live overlay (now in scope)
- [x] Detect an active Mayhem game via the Live Client API (mode KIWI); read champion, level, stats, items, both teams.
- [x] Capture the game window (Windows Graphics Capture or window BitBlt), detect the augment selection screen, run the existing recognizer, de-duplicate unchanged frames.
- [x] On new options, run the analyzer automatically (budgeted, cached) and show the recommended card plus short reasons in the overlay; one-click/hotkey to confirm the chosen card into session memory.
  - Evidence (2026-12-16): `LiveController`/`LiveAugmentTracker`/`LiveOverlay`/`GameWindow` (BitBlt of the client area while the game is in front, PerMonitorV2 DPI), Riot-root TLS for the local API. `LolAi.Tests` → 47 passed (live controller end to end with synthetic frames, TLS root check). Manual check at 3440x1440 with a stand-in game window: capture, placement, recognition, recommendation and the Alt+Shift+1 record worked. **Not yet run in a real Mayhem game** (needs the user). See docs/LIVE_OVERLAY.md.
- [x] Item recommendations from team compositions, augments and current items, using patch-specific mode item data (verify KIWI item IDs).
  - Evidence (2026-12-16): `ItemAdvisor` (rule pre-filter over Data Dragon map-12 completed items, provider ranks 3, validation, cache, budget); live overlay section + Alt+Shift+I; offline button. Tests: filter, scoring, advisor, validation, live refresh on augment confirm. **Gap:** no Mayhem-specific shop list in Riot/CommunityDragon data; 6-digit mode item variants excluded.

## P1 — after P0 works
- [x] Publish self-contained win-x64 app; test clean-machine startup, language capability dependency, checksum and release instructions. No installer that modifies trust settings.
  - `scripts/publish.ps1` → `publish/LolAi.Windows.exe` (self-contained single file, ~159 MB) + SHA-256 file; published exe passed `--smoke-test` locally. Clean-machine test not done.
- [ ] Expand offline fixtures and catalog localization coverage; robust error reporting and performance metrics.
- [ ] Expand live capture robustness (fullscreen, multi-monitor, DPI changes).

## P2 — defer
- [ ] Offline enemy threat/teamfight discussion with champion portraits.
- [ ] No voice, chat, post-game reports, accounts, persistent player history, mobile app or cloud backend.

## Coding-agent workflow (Codex or Claude Code)
1. Read this file, AGENTS.md/CLAUDE.md, README, existing code and CI. Verify current HEAD and working tree; do not overwrite user edits.
2. Work through P0 in dependency order, using a thin integrated vertical slice early. Implement multiple related tasks in one session; do not stop at planning or isolated scaffolding.
3. Run tests available in your environment; on non-Windows distinguish unexecuted Windows runtime tests from successful CI. Use mocks/synthetic data; do not ask for keys.
4. Commit coherent changes if authorized; avoid force push, unrelated refactors, unreviewed dependencies and storing secrets. For concurrent agents use separate branches/worktrees; never both edit main simultaneously.
5. Update this checklist only with actual evidence. Record tests, outstanding blockers, decisions and exact user launch instructions. Do not claim production readiness when acceptance criteria are unmet.
6. If a source/license/policy or real Windows test is blocked, mark it explicitly and complete other independent tasks. Never fabricate data.

## Commands
```powershell
dotnet run --project src/LolAi.Windows                       # integrated offline app (primary)
dotnet run --project src/LolAi.Tests                         # unit/integration/synthetic OCR tests (fake providers)
dotnet run --project src/LolAi.Probe -- --self-test
dotnet run --project src/LolAi.OcrProbe -- --self-test
dotnet run --project src/LolAi.OcrProbe -- --languages
dotnet run --project src/LolAi.OcrProbe -- <screenshot.png> [--dump]
dotnet run --project src/LolAi.Probe -- --catalog            # build/inspect patch catalog
dotnet run --project src/LolAi.AiProbe                       # one billable synthetic request (user key)
dotnet run --project src/LolAi.Windows -- --overlay          # static demo overlay
src\LolAi.Windows\bin\Release\net10.0-windows10.0.19041.0\LolAi.Windows.exe --overlay-preview out.png [background.png] [--reroll] [--manual]
```
API key configured locally; never request it in chat.

## Progress log

### 2026-12-16 — P0 vertical slice (Claude Code, branch `claude/p0-offline-mvp`)
Implemented: patch-pinned KIWI catalog (CommunityDragon 16.24, zh_MY primary + zh_CN/en_US aliases), safe downloader/cache, Data Dragon zh_MY champion/item names and ultimate facts, `LolAi.Recognition` (Windows OCR recognizer, multi-pass, manual region, icon dHash corroboration), session manual entry/correction, immutable de-identified `AnalysisContext`, `IAiProvider` (OpenAI Responses + deterministic fake), `AugmentAnalyzer` (validation, cache, coalescing, budget, usage, pricing), integrated WPF `AnalysisWindow` with demo scenario and smoke test, `LolAi.Tests`, CI update, docs.

Evidence (Windows 11, .NET 10.0.405, zh-Hans-CN OCR installed):
- `dotnet run --project src/LolAi.Tests` → `41 passed, 0 failed, 0 skipped`; synthetic OCR summary 27/27 titles exact, warm median ~0.13–0.23 s, max ~0.53 s.
- `dotnet run --project src/LolAi.Probe -- --self-test` → both PASS lines; `LolAi.OcrProbe --self-test` → PASS (fixture titles map to catalog IDs, icon geometry).
- `dotnet run --project src/LolAi.Probe -- --catalog` → `Catalog 16.24/kiwi/zh_my | content 16.24.8469498+branch.releases-16-24.content.release | realm 16.24.1 | 239 augments`; 158 fully resolved; 1 duplicate title (坚定不移).
- `LolAi.Windows.exe --smoke-test` → all PASS (catalog loaded, demo session, analysis rendered, cache hit with no new request, choice recorded, synthetic screenshot recognized).
- `LolAi.AiProbe` without key → clear missing-key error, exit 1. No real API call made.

Decisions: zh_MY is the primary locale (verified against fixture); icons corroborate but never veto an exact client-locale title; numbers in AI output absent from the input are flagged as warnings (not rejected); fake provider never ranks.

Follow-up (same day, after reviewing the user's Live Client field dump): fixed the demo provider treating "非终极技能" / "无法使用终极技能" as ultimate synergy (`EffectText.Ultimate`, tested). Added saved-`allgamedata` import: the `GameSession` parser now reads level, `championStats`, `abilities.R.abilityLevel`, player levels and allies, keyed by `rawChampionName` (the localized name may be garbled). These feed `AnalysisContext` stats, ultimate rank and a haste-based ultimate cooldown estimate. The import is for offline review only; IDs are not retained. Evidence: `LolAi.Tests` → 43 passed, 0 failed; Probe/OcrProbe self-tests PASS; UI smoke test PASS.

Follow-up 2 (same day): live overlay (steps 1–3), item recommendations (step 4), spell-calculation resolution (233/239 augments fully resolved, was 158), ultimate charge data from champion bins (Teemo R 3/4/5 charges, 35/30/25 s recharge), HUD false-positive guard (>= 2 cards in the middle band), live status log, self-contained publish script. Evidence: `LolAi.Tests` → 53 passed, 0 failed; Probe/OcrProbe self-tests PASS; UI smoke PASS (Debug, Release and the published exe); stand-in game window check of the full overlay (cards + recommendation + items) at 3440x1440.

Real OpenAI verification (2026-12-16, user's key, synthetic scenarios): `gpt-5.4-mini` available; `reasoning=low` with 300 tokens → incomplete (300/300 reasoning); `none` with 300 → incomplete; `none` with 800 → completed: 终极变革 > 笼中困兽 > 天界之身, 678 input / 384 output tokens. Items (`AiProbe --items`) → completed: 3 valid candidates, 1087 input / 122 output tokens. Defaults changed to reasoning `none`, 800 (augments) / 600 (items) output tokens.

Ultimate-frequency builds (Ashe, Teemo, Caitlyn, Jinx, Karthus): items now carry their ultimate passive text from Data Dragon (e.g. 猎魔者弩箭/实验海克斯板 30 ultimate haste, 恶念 20, 公理弧刃 refund); with the preference, role-fitting ultimate-haste items get the top bonus; champion-exclusive items are filtered. `LolAi.Probe --items <Champion>` shows the rule pre-selection (verified for all five on 16.24.1).

One-command app (default window starts the live overlay with OpenAI when a key is set; screenshot UI behind --offline); four-card screens (1-4 options, Alt+Shift+4, tests at 1920x1080 and 2560x1080); automatic pick recording from passive click detection while the selection screen is open (card body vs reroll area, hotkey correction within 90 s), unit-tested; real-game verification pending.

### 2026-12-17 — ultimate priority and build plans (Claude Code)
Owner decision: Ashe, Teemo, Caitlyn, Jinx, Karthus and Blitzcrank (added, id 53) put ultimate frequency first and ignore the enemy team. Augment guidance now ranks ultimate-frequency options first, then ultimate-effect options, then unrelated ones, with blockers last; enemies are dropped from both prompts. New `UltimatePlanner` builds full 6-slot routes from the role-fitting ultimate core (ultimate haste, refunds, cast triggers) plus the highest-haste filler and haste boots, one damage type per route (AD/AP/tank; a secondary Support tag adds no route), with a rank-3 cooldown projection `base × 100 / (100 + ability haste + ultimate haste)` from items only. Plans go to the item prompt; the 3 picks follow the chosen plan. Both prompts now ask the model to check each augment against the champion's kit and items. Fixed: tier-2 boots were excluded in real data because they "build into" Summoner's Rift–only boots.
Evidence: `LolAi.Tests` → 57 passed, 0 failed; Probe/OcrProbe self-tests PASS; Release UI smoke test PASS. `LolAi.Probe -- --items Ashe` → `猎魔者弩箭 + 实验海克斯板 + 公理弧刃 + 夺魄之镰 + 黑色切割者 + 爱欧尼亚之靴 | AH 70 UH 60 | 3级大招冷却约26.1秒（基础60秒）`; Blitzcrank → tank route ~9.1 s (base 20 s). Not verified in a real game or with a real model call.

### 2026-12-17 — augment knowledge pass (Claude Code)
Read all 239 augment texts. Implemented:
- **Ability augments (某技能):** 36 augments target a champion ability chosen at runtime (`{{SpellName}}`); kiwi.bin.json and champion bins have no champion→slot table (checked). The recognizer now keeps each card's description (`RecognizedCard.Body`); the live loop matches it to the champion's Q/W/E/R names from Data Dragon (OCR-tolerant substring edit distance, unique closest match, else unknown). Bread and Butter/Cheese/Jam are fixed Q/E/W (data values `QAbilityHaste`/`EAbilityHaste`/`WAbilityHaste`). Resolved slots replace 某技能 in prompts.
- **Ultimate classification:** `config/augment-ultimate.json` (28 entries: 14 frequency, 4 frequency-if-ultimate, 1 against-if-ultimate, 5 cast effect, 3 excludes, 1 blocks; unlisted ability augments default to effect-if-ultimate). Every number is checked against the loaded text (`LolAi.Probe -- --catalog` → 28 kept, 6 verified haste values, no warnings on 16.24). Labels go to both prompts and drive the rule ranking; confirmed augments' haste counts toward the plan cooldown projection.
- **Augment-linked items:** `config/augment-items.json` (4 quests, 8 upgrades; item IDs validated against map-12 items → 12 kept). Linked items are listed first, explained in the item prompt; quest items are forced into every ultimate plan. Upgrade_SwordOfBlossom is not linked (its item 4011 is not sold on map 12).
- **Champion kit:** passive and Q/W/E/R descriptions (70 chars each, ~270 chars) are now sent with augment requests.
Evidence: `LolAi.Tests` → 61 passed, 0 failed; Probe/OcrProbe self-tests PASS; Release UI smoke PASS. Real model (user's key, synthetic Ashe scenario, `LolAi.AiProbe`): augments completed, 1235 input / 509 output tokens, 终极变革 > 笼中困兽 > 天界之身; items (`--items`) completed, 1855 / 131 tokens, 猎魔者弩箭, 实验海克斯板, 公理弧刃.
Not verified: card-description OCR and slot resolution on real game screenshots; the offline screenshot window does not yet resolve ability slots (live overlay only).

### 2026-12-17 — near-infinite ultimate simulation and combos (Claude Code)
- `DataDragon.SpellTimingsAsync` / `SpellTiming`: Q/W/E/R cooldown, charges and recharge for every rank, from the CommunityDragon 16.24 champion bin. Checked values: Ashe E 2 charges with recharge 90/80/70/60/50 and R 100/80/60; Blitzcrank R 60/40/20; Jinx R 85/65/45; Caitlyn W charges with recharge 26–10 and R 90; Karthus R 200/180/160 and W 15; Teemo R 3/4/5 charges with recharge 35/30/25.
- `UltimateSimulator`: a 0.05 s cast loop that measures the mean gap between ultimates after a 60 s warm-up. It models Archmage (30% of the cast ability's base cooldown, or of its recharge for charge abilities, refunded to a random other ability), Ultimate Revolution (75 s), Ultimate Awakening (+30 UH; refreshes basics and gives +300 basic haste for 15 s, 20 s cooldown), Overloaded on R, and Mystic Punch (1.25 s per attack). Each modeled effect matches its zh_MY card text. `BestPlans` searches skill ranks and held-back abilities. `UltimateCombos.Search` evaluates all 232 combinations of up to 3 of the 12 modeled augments, in about 30 s per champion.
- `config/champion-combos.json`: 7 entries. Web sources (PeakBuild, aramgg, haidoulab, arammayhem) were read through the web-fetch agent; Tieba returned 403. Hexdata pages give only win-rate tables with no skill orders, so none of their numbers are used. Ashe's "E at rank 1" claim conflicts with the data and is recorded as a conflict: at 233 AH, E4 sustains the loop at about 1.5 s while E1 gives about 8.5 s. Jinx and Caitlyn have no web source, so they are marked simulated only. Karthus cannot reach a near-infinite ultimate (best about 15.6 s).
- Matching entries go to the augment prompt as `combos` (prompt `augment-live-v6`) and are loaded at startup with validation.
Assumptions that are not verifiable from data: which ability Archmage refunds (simulated three ways, which give different Ashe W/Q advice); Archmage's effect on charge abilities; Mystic Punch on R and its unexplained `MinCDR 0.5`.
Evidence: `dotnet run --project src/LolAi.Tests` → 63 passed, 0 failed. The new tests check the cooldown formula (60×100/200 = 30 s), ultimate-haste-only-on-R, the Archmage R↔E threshold near 233 AH, E4 beating E5 and E1, Revolution, Overloaded, Teemo charges (25 s), config validation and the prompt field.
Follow-up (same day): the web search found no source for Archmage's target rule. The League wiki says only "another, randomly selected ability", and one Chinese guide says refunds can land on abilities that are already off cooldown. With `--pool cd`, Ashe's best ranks become W0, Blitzcrank's Q3 W0 E0, and Caitlyn's Q0 W1 E0. The skill points in the config now say "do not level abilities you don't cast", which is equal or better under both rules. For Mystic Punch, the wiki says "remaining cooldowns of your abilities" and aramgg says this includes the ultimate. `MinCDR 0.5` appears to be left over from the older 20%-of-remaining version (Mobalytics).
Owner decisions (2026-12-17): Archmage refunds only abilities that are on cooldown (the default `--pool oncd`), and cooldown reduction acts on charge timers. Skill points reverted to "may level, do not cast in the loop".
Alternative playstyles: `champion-combos.json` now has 15 `kind: "alternative"` entries (verification `web+text`, sources required), covering Teemo (Ethereal Weapon E poison, Mystic Punch + Runaan's, Marksmage), Blitzcrank (Ethereal Weapon + Twin Fire passive zaps without casting R, Mystic Punch knock-ups), Karthus (Clown College, Phenomenal Evil + Eureka, Heavy Is The Crown + ADAPt), Caitlyn (Jeweled Gauntlet + Big Shot, Scopier Weapons, Draw Your Sword), Jinx (Tap Dancer, Urf's Champion) and Ashe (Jeweled Gauntlet, Heavy Is The Crown + ADAPt). Each mechanism was checked against zh_MY card and kit text. Ashe + Jeweled Gauntlet carries a conflict: her passive says her crits deal no extra damage. Not added: Porcupine for Ashe (its card triggers on damage taken, so the PeakBuild tip does not apply), Boom and the Bass + Purist (unverifiable claim), Back To Basics (disables the ultimate). The prompt (`augment-live-v7`) keeps ultimate frequency first and uses an alternative when no frequency card is offered or picks already lead there.
Evidence: `dotnet run --project src/LolAi.Tests` → 63 passed, 0 failed.
Strategy (owner decision 2026-12-17): near-infinite ultimate first, then a special playstyle, then the conventional best. The first two confirmed augments (start and level 7) set the direction, and later offers do not change it. `UltimateStrategy.Direction` sends this to the model as `strategy`. Each option with a modeled ultimate effect gets `ultimateProjection`: the simulated interval before and after taking it, at the player's live ability haste, item ultimate haste, R3 and best skill points (`augment-live-v8`). This lets the model tell a build-agnostic haste or refresh card (taken as a bonus) from a haste-hungry core card (switch only if it pays off at the current haste). Only the live overlay computes projections; the offline window does not pass spell timings. The rule mode (no key) does not use the direction.
Overlay: panel background lowered to about 60% opacity (alpha 150, was 225) with an outline on the text. Alt+Shift+H hides or shows it; it was already click-through and never takes focus. `LolAi.Windows.exe --overlay-preview out.png [background.png]` renders the panel over a screenshot or a bright synthetic scene. On the synthetic 1920×1080 scene, main lines are readable, grey secondary lines have weak contrast, and the panel covers about 7.5% of the screen.
Evidence: `dotnet run --project src/LolAi.Tests` → 64 passed (new: direction lock, third-round card does not change it, projection 26.1 s → 20.7 s with Recursion at 70 AH / 60 UH).
Offline removal (owner decision 2026-12-17: "离线的feature可以删掉"): deleted `AnalysisWindow.cs` (offline screenshot/JSON-import analysis UI), `Overlay.cs` (static demo overlay), `AssetCatalog.cs` (used only by the demo) and the `--offline`, `--overlay` and `--smoke-test` modes, plus the unused `AppServices.Pricing`. CI's UI smoke step now runs `--overlay-preview` and checks the PNG. The shared pipeline (catalog, OCR recognizer, session, analyzers, Probe/OcrProbe/AiProbe dev tools) is kept, because the live overlay uses it.
Glanceable overlay (owner: "尽量减少说明，直接给建议"): the panel shows "选 X" with the card icon, one reason of at most 24 characters, the other cards on one line, and items as one row of icons and names. Per-card strengths and trade-offs, status text and the hotkey hint are no longer shown. Width is 330 px; the preview panel is about 330×120 px on 1080p (was about 380×410). Prompts ask for at most 20 characters per field and a verdict-style `rankingBasis` that includes skill points (`augment-live-v9`), and item reasons of at most 12 characters (`items-v4`).
Not done: no dedicated skill-order field in the overlay; skill points reach the model only through `combos`.

### 2026-12-17 — token saving: AI items only on new augments, rule shortcut, components (Claude Code)

- Items (owner decision): the AI is asked only when a new augment is confirmed (or Alt+Shift+I). Game start, bought items and enemy changes use `ItemAdvisor.RuleAdvice` (no tokens): keeps the last picks still buyable, refills in rule order, and lets an enemy-driven counter item (top 3 only because of enemy items) replace the third pick. Enemy-profile refresh at most once a minute.
- Components: `ItemInfo.Parts` (recipe tree from Data Dragon `from`). Previous picks the player owns components of are "building": first in local advice, sent to the model as `building`, and put back first if a model answer drops them (`KeepBuilding`). Prompt `items-v10`.
- Attack priority comes from the rules at game start and stays fixed.
- Augments: `AugmentAnalyzer.RuleShortcut` answers without a request when exactly one card raises ultimate frequency (ultimate priority) or fits the build (otherwise) and all others are unrelated or worse, with no special-playstyle combos.
- OpenAI: `prompt_cache_key` = `lolai-<schema>` (static instructions first); cached input shown in the usage line. Verified accepted by the API: `dotnet run --project src/LolAi.AiProbe -- --items` → OK (input 2310, output 106).
- Evidence: `dotnet run --project src/LolAi.Tests` → 74 passed (new: local advice/refill/building, no AI call at game start, rule shortcut with no request).

### 2026-12-17 — second real-game test: owned items, advice churn, reroll split (Claude Code)

Second game (live.log from line 121): auto pick recording worked (4 of 4 real rounds), but advice changed every ~2 min, owned items were not excluded, and a reroll whose animation hid the cards for two frames was split into a fake unrecorded round 2 (all later rounds numbered +1, buttons shown all game).
- `DataDragon.Canonical`: mode copies (22xxxx/77xxxx) count as the same-named map-12 item; own item IDs now logged (`own=`) to confirm the real IDs next game.
- Refresh: own completed items/augments → now; enemy changes only as a team profile (AP/AD item thirds, armor/resist pairs, healers), at most every 4 min. Last unowned picks sent as `previous` (keep unless clearly changed); not part of the cache hash.
- A "new round" within 10 s of an unrecorded close that keeps all but one card is the same round (reroll). Record buttons hide 3 min after the close (hotkeys still work).
- Item reason line (`basis`, ≤30 字) shown under the items. Tactics = attack priority “集火 A > B > …”, set once per game (owner decision). Prompt `items-v9`.
- Evidence: `dotnet run --project src/LolAi.Tests` → 72 passed (new checks: canonical IDs, reroll after brief close, fixed attack-priority format).

### 2026-12-17 — first real-game test fixes: pick recording, item groups, boots, tactics (Claude Code)

Real Mayhem game (live.log): only 1 of 5 picks auto-recorded; round 5 showed 2 of 3 cards; item advice hit its 8-call cap by round 3; no boots; advice paired 多米尼克 + 致死宣告 + 黑色切割者 (one Last Whisper item allowed).
- Pick recording: a click anywhere in a card's column (title −12h … +14h) is a candidate; low clicks no longer clear it (a reroll clears it via the reroll event); click-to-close window 15 s. Rounds that close unrecorded get overlay buttons (one per card; window stops being click-through only while shown, still non-activating) and stay recordable after later rounds; correction buttons for 25 s after an auto record. Click position vs titles logged to live.log.
- Rounds with fewer than 3 cards save the frame locally to `%LOCALAPPDATA%/LolAi/frames` (max 6 per session, never uploaded) to diagnose the missed card.
- `config/item-groups.json`: one-of-a-kind groups from CommunityDragon 16.24 `items.cdtb.bin.json` (mMaxGroupOwnable): 九头蛇 (3 with Quest_UltraHydra), 最后耳语, 虚空穿透, 献祭, 女神之泪, 生命线, 保卫者, 咒刃, 法术护盾. Owned-group conflicts removed from candidates; a second pick from one group is replaced in rule order with a warning.
- Boots decided separately (`boots`: which pair or none + when), shown as a 鞋 row; tactics line (`tactics`: focus order) shown as ⚔ row; enemies carry localized names. Prompt `items-v6`.
- Budgets: augment analyses 24 per game (`LOLAI_MAX_CALLS`), item advice the same; item refresh on enemy-item changes every 120 s.
- Evidence: `dotnet run --project src/LolAi.Tests` → 72 passed, 0 failed (new: item groups/boots/tactics; manual buttons, late recording, reroll click); `LolAi.Windows --overlay-preview out.png --manual` renders boots, tactics and buttons readably.
- Not verified: the wider click area and the buttons in a real game; why round 5 lost a card (needs a saved frame).

### 2026-12-17 — augment fit, reroll advice, enemy-aware items (Claude Code)
Owner request: augment gaps 1, 2, 3, 5 and item gap 4 from the completeness review.
- **Build axes for every augment (gaps 1 and 3):** `config/augment-axes.json` hand-classifies all 239 KIWI augments from their zh_MY card text into AD, AP, CRIT, AS, SKILL, TANK, HEAL, MOVE, ALLY, ANY (universal) and SPECIAL (depends on a champion mechanic). Keyword matching was tried first and rejected: it left 81 augments unclassified and misread damage text such as "最大生命值的伤害" as tankiness. `ChampionProfile` derives the champion's main and secondary axes from the Data Dragon role tags plus its `info` attack/magic ratings (so a Marksman-tagged AP champion counts as AP). `AugmentAxes.Fit` labels each option 契合 / 部分契合 / 次要契合 / 通用 / 看英雄机制 / 无关 / 不契合. `champion.profile` and `options[].fit` go to the model (`augment-live-v10`). Without an ultimate preference, the rule provider ranks by fit. The loader drops unknown IDs and reports augments without a class.
- **Reroll advice (gap 2):** new required schema field `reroll` holds an offered card ID, or empty. The model names the worst card only when no option suits the champion or the locked ultimate direction. Validation rejects any card not on offer. The rule provider suggests a reroll when every card is unrelated or the wrong damage type, or when the ultimate direction is locked and no card relates to the ultimate. The overlay shows "↻ 都不理想，可重随 X". Per-slot rerolls are confirmed by the card text of 属性叠加再叠加 ("每个栏位获得1次额外重骰机会"). The number of rerolls left cannot be read, so it is not used.
- **Stale prompt text (gap 5):** "stats 来自赛后保存的对局数据" is now "stats 是当前对局的实时属性".
- **Enemy-aware items (item gap 4):** for champions without the ultimate preference, each enemy's magic/physical share comes from its Data Dragon attack/magic ratings, pulled toward the damage type of its completed items. Tanks count half. Stacked armor or magic resist items raise penetration. Two or more enemies with lifesteal, omnivamp or regeneration items raise anti-heal items, which are tagged by "重创" in the zh_MY description. The item prompt lists each enemy's completed items (`items-v5`). Enemy builds are part of the item refresh key, still limited to one refresh per 90 s. The six ultimate-priority champions still ignore the enemy team, as the owner decided.
Evidence: `dotnet run --project src/LolAi.Tests` → 71 passed, 0 failed (7 new in `BuildAxesTests`). `dotnet run --project src/LolAi.Probe -- --catalog` → `Build axes: 239/239 augments classified`, no warnings. Probe and OcrProbe self-tests PASS. `LolAi.Windows.exe --overlay-preview out.png --reroll` renders the reroll line on one line under 其次.
Not verified: fit labels and reroll advice with a real model call or in a real game. The axis classification is a judgment from card text, not measured performance.

Outstanding blockers: real screenshot OCR validation (user images), redistribution terms review, Riot-root TLS, overlay window tracking, GitHub CI run for this branch, P1/P2 items.
