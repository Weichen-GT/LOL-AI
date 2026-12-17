# AI analysis setup (offline, optional)

The app works without a key: OCR, catalog display and the 演示 (deterministic, rule-based, not AI) provider need none. The OpenAI provider is used only when you select it, tick the consent box and click 分析. Each click makes at most one request. There are no retries and no polling.

## Configure (current PowerShell session only)

```powershell
$secret = Read-Host "OpenAI API key" -AsSecureString
$env:OPENAI_API_KEY = [System.Net.NetworkCredential]::new("", $secret).Password
Remove-Variable secret
$env:LOLAI_OPENAI_MODEL = "gpt-5.4-mini"        # optional; default gpt-5.4-mini (availability unverified)
$env:LOLAI_OPENAI_REASONING = "low"             # optional; "none-sent" omits the reasoning parameter
$env:LOLAI_MAX_OUTPUT_TOKENS = "300"            # optional; 64–4000
$env:LOLAI_MAX_CALLS = "12"                     # optional per-session request budget
# Optional cost estimate, only with prices you verified yourself (USD per 1M tokens):
# $env:LOLAI_PRICE_INPUT_PER_MTOK = "..."; $env:LOLAI_PRICE_CACHED_INPUT_PER_MTOK = "..."; $env:LOLAI_PRICE_OUTPUT_PER_MTOK = "..."
dotnet run --project src/LolAi.Windows
```

Clear the key when done: `Remove-Item Env:OPENAI_API_KEY`. Never put the key in GitHub, source, screenshots, chat or logs.

## One-shot synthetic API check

```powershell
dotnet run --project src/LolAi.AiProbe
```

This makes one billable request with a synthetic Ashe scenario. It uses the app's own provider, prompt, strict JSON schema and validation, and prints the status, input, cached, output and reasoning tokens, and the parsed result.

## Request details

- `POST https://api.openai.com/v1/responses` with `store=false` and `max_output_tokens` (default 300). Uses a strict `json_schema` text format and `reasoning.effort` if configured. The timeout is 30 s, with cancellation, no redirects and no retries.
- Input: compact JSON of about 800–900 characters. It contains the catalog version, round, champion key and name, ultimate name, cooldown and charges (Data Dragon), level, champion stats (ability haste, AP, AD, attack speed, crit, health, resists, move speed) and ultimate rank from an imported saved game file, an ultimate cooldown estimate (base × 100/(100+haste); excludes ultimate-specific haste, resets and charges, and is omitted for charge-based ultimates), ally and enemy champion keys, raw item IDs, confirmed earlier augments with their effects, the offered options with effects and `effectComplete` flags, history completeness, the preference guidance and up to 200 characters of notes. It never contains account names, Riot IDs, screenshots or conversation history. The app's 预览发送内容 button shows the exact text.
- Output is validated: one entry per offered ID with no unknown, duplicate or missing IDs. The ranking must be empty or include every option. `insufficientData` cannot be combined with a ranking, and field lengths are bounded. Numbers not present in the input are flagged as possibly inaccurate.
- Identical input (canonical hash of the catalog version, model, prompt version and context) is served from an in-memory cache of 32 entries, with no request. Identical concurrent requests are coalesced. When a reroll or new choice makes a result stale, the result is discarded.
- Errors are reported, never retried. 401 means an invalid key. 403/404 means project or model access. 429 means quota, rate or billing. A timeout, an incomplete `max_output_tokens` response (raise the limit or lower the reasoning effort), a refusal or malformed output are each reported too. Failed responses still count their reported usage.

## Status

Mocked tests cover all of the above. A real request with your key has **not** been run in this repository's verification. Please run `LolAi.AiProbe` once and record the reported usage in TODO.md. `store=false` requests that no response object is stored; it does not guarantee zero provider retention.
