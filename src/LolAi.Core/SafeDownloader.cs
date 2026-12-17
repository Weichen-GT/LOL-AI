using System.Net;
using System.Text.RegularExpressions;

namespace LolAi.Core;

// Bounded HTTPS downloads from an explicit host/path allowlist, with atomic cache writes.
// The HttpClient is injected; production handlers must disable redirects.
public sealed class SafeDownloader(HttpClient http)
{
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    static readonly (string Host, Regex Path)[] Allowed =
    [
        ("ddragon.leagueoflegends.com", new(@"^/(realms/na\.json|cdn/\d+\.\d+\.\d+/(data/[a-z]{2}_[A-Z]{2}/[A-Za-z0-9_]+(/[A-Za-z0-9_]+)?\.json|img/(champion|item)/[A-Za-z0-9_]+\.png))$")),
        ("raw.communitydragon.org", new(@"^/\d+\.\d+/(content-metadata\.json|game/maps/modespecificdata/kiwi\.bin\.json|game/[a-z]{2}_[a-z]{2}/data/menu/en_us/lol\.stringtable\.json|game/data/characters/[a-z0-9]+/[a-z0-9]+\.bin\.json|plugins/rcp-be-lol-game-data/global/(default|[a-z]{2}_[a-z]{2})/v1/(cherry-augments|augment-lists)\.json|game/assets/ux/(cherry|kiwi)/augments/icons/[a-z0-9_]+\.png)$"))
    ];

    public static bool IsAllowed(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.UserInfo) && Allowed.Any(a =>
            string.Equals(uri.Host, a.Host, StringComparison.OrdinalIgnoreCase) && a.Path.IsMatch(uri.AbsolutePath));

    public async Task<byte[]> GetBytesAsync(Uri uri, long maxBytes, CancellationToken ct)
    {
        if (!IsAllowed(uri)) throw new InvalidOperationException($"Download blocked: {uri.Host}{uri.AbsolutePath} is not an allowed source.");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} for {uri.AbsolutePath}", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"Download exceeds {maxBytes} bytes: {uri.AbsolutePath}");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException($"Download exceeds {maxBytes} bytes: {uri.AbsolutePath}");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public async Task<byte[]> GetCachedAsync(Uri uri, string cachePath, long maxBytes, CancellationToken ct)
    {
        if (File.Exists(cachePath)) return await File.ReadAllBytesAsync(cachePath, ct);
        var bytes = await GetBytesAsync(uri, maxBytes, ct);
        await WriteAtomicAsync(cachePath, bytes, ct);
        return bytes;
    }

    public static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Production client: no redirects, no cookies, bounded timeout. Never shared with the local Riot API.
    public static HttpClient CreateClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = TimeSpan.FromSeconds(120) };
}
