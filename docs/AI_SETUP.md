# OpenAI API setup (offline test)

The Windows overlay is currently a synthetic demo. This separate console program verifies the OpenAI Responses API with one synthetic prompt. It does not capture screenshots, read a live game, send player data, or run automatically. The overlay does not yet use its output.

1. Create a project API key at https://platform.openai.com/api-keys.
2. Configure API billing at https://platform.openai.com/settings/organization/billing/overview.
3. From PowerShell in the repository root, enter your key without echoing it:

```powershell
$secret = Read-Host "OpenAI API key" -AsSecureString
$env:OPENAI_API_KEY = [System.Net.NetworkCredential]::new("", $secret).Password
Remove-Variable secret
$env:LOLAI_OPENAI_MODEL = "gpt-5.4-mini"
dotnet run --project src/LolAi.AiProbe
```

The environment variable applies only to the current PowerShell process and its children. Clear it when finished:

```powershell
Remove-Item Env:OPENAI_API_KEY
```

Never put the key in GitHub, source code, screenshots, chat or logs. API billing is separate from ChatGPT subscription billing. This test makes one billable request, with a 300-token output cap, 45-second timeout and no retries. The model is configurable. `store=false` requests no stored response object; it is not a guarantee of zero provider retention.

## Launch the overlay

```powershell
dotnet run --project src/LolAi.Windows
```

Close with Alt+Shift+F10. No API key is required for the overlay demo.

## Troubleshooting
- HTTP 401: invalid API key.
- HTTP 403/404: project permissions or model availability.
- HTTP 429: quota, rate limit or billing.
- Missing SDK: install .NET 10 SDK.

## Next steps
Extract the provider into a shared library, add mocked response tests, verified patch knowledge, structured results and an offline evaluation harness. Live personalized recommendations remain disabled pending Riot policy confirmation. This probe has not yet been tested against a real API key.

Docs: https://developers.openai.com/api/docs/quickstart
