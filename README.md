# LOL-AI (Mayhem AI)

Local-first Windows companion for League of Legends ARAM Mayhem. NA game data, Simplified Chinese display, compact top-right text and icon overlay.

## V1
- Recognize augment cards and compare their effects and synergies.
- Equipment references with localized names and icons; offline build-order analysis.
- Enemy champion portraits and threat references; offline target-priority analysis.
- Automatic match detection and temporary session context.
- No chat, voice, reports, accounts, persistent player history or backend service.

## Implementation
C# / .NET WPF, Riot Live Client Data API, Windows Graphics Capture, Chinese OCR, patch-specific Data Dragon and CommunityDragon assets, and interchangeable AI provider.

First milestone: read-only overlay, API polling and synthetic demo. Capture layout remains configurable pending in-game video settings.

## Policy and privacy
No game memory reads, injection, automated input, hidden information or augment win rates. Live personalized decision instructions remain disabled pending Riot policy confirmation. See [Riot developer policy](https://developer.riotgames.com/docs/lol).

Never commit API keys, raw screenshots, player identifiers or machine-specific configuration.
