using System.Text;
using LolAi.Core;
using LolAi.Recognition;

Console.OutputEncoding = Encoding.UTF8;
const string FixtureDir = "config/ocr-fixtures";
const string Excerpt = "config/catalog-excerpts/kiwi-16.24-zh_my-excerpt.json";
try
{
    if (args.Length == 1 && args[0] == "--self-test")
    {
        var f = CardFixture.Load(Path.Combine(FixtureDir, "mayhem-cropped-v1.json"));
        if (f.Cards.Length != 2 || f.Width != 716 || f.Height != 855 || !f.Cards[1].ClippedRight ||
            TextNormalizer.Title(" 终 极 无 阻 ") != "终极无阻" ||
            TextNormalizer.Title("赴险如夷") == TextNormalizer.Title("赴险如夷外") ||
            new PixelRect(700, 0, 30, 20).Fits(f.Width, f.Height))
            throw new InvalidOperationException("Fixture validation test failed.");
        // Fixture titles are manual transcriptions; check them against the verified catalog excerpt.
        var catalog = AugmentCatalog.Parse(File.ReadAllText(Excerpt));
        var ids = f.Cards.Select(c => catalog.Match(c.ExpectedTitle).Single?.Id).ToArray();
        if (!ids.SequenceEqual(["ARAM_UltimateUnstoppable", "ARAM_escAPADe"]))
            throw new InvalidOperationException("Fixture titles do not match the 16.24 zh_MY catalog.");
        // Icon geometry derived from the title box should land near the manually measured icon.
        foreach (var c in f.Cards)
        {
            var icon = ScreenshotRecognizer.IconRegion(c.Title);
            if (c.Icon is { } measured && (Math.Abs(icon.CenterX - measured.CenterX) > 15 || Math.Abs(icon.CenterY - measured.CenterY) > 25))
                throw new InvalidOperationException($"Icon geometry off for card {c.VisibleIndex}: {icon} vs {measured}");
        }
        Console.WriteLine("PASS: fixture geometry, strict title comparison, fixture titles map to catalog IDs, icon geometry");
        return 0;
    }

    if (args.Length == 1 && args[0] == "--languages")
    {
        foreach (var language in ScreenshotRecognizer.AvailableLanguages) Console.WriteLine(language);
        Console.WriteLine(ScreenshotRecognizer.IsChineseOcrAvailable ? "Simplified Chinese OCR: available" : "Simplified Chinese OCR: NOT installed");
        return 0;
    }

    if (args.Length is < 1 or > 2 || args[0].StartsWith("--"))
    {
        Console.Error.WriteLine("Usage: LolAi.OcrProbe <screenshot.png|jpg> [--dump] | --languages | --self-test");
        return 2;
    }

    // Uses the cached patch catalog if present (built by the app or `LolAi.Probe --catalog`), else the excerpt.
    var store = new CatalogStore(new SafeDownloader(new HttpClient()), CatalogStore.DefaultRoot);
    var cachedPatch = store.CachedPatches().FirstOrDefault();
    var cat = cachedPatch is not null ? store.LoadCached(cachedPatch)! : AugmentCatalog.Parse(File.ReadAllText(Excerpt));
    Console.WriteLine($"Catalog: {cat.Version} ({cat.Augments.Count} augments{(cachedPatch is null ? ", excerpt only" : "")})");

    var recognizer = ScreenshotRecognizer.Create(CardFixture.LoadDirectory(FixtureDir));
    if (args.Length == 2 && args[1] == "--dump")
        foreach (var enhanced in new[] { false, true })
            foreach (var s in await recognizer.ReadTextAsync(args[0], enhanced, CancellationToken.None))
                Console.WriteLine($"{(enhanced ? "enhanced" : "plain   ")} {s.Bounds} {s.Text}");

    var report = await recognizer.RecognizeAsync(args[0], cat, null, CancellationToken.None);
    // Second run measures warm latency (engine and decoder already initialized).
    var warm = await recognizer.RecognizeAsync(args[0], cat, null, CancellationToken.None);
    Console.WriteLine($"{report.Width}x{report.Height} | cold {report.TotalMs} ms | warm {warm.TotalMs} ms (OCR {warm.OcrMs} ms, {warm.OcrCalls} calls)");
    foreach (var c in report.Cards)
        Console.WriteLine($"Card {c.Index + 1}: OCR={c.OcrText} | {c.Match.Kind} | {c.Status} | " +
            $"{string.Join(", ", c.Match.Candidates.Select(a => $"{a.Id} ({a.Name(cat.Data.PrimaryLocale)})"))} | {c.Source} {c.Note}");
    foreach (var w in report.Warnings) Console.WriteLine("WARN: " + w);

    var fixture = CardFixture.LoadDirectory(FixtureDir).FirstOrDefault(f => f.Width == report.Width && f.Height == report.Height);
    if (fixture is null) return report.FoundCards ? 0 : 5;
    var matched = fixture.Cards.Count(fc => report.Cards.Any(c => c.Status == CardStatus.Recognized &&
        c.Match.Single is { } e && TextNormalizer.Title(e.Name(cat.Data.PrimaryLocale)) == TextNormalizer.Title(fc.ExpectedTitle)));
    Console.WriteLine($"Fixture check: {matched}/{fixture.Cards.Length} expected titles recognized. No game connection or AI request.");
    return matched == fixture.Cards.Length ? 0 : 5;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"OCR probe failed: {ex.GetBaseException().Message}");
    return 1;
}
