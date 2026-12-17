using System.Net.Security;
using System.Security.Cryptography;

namespace LolAi.Core;

public sealed class LiveClient : IDisposable
{
    private readonly HttpClient client;
    public LiveClient(string? sha256Pin = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        if (!string.IsNullOrWhiteSpace(sha256Pin))
        {
            var expected = Convert.FromHexString(sha256Pin.Replace(":", "").Replace(" ", ""));
            if (expected.Length != 32) throw new ArgumentException("Expected SHA-256 certificate fingerprint.");
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
                request.RequestUri is { Host: "127.0.0.1", Port: 2999, Scheme: "https" } &&
                cert is not null && DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() &&
                DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(expected, cert.GetCertHash(HashAlgorithmName.SHA256));
        }
        client = new HttpClient(handler) {
            BaseAddress = new Uri("https://127.0.0.1:2999/"),
            Timeout = TimeSpan.FromSeconds(2)
        };
    }

    public async Task<GameSession> ReadAsync(CancellationToken token)
    {
        var json = await client.GetStringAsync("liveclientdata/allgamedata", token);
        return GameSession.Parse(json);
    }

    public void Dispose() => client.Dispose();
}
