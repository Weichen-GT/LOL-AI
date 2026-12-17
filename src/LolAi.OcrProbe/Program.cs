using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

Console.OutputEncoding = Encoding.UTF8;
try
{
    if (args.Length == 1 && args[0] == "--self-test")
    {
        var f = LoadFixture("config/ocr-fixtures/mayhem-cropped-v1.json");
        if (f.Cards.Length != 2 || Normalize(" 终 极 无 阻 ") != "终极无阻" ||
            Normalize("赴险如夷") == Normalize("赴险如夷外") ||
            new Region(700, 0, 30, 20).Fits(f.Width, f.Height))
            throw new InvalidOperationException("Fixture validation test failed.");
        Console.WriteLine("PASS: fixture geometry and strict title comparison");
        return 0;
    }

    if (args.Length == 1 && args[0] == "--languages")
    {
        foreach (var language in OcrEngine.AvailableRecognizerLanguages)
            Console.WriteLine(language.LanguageTag);
        return 0;
    }
    if (args.Length != 1 && args.Length != 2)
    {
        Console.Error.WriteLine("Usage: LolAi.OcrProbe screenshot.png [fixture.json] | --languages | --self-test");
        return 2;
    }
    var fixture = LoadFixture(args.Length == 2 ? args[1] : "config/ocr-fixtures/mayhem-cropped-v1.json");
    var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans"));
    if (engine is null)
    {
        Console.Error.WriteLine("Simplified Chinese OCR unavailable. Install the zh-CN OCR Windows capability; then retry.");
        return 3;
    }

    var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(args[0]));
    using var stream = await file.OpenAsync(FileAccessMode.Read);
    var decoder = await BitmapDecoder.CreateAsync(stream);
    if (decoder.PixelWidth != (uint)fixture.Width || decoder.PixelHeight != (uint)fixture.Height)
    {
        Console.Error.WriteLine($"Fixture requires {fixture.Width}x{fixture.Height}; received {decoder.PixelWidth}x{decoder.PixelHeight}. No automatic scaling or guessed layout.");
        return 4;
    }
    var matches = 0;
    foreach (var card in fixture.Cards)
    {
        var watch = Stopwatch.StartNew();
        var region = card.Title;
        // Transform bounds are in scaled image coordinates. Upscale small text 2x.
        const uint scale = 2;
        var transform = new BitmapTransform
        {
            ScaledWidth = decoder.PixelWidth * scale,
            ScaledHeight = decoder.PixelHeight * scale,
            InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds
            {
                X = (uint)region.X * scale, Y = (uint)region.Y * scale,
                Width = (uint)region.Width * scale, Height = (uint)region.Height * scale
            }
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var result = await engine.RecognizeAsync(bitmap);
        var recognized = Normalize(result.Text);
        var matched = recognized.Length > 0 && recognized == Normalize(card.ExpectedTitle);
        if (matched) matches++;
        Console.WriteLine($"Card {card.VisibleIndex + 1}: OCR={result.Text} | expected={card.ExpectedTitle} | {(matched ? "MATCH" : "UNVERIFIED")} | {watch.ElapsedMilliseconds} ms");
    }
    Console.WriteLine($"Offline fixture: {matches}/{fixture.Cards.Length} exact title matches. No game connection or AI request.");
    return matches == fixture.Cards.Length ? 0 : 5;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"OCR probe failed: {ex.GetBaseException().Message}");
    return 1;
}

static string Normalize(string s) => string.Concat(s.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));

static Fixture LoadFixture(string path)
{
    var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("Empty fixture");
    if (fixture.SchemaVersion != 1 || fixture.Width <= 0 || fixture.Height <= 0 ||
        fixture.Cards is null || fixture.Cards.Length == 0 ||
        fixture.Cards.Any(c => c.Title is null || !c.Title.Fits(fixture.Width, fixture.Height) ||
            string.IsNullOrWhiteSpace(c.ExpectedTitle)))
        throw new InvalidDataException("Invalid fixture geometry or title");
    return fixture;
}

sealed record Fixture(int SchemaVersion, int Width, int Height, Card[] Cards);
sealed record Card(int VisibleIndex, Region Title, string ExpectedTitle);
sealed record Region(int X, int Y, int Width, int Height)
{
    public bool Fits(int w, int h) => X >= 0 && Y >= 0 && Width > 0 && Height > 0 &&
        (long)X + Width <= w && (long)Y + Height <= h;
}
