using System.Text.Json;
using LolAi.Core;

namespace LolAi.Recognition;

// Manually calibrated offline screenshot layout (screenshot pixel coordinates, not game-window coordinates).
// Only used when an image has exactly the fixture's dimensions; never scaled to other sizes.
public sealed record FixtureCard(int VisibleIndex, PixelRect Title, PixelRect? Icon, string ExpectedTitle, bool ClippedRight);
public sealed record CardFixture(int SchemaVersion, int Width, int Height, FixtureCard[] Cards)
{
    static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static CardFixture Load(string path)
    {
        var fixture = JsonSerializer.Deserialize<CardFixture>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException("Empty fixture");
        if (fixture.SchemaVersion != 1 || fixture.Width <= 0 || fixture.Height <= 0 ||
            fixture.Cards is null || fixture.Cards.Length is 0 or > 4 ||
            fixture.Cards.Any(c => !c.Title.Fits(fixture.Width, fixture.Height) ||
                (c.Icon is { } i && !i.Fits(fixture.Width, fixture.Height)) || string.IsNullOrWhiteSpace(c.ExpectedTitle)))
            throw new InvalidDataException($"Invalid fixture geometry or title: {Path.GetFileName(path)}");
        return fixture;
    }

    public static CardFixture[] LoadDirectory(string directory) =>
        Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).Select(Load)]
            : [];
}
