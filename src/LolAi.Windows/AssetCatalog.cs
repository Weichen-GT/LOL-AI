using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace LolAi.Windows;

internal sealed class AssetCatalog
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    static readonly string Cache = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LolAi", "assets");
    readonly Dictionary<string, (string Name, string File)> champions = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, (string Name, string File)> items = new();
    public string Version { get; private set; } = "";

    public async Task LoadAsync(CancellationToken ct)
    {
        using var realm = JsonDocument.Parse(await Http.GetStringAsync("https://ddragon.leagueoflegends.com/realms/na.json", ct));
        var version = realm.RootElement.GetProperty("v").GetString() ?? "";
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+$")) throw new InvalidDataException("Invalid patch.");
        var prefix = $"https://ddragon.leagueoflegends.com/cdn/{version}/data/zh_CN/";
        using var c = JsonDocument.Parse(await GetAsync(version, "champion.json", prefix + "champion.json", ct));
        using var i = JsonDocument.Parse(await GetAsync(version, "item.json", prefix + "item.json", ct));
        foreach (var p in c.RootElement.GetProperty("data").EnumerateObject())
        {
            var value = (p.Value.GetProperty("name").GetString() ?? p.Name,
                p.Value.GetProperty("image").GetProperty("full").GetString() ?? "");
            champions[p.Name] = value;
            champions[value.Item1] = value;
        }
        foreach (var p in i.RootElement.GetProperty("data").EnumerateObject())
            if (int.TryParse(p.Name, out var id))
                items[id] = (p.Value.GetProperty("name").GetString() ?? p.Name,
                    p.Value.GetProperty("image").GetProperty("full").GetString() ?? "");
        Version = version;
    }

    public (string Name, string File) Champion(string raw, string fallback)
    {
        const string prefix = "game_character_displayname_";
        var key = raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? raw[prefix.Length..] : raw;
        return champions.TryGetValue(key, out var value) || champions.TryGetValue(fallback, out value)
            ? value : (fallback, "");
    }

    public (string Name, string File) Item(int id) => items.TryGetValue(id, out var value)
        ? value : ($"Item {id}", "");

    public async Task<BitmapImage?> IconAsync(string kind, string name, CancellationToken ct)
    {
        if (Version.Length == 0 || (kind != "champion" && kind != "item") ||
            !Regex.IsMatch(name, @"^[A-Za-z0-9_]+\.png$")) return null;
        var bytes = await GetAsync(Version, $"{kind}-{name}",
            $"https://ddragon.leagueoflegends.com/cdn/{Version}/img/{kind}/{name}", ct);
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    static async Task<byte[]> GetAsync(string version, string file, string url, CancellationToken ct)
    {
        var dir = Path.Combine(Cache, version);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, file);
        if (File.Exists(path)) return await File.ReadAllBytesAsync(path, ct);
        var bytes = await Http.GetByteArrayAsync(url, ct);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, path, true);
        } finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return bytes;
    }
}
