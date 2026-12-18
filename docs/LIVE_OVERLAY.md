# Live overlay (实时悬浮框)

```powershell
publish\LolAi.Windows.exe      # (or dotnet run --project src/LolAi.Windows) starts the overlay automatically
```

The overlay uses OpenAI when `OPENAI_API_KEY` is set (starting the app is the opt-in), otherwise the free rule-based mode. No screenshots are needed; it watches the game window itself.

## What happens during a game

1. Every 2 s the app reads `https://127.0.0.1:2999/liveclientdata/allgamedata`. That gives your champion (`rawChampionName`), level, ability haste and other stats, ultimate rank, items and both teams. Recognition only runs in Mayhem (`gameMode` KIWI). A new game (different champion, or the game clock going backwards) starts a fresh in-memory session.
2. While the League window (`League of Legends` process) is in front, its client area is copied from the screen about once a second. Unchanged frames are skipped using a 32x18 thumbnail comparison. Otherwise the existing recognizer looks for augment card titles.
3. Cards count only when every visible card is recognized confidently. A new set opens a round; a changed set while the screen stays open is a reroll of the same round. Every new or rerolled set triggers one automatic analysis, limited by the per-game budget and the result cache.
4. The overlay sits at the top-right of the game client area, about 12 % down. It shows **推荐** (the top-ranked card and the reason), each card's rank and a short synergy or trade-off line, and warnings. It is click-through, never takes focus, is hidden while the game is not in front, and is excluded from screen capture where Windows supports it.
5. **出装建议**: the next 3 items, chosen from the map-12 completed items. Candidates are pre-filtered by your role, the enemy damage profile, your augments and your ultimate preference. Advice refreshes automatically when the enemies, your completed items or your recorded augments change; Alt+Shift+I forces a refresh. It has its own per-game request budget and cache.
6. **Automatic pick recording:** while the selection screen is open, the app passively reads the primary mouse button state and cursor position (`GetAsyncKeyState`/`GetCursorPos`, about every 25 ms). It installs no hook and sends no input. A click on a card's body followed by the screen closing within 8 s records that card ("已自动记录…"). Clicks in the reroll-button area below the cards are ignored, and a reroll clears any pending click. If the app recorded the wrong card, press **Alt+Shift+1/2/3/4** (counted from the left) within 90 s to correct it. If no click was seen (e.g. you picked with the keyboard), the overlay asks for the hotkey. Unrecorded rounds make later analyses say that history is incomplete.

A screen counts as an augment selection only when at least 2 card titles are found in the middle band of the window, so a single augment name in a tooltip or scoreboard is ignored. Status lines are written to `%LOCALAPPDATA%\LolAi\live.log` (no player names or images) for troubleshooting.

Hotkeys: Alt+Shift+1–4 record the pick · Alt+Shift+I refresh items · Alt+Shift+S save the current game frame to `Pictures\LolAi` (local only; useful for calibration) · Alt+Shift+F10 close the overlay.

## Requirements and limits

- Borderless or windowed display mode. Exclusive fullscreen can produce black captures.
- Simplified Chinese OCR installed (docs/OCR_SETUP.md).
- TLS: the local API is validated against Riot's published root certificate (embedded; SHA-256 `CA8C9D32…4E A3`). If your client's certificate does not validate, the app says so. Set `LOLAI_RIOT_TLS=unverified-loopback` to skip identity checks for the fixed `127.0.0.1:2999` endpoint only.
- Never reads game memory, injects, hooks the game or sends input. Account names and Riot IDs are only used to find "self" and are not kept or sent.

## Verification status

- Unit and integration tests (`LolAi.Tests`) drive the controller with synthetic frames. Covered: detect → analyze → reroll → close → hotkey record → next round → new-game reset; non-Mayhem and no-game cases; the TLS root check.
- Checked on Windows 11 at 3440x1440 against a stand-in game window showing a synthetic screenshot: real BitBlt capture, top-right placement, recognition, rule recommendation, item advice with icons, and the Alt+Shift+1 hotkey all worked. Commands used:
  ```powershell
  $env:LOLAI_GAME_PROCESS="LolAi.Windows"; $env:LOLAI_LIVE_FAKE_GAME="Ashe"; $env:LOLAI_OVERLAY_CAPTURABLE="1"
  dotnet run --project src/LolAi.Windows -- --live
  dotnet run --project src/LolAi.Windows -- --fake-game <synthetic.png>
  ```
  These `LOLAI_*` variables are development hooks only.
- **Not yet verified in a real Mayhem game**: real card art and fonts, actual TLS certificate validation, overlay position relative to the native HUD, and exclusive fullscreen.
