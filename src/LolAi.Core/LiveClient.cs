using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LolAi.Core;

public enum LiveTlsMode { RiotRoot, Pinned, UnverifiedLoopback }

// Read-only client for the local Live Client Data API (https://127.0.0.1:2999). Fixed loopback
// endpoint, no proxy, no redirects, nothing sent but GET requests. Never reused for other hosts.
public sealed class LiveClient : IDisposable
{
    private readonly HttpClient client;
    public LiveTlsMode Mode { get; }

    public LiveClient(string? sha256Pin = null, bool allowUnverifiedLoopbackDiagnostic = false)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        if (!string.IsNullOrWhiteSpace(sha256Pin))
        {
            Mode = LiveTlsMode.Pinned;
            var expected = Convert.FromHexString(sha256Pin.Replace(":", "").Replace(" ", ""));
            if (expected.Length != 32) throw new ArgumentException("Expected SHA-256 certificate fingerprint.");
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
                IsLoopback(request.RequestUri) && cert is not null &&
                DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() && DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(expected, cert.GetCertHash(HashAlgorithmName.SHA256));
        }
        else if (allowUnverifiedLoopbackDiagnostic)
        {
            // Explicit opt-in only (LOLAI_RIOT_TLS=unverified-loopback or --local-diagnostic):
            // skips peer identity for the fixed loopback endpoint. Read-only GETs, no credentials.
            Mode = LiveTlsMode.UnverifiedLoopback;
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, _) => IsLoopback(request.RequestUri) && cert is not null;
        }
        else
        {
            Mode = LiveTlsMode.RiotRoot;
            var root = RiotRootCertificate.Load();
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
                IsLoopback(request.RequestUri) && cert is not null && ValidatesToRiotRoot(cert, root, errors);
        }
        client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://127.0.0.1:2999/"),
            Timeout = TimeSpan.FromSeconds(3)
        };
    }

    public static LiveClient FromEnvironment() => new(
        Environment.GetEnvironmentVariable("LOLAI_RIOT_CERT_SHA256"),
        string.Equals(Environment.GetEnvironmentVariable("LOLAI_RIOT_TLS"), "unverified-loopback", StringComparison.OrdinalIgnoreCase));

    static bool IsLoopback(Uri? uri) =>
        uri is { Host: "127.0.0.1", Port: 2999, Scheme: "https" } && uri.AbsolutePath.StartsWith("/liveclientdata/", StringComparison.Ordinal);

    // Chain must end at Riot's published root. The game certificate is issued for a host name
    // rather than 127.0.0.1, so only a name mismatch is tolerated, and only on loopback.
    public static bool ValidatesToRiotRoot(X509Certificate2 cert, X509Certificate2 root, SslPolicyErrors errors)
    {
        if ((errors & ~(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)) != 0) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (!chain.Build(cert)) return false;
        var anchor = chain.ChainElements[^1].Certificate;
        return anchor.GetCertHashString(HashAlgorithmName.SHA256).Equals(RiotRootCertificate.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<GameSession> ReadAsync(CancellationToken token)
    {
        var json = await client.GetStringAsync("liveclientdata/allgamedata", token);
        return GameSession.Parse(json);
    }

    public void Dispose() => client.Dispose();
}
