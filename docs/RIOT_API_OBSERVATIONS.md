# Local API diagnostic observations

A Windows NA Mayhem diagnostic succeeded with the explicit one-shot loopback diagnostic flag. This is a connectivity test, not authorization to enable live personalized advice.

- Observed gameMode: KIWI; Map12; mapNumber 12.
- All ten champions, team assignment, active-player identity matching, gold, time and item IDs were read successfully.
- Localized names may not match the desired Simplified Chinese dictionary (e.g. 汎). Resolve champions by raw stable identifiers when available; do not infer English names from localized display strings.
- Mode-specific item IDs may differ from standard item IDs. Preserve raw IDs; verify against patch- and mode-specific assets rather than strip prefixes.
- Augment fields and raw champion keys in the actual response still need verification. Synthetic regression tests do not establish the presence of those fields in real matches.
- Do not retain account identifiers or raw responses. The full diagnostic data stays local.
- Normal TLS validation still needs verification before routine operation.

No live AI decision features are enabled.
