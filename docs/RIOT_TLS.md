# Riot local TLS troubleshooting

Riot documents that its local game client API uses self-signed certificates:
https://developer.riotgames.com/docs/lol#game-client-api_root-certificate-ssl-errors

In Practice Tool, test the endpoint:

```powershell
curl.exe -k https://127.0.0.1:2999/liveclientdata/gamestats
dotnet run --project src/LolAi.Probe -- --local-diagnostic
```

The diagnostic flag is explicit and temporary. It skips peer identity validation only for the fixed local allgamedata endpoint, with proxies and redirects disabled. No API key is sent and no system trust settings are changed. It cannot establish the peer identity; do not use for routine operation. An existing certificate pin takes precedence. Default operation uses normal TLS validation or an independently verified SHA-256 leaf pin via LOLAI_RIOT_CERT_SHA256.

Riot also publishes a root certificate at https://static.developer.riotgames.com/docs/lol/riotgames.pem. Prefer validated TLS for routine integration; the root-based trust implementation and actual game certificate compatibility remain to be tested. Do not install unknown certificates or disable TLS verification globally.

The API diagnostic is separate from the offline overlay and OpenAI probe.
