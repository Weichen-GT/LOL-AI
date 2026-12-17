# Development

## Run on Windows 11
Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0.
From a PowerShell terminal in the repository root:

```powershell
dotnet build src/LolAi.Windows/LolAi.Windows.csproj
dotnet run --project src/LolAi.Probe -- --self-test
dotnet run --project src/LolAi.Windows
```

The overlay is an offline demo, not connected to a match. It is click-through and uses the primary work area. Close using Alt+Shift+F10 or the taskbar. NA patch assets are fetched from Riot Data Dragon and cached in LocalAppData/LolAi/assets. If fetching fails, text stays available.

## Local API diagnostic
In Practice Tool only, run:
```powershell
dotnet run --project src/LolAi.Probe
```
The probe makes a single local HTTPS request to port 2999; it prints only match mode, time, gold, champions, team and item IDs, not account identifiers. No API key is required. TLS validation is enabled by default. If the local game uses an untrusted certificate, configure a separately verified SHA-256 leaf certificate fingerprint in the local environment variable LOLAI_RIOT_CERT_SHA256; do not disable verification globally or commit certificates. The optional pin is restricted to the fixed loopback endpoint. The correct certificate trust setup still needs testing on Windows.

## Next milestones
1. Verify compilation, overlay positioning, close shortcut and Practice Tool probe on Windows.
2. Implement window-specific Windows Graphics Capture with an adjustable region. Use relative game-client bounds and DPI, never monitor-wide assumptions. Actual game resolution and window mode remain unconfirmed.
3. Collect synthetic or recorded Chinese augment selection fixtures; implement OCR, ID mapping, confidence thresholds, reroll deduplication and selection confirmation.
4. Ingest patch-specific bilingual augment data from CommunityDragon; validate against actual NA Chinese client screenshots. Data Dragon is used for champion and item icons now, not augment data. A realm patch may differ from an active match; reject mismatched versions.
5. Add event-driven, structured analysis for offline scenarios; separate static reference features from live personalized decisions and obtain Riot policy clarification before enabling the latter. No chat, voice, post-match reports or game input automation.

## References
- Riot Game Client API: https://developer.riotgames.com/docs/lol#game-client-api_live-client-data-api
- Data Dragon: https://developer.riotgames.com/docs/lol#data-dragon
- CommunityDragon: https://communitydragon.org/
- Counterbuild and Mayhem Advisor: architectural references only; review their source and licenses before any reuse. No third-party project source was copied in this milestone.

## Testing status
Initial source only. Windows execution and compile verification have not yet been performed. This is not a completed ARAM Mayhem advisor.
