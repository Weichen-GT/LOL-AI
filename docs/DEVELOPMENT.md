# Development

## Run on Windows 11
Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0. Then, from a PowerShell terminal in the repository root:

```powershell
dotnet run --project src/LolAi.Windows          # live helper + overlay
dotnet run --project src/LolAi.Tests            # test suite
```

## Projects

| Project | Target | Purpose |
| --- | --- | --- |
| `LolAi.Core` | net10.0 | Catalog builder/store, safe downloader, Data Dragon names, session, analysis context, AI providers/analyzer, pixel utilities, Live Client parser |
| `LolAi.Recognition` | net10.0-windows10.0.19041.0 | Windows OCR screenshot recognizer, fixture loader, image decoding |
| `LolAi.Windows` | WPF | Live helper window + top-right overlay (default), `--overlay-preview` render check, `--fake-game` stand-in window |
| `LolAi.Tests` | WPF console | Dependency-free test harness, including synthetic screenshot rendering |
| `LolAi.Probe` | net10.0 | Live Client parser self-test, `--catalog`, Practice Tool diagnostic |
| `LolAi.OcrProbe` / `LolAi.AiProbe` | CLI | Recognition report on a local image / one synthetic OpenAI request |

## Troubleshooting

- **"OCR 不可用" / OCR tests SKIP**: install the Simplified Chinese OCR capability (docs/OCR_SETUP.md).
- **"无法获取完整海克斯资料"**: no network on the first run, or a CommunityDragon outage. The app falls back to the 12-entry excerpt. Retry when online; the catalog is then cached per patch under `%LOCALAPPDATA%\LolAi\catalog`. Delete that folder to force a rebuild.
- **"版本未确认"**: the NA patch could not be fetched, so the newest cached patch is used. Check the result against your client.
- **Champion list empty**: Data Dragon is unreachable. Type the English key (e.g. `Ashe`) instead.
- **OpenAI errors**: see docs/AI_SETUP.md. 401 means the key, 403/404 the model or project, and 429 quota or rate limits. An incomplete response means the output token limit.
- **Missing SDK**: `dotnet --version` must report 10.x.

## Local API diagnostic (separate)
In Practice Tool only, run:
```powershell
dotnet run --project src/LolAi.Probe
```
This makes a single local HTTPS request to port 2999. It prints only the mode, time, gold, champions, team and item IDs. TLS validation is on by default. The optional SHA-256 leaf pin (`LOLAI_RIOT_CERT_SHA256`) applies only to the fixed loopback endpoint. `--local-diagnostic` is an explicit one-shot bypass for that endpoint only (docs/RIOT_TLS.md). Riot-root-based trust is not yet implemented.

## Next milestones
1. Verify OCR on real full-resolution selection screenshots and the original 716x855 fixture; add calibrated fixtures for any failures.
2. Run one real OpenAI request and record usage and cost.
3. Live overlay: track the game window bounds/DPI, auto-detect the augment screen, show augment and item recommendations (TODO.md P0.5).
4. P1: self-contained win-x64 publish and release instructions.

## References
- Riot Game Client API: https://developer.riotgames.com/docs/lol#game-client-api_live-client-data-api
- Data Dragon: https://developer.riotgames.com/docs/lol#data-dragon
- CommunityDragon: https://communitydragon.org/ (catalog sources: docs/CATALOG.md)
- No third-party project source was copied.
