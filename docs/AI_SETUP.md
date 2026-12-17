# AI analysis setup (offline, optional)

The app works without a key: OCR, catalog display and the 演示 (deterministic, rule-based, not AI) provider need none. The OpenAI provider is used only when you select it, tick the consent box and click 分析. Each click makes at most one request. There are no retries and no polling.

## Configure (current PowerShell session only)

```powershell
$secret = Read-Host "OpenAI API key" -AsSecureString
$env:OPENAI_API_KEY = [System.Net.NetworkCredential]::new("", $secret).Password
Remove-Variable secret
$env:LOLAI_OPENAI_MODEL = "gpt-5.4-mini"        # optional; default gpt-5.4-mini (verified available 2026-12-16)
$env:LOLAI_OPENAI_REASONING = "none"            # optional; default none. "low" spent all 300 tokens on reasoning; "none-sent" omits the parameter
$env:LOLAI_MAX_OUTPUT_TOKENS = "800"            # optional; 64–4000 (default 800; a 3-option answer needs ~400)
$env:LOLAI_MAX_CALLS = "12"                     # optional per-session request budget
# Optional cost estimate, only with prices you verified yourself (USD per 1M tokens):
# $env:LOLAI_PRICE_INPUT_PER_MTOK = "..."; $env:LOLAI_PRICE_CACHED_INPUT_PER_MTOK = "..."; $env:LOLAI_PRICE_OUTPUT_PER_MTOK = "..."
dotnet run --project src/LolAi.Windows
```

Clear the key when done: `Remove-Item Env:OPENAI_API_KEY`. Never put the key in GitHub, source, screenshots, chat or logs.

## One-shot synthetic API check

```powershell
dotnet run --project src/LolAi.AiProbe            # augment recommendation
dotnet run --project src/LolAi.AiProbe -- --items # item recommendation (real Data Dragon items)
```

Each command makes one billable request with a synthetic Ashe scenario. It uses the app's own provider, prompt, strict JSON schema and validation, and prints the status, input, cached, output and reasoning tokens, and the parsed result.

## Request details

- `POST https://api.openai.com/v1/responses` with `store=false` and `max_output_tokens` (default 800 for augments, 600 for items). Uses a strict `json_schema` text format and `reasoning.effort` if configured. The timeout is 30 s, with cancellation, no redirects and no retries.
- Input: compact JSON of about 800–900 characters. It contains the catalog version, round, champion key and name, ultimate name, cooldown and charges (Data Dragon), level, champion stats (ability haste, AP, AD, attack speed, crit, health, resists, move speed) and ultimate rank from an imported saved game file, an ultimate cooldown estimate (base × 100/(100+haste); excludes ultimate-specific haste, resets and charges, and is omitted for charge-based ultimates), ally and enemy champion keys, raw item IDs, confirmed earlier augments with their effects, the offered options with effects and `effectComplete` flags, history completeness, the preference guidance and up to 200 characters of notes. It never contains account names, Riot IDs, screenshots or conversation history. The app's 预览发送内容 button shows the exact text.
- Output is validated: one entry per offered ID with no unknown, duplicate or missing IDs. The ranking must be empty or include every option. `insufficientData` cannot be combined with a ranking, and field lengths are bounded. Numbers not present in the input are flagged as possibly inaccurate.
- Identical input (canonical hash of the catalog version, model, prompt version and context) is served from an in-memory cache of 32 entries, with no request. Identical concurrent requests are coalesced. When a reroll or new choice makes a result stale, the result is discarded.
- Errors are reported, never retried. 401 means an invalid key. 403/404 means project or model access. 429 means quota, rate or billing. A timeout, an incomplete `max_output_tokens` response (raise the limit or lower the reasoning effort), a refusal or malformed output are each reported too. Failed responses still count their reported usage.

## Status (real API, 2026-12-16)

`dotnet run --project src/LolAi.AiProbe` and `-- --items`, with the user's key and synthetic Ashe scenarios:

| Request | Settings | Result | Usage |
| --- | --- | --- | --- |
| Augments | reasoning `low`, 300 tokens | incomplete: all 300 output tokens were reasoning | 678 in / 300 out |
| Augments | reasoning `none`, 300 tokens | incomplete: the Chinese JSON answer needs ~400 tokens | 678 in / 300 out |
| Augments | reasoning `none`, 800 tokens | OK: 终极变革 > 笼中困兽 > 天界之身, reasons grounded in catalog text, no flagged numbers | 678 in / 384 out |
| Items | reasoning `none`, 600 tokens | OK: 芮兰飓风箭, 夺魄之镰, 猎魔者弩箭 (crit/attack speed + haste for ultimate frequency) | 1087 in / 122 out |

The defaults are therefore `reasoning=none`, 800 output tokens for augments and 600 for items. The measured latency was a few seconds per request. Costs depend on your account's prices. Set `LOLAI_PRICE_*` to see estimates; no prices are hardcoded. `store=false` requests that no response object is stored; it does not guarantee zero provider retention.
