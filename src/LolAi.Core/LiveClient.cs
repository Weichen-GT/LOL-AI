using System.Security.Cryptography;

namespace LolAi.Core;

public sealed class LiveClient : IDisposable
{
    private readonly HttpClient client;
    public LiveClient(string? sha256Pin = null, bool allowUnverifiedLoopbackDiagnostic = false)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        if (!string.IsNullOrWhiteSpace(sha256Pin))
        {
            var expected = Convert.FromHexString(sha256Pin.Replace(":", "").Replace(" ", ""));
            if (expected.Length != 32) throw new ArgumentException("Expected SHA-256 certificate fingerprint.");
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
                request.RequestUri is { Host: "127.0.0.1", Port: 2999, Scheme: "https" } &&
                cert is not null && DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() &&
                DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(expected, cert.GetCertHash(HashAlgorithmName.SHA256));
        }
        else if (allowUnverifiedLoopbackDiagnostic)
        {
            // Explicit one-shot diagnostic only, per Riot's local API documentation.
            // Never reuse this handler for cloud requests, credentials or other endpoints.
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
                request.RequestUri is { Host: "127.0.0.1", Port: 2999, Scheme: "https",
                    AbsolutePath: "/liveclientdata/allgamedata" } && cert is not null;
        }
        client = new HttpClient(handler) {
            BaseAddress = new Uri("https://127.0.0.1:2999/"),
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public async Task<GameSession> ReadAsync(CancellationToken token)
    {
        var json = await client.GetStringAsync("liveclientdata/allgamedata", token);
        return GameSession.Parse(json);
    }

    public void Dispose() => client.Dispose();
}
