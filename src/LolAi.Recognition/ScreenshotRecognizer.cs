using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using LolAi.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LolAi.Recognition;

public enum CardStatus { Recognized, NeedsConfirmation, Unknown }
public enum IconCheck { NotChecked, Consistent, Inconclusive, Mismatch }

public sealed record OcrSegment(string Text, PixelRect Bounds);

public sealed record RecognizedCard(int Index, PixelRect TitleBounds, PixelRect IconBounds, string OcrText,
    TitleMatch Match, IconCheck Icon, int? IconDistance, string? SuggestedId, CardStatus Status, string Source, string Note,
    string Body = "");   // OCR text below the title in the same card column (description), for ability-augment slots

public sealed record RecognitionReport(string FileName, int Width, int Height, RecognizedCard[] Cards, string[] Warnings,
    long TotalMs, long OcrMs, int OcrCalls)
{
    public bool FoundCards => Cards.Length > 0;
}

public delegate Task<PixelImage?> IconSource(AugmentEntry entry, CancellationToken ct);

// Offline recognition of Mayhem augment cards in a saved screenshot using Windows.Media.Ocr.
// Titles are located by OCR anywhere in the image and matched strictly against the catalog,
// so the 1–4 card layout and resolution are detected rather than hardcoded. Never selects a near
// match silently; icons only corroborate.
public sealed class ScreenshotRecognizer
{
    public const string OcrLanguageTag = "zh-Hans";
    const double TargetHeight = 2000;
    readonly OcrEngine engine;
    readonly CardFixture[] fixtures;

    ScreenshotRecognizer(OcrEngine engine, CardFixture[] fixtures)
    {
        this.engine = engine;
        this.fixtures = fixtures;
    }

    public static bool IsChineseOcrAvailable =>
        OcrEngine.IsLanguageSupported(new Language(OcrLanguageTag)) || OcrEngine.AvailableRecognizerLanguages.Any(l => l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase));

    public static string[] AvailableLanguages => [.. OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag)];

    public static ScreenshotRecognizer Create(CardFixture[]? fixtures = null)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Language(OcrLanguageTag))
            ?? throw new InvalidOperationException("未安装简体中文 OCR。请在 设置 > 时间和语言 > 语言 中添加“中文(简体)”，或以管理员身份运行：Add-WindowsCapability -Online -Name Language.OCR~~~zh-CN~0.0.1.0");
        return new(engine, fixtures ?? []);
    }

    // Diagnostics: all OCR text segments (original image coordinates) for calibrating new layouts.
    public async Task<List<OcrSegment>> ReadTextAsync(string path, bool enhanced, CancellationToken ct)
    {
        using var image = await ScreenshotImage.OpenAsync(path, ct);
        var scale = Math.Clamp(TargetHeight / image.Height, 1.0, 3.0);
        var pixels = await image.GetPixelsAsync(scale, ct);
        return await OcrTiledAsync(enhanced ? pixels.ContrastStretched() : pixels, scale, new OcrStats(), ct);
    }

    public async Task<RecognitionReport> RecognizeAsync(string path, AugmentCatalog catalog, IconSource? icons, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        using var image = await ScreenshotImage.OpenAsync(path, ct);
        return await RecognizeCoreAsync(image, Path.GetFileName(path), total, catalog, icons, ct);
    }

    // Live frames (captured game window pixels); nothing is written to disk.
    public async Task<RecognitionReport> RecognizeAsync(PixelImage frame, AugmentCatalog catalog, IconSource? icons, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        using var image = await ScreenshotImage.FromPixelsAsync(frame, ct);
        return await RecognizeCoreAsync(image, "live", total, catalog, icons, ct);
    }

    async Task<RecognitionReport> RecognizeCoreAsync(ScreenshotImage image, string name, Stopwatch total, AugmentCatalog catalog, IconSource? icons, CancellationToken ct)
    {
        var stats = new OcrStats();
        var warnings = new List<string>();
        var scale = Math.Clamp(TargetHeight / image.Height, 1.0, 3.0);

        var pixels = await image.GetPixelsAsync(scale, ct);
        var segments = await OcrTiledAsync(pixels, scale, stats, ct);
        var candidates = Candidates(segments, catalog);
        PixelImage? enhanced = null;
        if (NeedsSecondPass(candidates, pixels.Width / scale))
        {
            // Second pass: suppress saturated icon pixels and stretch contrast (busy icons, dim text).
            enhanced = pixels.TextEmphasis();
            var more = await OcrTiledAsync(enhanced, scale, stats, ct);
            segments.AddRange(more);
            candidates = Merge(candidates, Candidates(more, catalog));
        }
        if (!candidates.Any(c => c.Match.IsConfident))
        {
            // Last resort: overlapping horizontal strips, so layout analysis sees one text row at a time.
            var strip = Math.Max(64, pixels.Height / 6);
            for (var y = 0; y < pixels.Height - strip / 2; y += strip / 2)
            {
                var band = new PixelRect(0, y, pixels.Width, Math.Min(strip, pixels.Height - y));
                var found = (await OcrTiledAsync(enhanced!.Crop(band), scale, stats, ct)).Select(s => s with
                    { Bounds = s.Bounds with { Y = s.Bounds.Y + (int)(y / scale) } }).ToList();
                segments.AddRange(found);
                candidates = Merge(candidates, Candidates(found, catalog));
            }
        }

        var row = SelectRow(candidates, warnings);
        foreach (var fixture in fixtures.Where(f => f.Width == image.Width && f.Height == image.Height))
            foreach (var card in fixture.Cards.Where(c => !row.Any(r => Overlaps(r.Bounds, c.Title))))
            {
                var (text, _) = await OcrRegionAsync(image, card.Title, stats, ct);
                var match = catalog.Match(text);
                if (match.Kind != TitleMatchKind.Unknown) row.Add(new(text, card.Title, match, "calibrated"));
            }

        var full = icons is null ? null : await image.GetPixelsAsync(1.0, ct);
        var cards = new List<RecognizedCard>();
        var ordered = row.OrderBy(c => c.Bounds.X).ToArray();
        for (var i = 0; i < ordered.Length; i++)
            cards.Add(await FinishAsync(i, ordered[i], ordered.Length, full, catalog, icons, ct) with { Body = BodyText(ordered, i, segments) });
        if (cards.Count == 0) warnings.Add("未检测到海克斯卡片标题。可框选标题区域重试，或手动选择。");
        if (cards.Count > AugmentSession.MaxOptions) warnings.Add($"检测到 {cards.Count} 个标题，超过最多的 {AugmentSession.MaxOptions} 张；请确认。");
        if (cards.Any(c => c.TitleBounds.Right >= image.Width - 2 || c.TitleBounds.X <= 1))
            warnings.Add("有卡片贴近图片边缘，可能被裁切；不会推测缺失的卡片。");
        return new(name, image.Width, image.Height, [.. cards], [.. warnings], total.ElapsedMilliseconds, stats.Ms, stats.Calls);
    }

    // Manual crop fallback: OCR one user-selected rectangle (original image coordinates).
    public async Task<RecognizedCard> RecognizeRegionAsync(string path, PixelRect region, AugmentCatalog catalog, IconSource? icons, CancellationToken ct)
    {
        using var image = await ScreenshotImage.OpenAsync(path, ct);
        region = region.Clamp(image.Width, image.Height);
        if (region.Width < 4 || region.Height < 4) throw new ArgumentException("选区太小。");
        var stats = new OcrStats();
        var (text, bounds) = await OcrRegionAsync(image, region, stats, ct);
        var candidate = new Candidate(text, bounds.IsEmpty ? region : bounds, catalog.Match(text), "manual-region");
        return await FinishAsync(0, candidate, 1, await image.GetPixelsAsync(1.0, ct), catalog, icons, ct);
    }

    sealed class OcrStats { public long Ms; public int Calls; }
    sealed record Candidate(string Text, PixelRect Bounds, TitleMatch Match, string Source);

    async Task<RecognizedCard> FinishAsync(int index, Candidate c, int rowSize, PixelImage? full, AugmentCatalog catalog, IconSource? icons, CancellationToken ct)
    {
        var iconRect = IconRegion(c.Bounds);
        var check = IconCheck.NotChecked;
        int? distance = null;
        string? suggested = c.Match.Single?.Id;
        var notes = new List<string>();
        if (icons is not null && full is not null && c.Match.Candidates.Length > 0 && iconRect.Clamp(full.Width, full.Height) is { IsEmpty: false } visible
            && visible.Width >= iconRect.Width * 0.8 && visible.Height >= iconRect.Height * 0.8)
        {
            var distances = new Dictionary<string, int>();
            foreach (var entry in c.Match.Candidates.Take(4))
                if (await icons(entry, ct) is { } reference)
                    distances[entry.Id] = BestIconDistance(full, iconRect, reference.OverBlack().DifferenceHash());
            if (distances.Count > 0)
            {
                var best = distances.MinBy(d => d.Value);
                distance = best.Value;
                check = best.Value <= 8 ? IconCheck.Consistent : best.Value >= 20 ? IconCheck.Mismatch : IconCheck.Inconclusive;
                if (!c.Match.IsConfident && check == IconCheck.Consistent && distances.Count(d => d.Value <= 8) == 1)
                {
                    suggested = best.Key;
                    notes.Add("图标与建议项一致");
                }
            }
        }
        var status = c.Match.Kind switch
        {
            TitleMatchKind.Unknown => CardStatus.Unknown,
            TitleMatchKind.Exact or TitleMatchKind.Alias when c.Match.IsConfident =>
                // Icons corroborate only: a pixel mismatch (frames, glow, scaling) never vetoes an exact
                // client-locale title, but an alias-locale match then needs confirmation.
                check == IconCheck.Mismatch && c.Match.Kind == TitleMatchKind.Alias ? CardStatus.NeedsConfirmation
                : TextNormalizer.Title(c.Match.Single!.Name(catalog.Data.PrimaryLocale)).Length <= 2 && rowSize == 1 ? CardStatus.NeedsConfirmation
                : CardStatus.Recognized,
            _ => CardStatus.NeedsConfirmation
        };
        if (c.Match.Kind == TitleMatchKind.Alias) notes.Add($"通过 {c.Match.Locale} 名称匹配");
        if (c.Match.Kind == TitleMatchKind.Ambiguous) notes.Add("同名海克斯，需手动确认");
        if (c.Match.Kind == TitleMatchKind.Near) notes.Add("近似匹配，需确认");
        if (check == IconCheck.Mismatch) notes.Add("图标未能佐证");
        return new(index, c.Bounds, iconRect, c.Text, c.Match, check, distance, suggested, status, c.Source, string.Join("；", notes));
    }

    // The icon sits centered above the title; size and gap scale with title height
    // (calibrated on the 716x855 fixture: title 34px high, icon ~150px, gap ~40px).
    public static PixelRect IconRegion(PixelRect title)
    {
        var h = Math.Max(8, title.Height);
        var size = (int)Math.Round(h * 4.4);
        var bottom = title.Y - (int)Math.Round(h * 1.2);
        return new((int)Math.Round(title.CenterX - size / 2.0), bottom - size, size, size);
    }

    static int BestIconDistance(PixelImage full, PixelRect expected, ulong reference)
    {
        var best = 64;
        foreach (var s in new[] { 0.85, 1.0, 1.15 })
            foreach (var dy in new[] { -0.1, 0.0, 0.1 })
            {
                var size = (int)(expected.Width * s);
                var r = new PixelRect((int)(expected.CenterX - size / 2.0), (int)(expected.CenterY - size / 2.0 + dy * expected.Height), size, size);
                if (!r.Fits(full.Width, full.Height)) continue;
                best = Math.Min(best, PixelImage.HammingDistance(full.Crop(r).DifferenceHash(), reference));
            }
        return best;
    }

    // Cards are laid out centered. With fewer than 3 confident titles, or a group that is off-center
    // (a 4th card or a dim/busy title probably missed), run the slower enhanced pass.
    static bool NeedsSecondPass(List<Candidate> candidates, double imageWidth)
    {
        var found = candidates.Where(c => c.Match.IsConfident).Select(c => c.Bounds.CenterX).Order().ToArray();
        if (found.Length < 3) return true;
        if (found.Length >= AugmentSession.MaxOptions || candidates.Count > found.Length) return candidates.Count > found.Length;
        var spacing = found.Zip(found.Skip(1), (a, b) => b - a).Average();
        return Math.Abs(found.Average() - imageWidth / 2) > spacing * 0.25;
    }

    // Text under a title within its card column (down to ~12 title heights), top to bottom; titles and
    // duplicate reads of the same line from later passes are skipped.
    static string BodyText(Candidate[] row, int i, List<OcrSegment> segments)
    {
        var t = row[i].Bounds;
        var half = row.Length > 1 ? row.Zip(row.Skip(1), (a, b) => b.Bounds.CenterX - a.Bounds.CenterX).Min() / 2.0 : Math.Max(t.Width * 2.0, t.Height * 6.0);
        var bottom = t.Bottom + t.Height * 12;
        var kept = new List<OcrSegment>();
        foreach (var s in segments.Where(s => s.Bounds.Y >= t.Bottom - t.Height * 0.2 && s.Bounds.Y < bottom &&
                     Math.Abs(s.Bounds.CenterX - t.CenterX) < half && !row.Any(r => Overlaps(r.Bounds, s.Bounds))))
            if (!kept.Any(k => Overlaps(k.Bounds, s.Bounds))) kept.Add(s);
        return string.Join(" ", kept.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).Select(s => s.Text));
    }

    static List<Candidate> Candidates(IEnumerable<OcrSegment> segments, AugmentCatalog catalog) =>
        [.. segments.Select(s => new Candidate(s.Text, s.Bounds, catalog.Match(s.Text), "ocr")).Where(c => c.Match.Kind != TitleMatchKind.Unknown)];

    static List<Candidate> Merge(List<Candidate> first, List<Candidate> second)
    {
        var merged = new List<Candidate>(first);
        foreach (var c in second)
        {
            var existing = merged.FindIndex(m => Overlaps(m.Bounds, c.Bounds));
            if (existing < 0) merged.Add(c);
            else if (c.Match.IsConfident && !merged[existing].Match.IsConfident) merged[existing] = c;
        }
        return merged;
    }

    // Keep the horizontal row with the most title matches (cards share a baseline); drop stray text matches.
    static List<Candidate> SelectRow(List<Candidate> candidates, List<string> warnings)
    {
        var deduped = Merge([], candidates);
        if (deduped.Count == 0) return [];
        var row = deduped.Select(anchor => deduped.Where(c =>
                Math.Abs(c.Bounds.CenterY - anchor.Bounds.CenterY) <= Math.Max(anchor.Bounds.Height, c.Bounds.Height) * 0.75 &&
                c.Bounds.Height <= anchor.Bounds.Height * 1.6 && c.Bounds.Height >= anchor.Bounds.Height / 1.6).ToList())
            .OrderByDescending(r => r.Count).ThenByDescending(r => r.Count(c => c.Match.IsConfident))
            .ThenByDescending(r => r.Max(c => c.Bounds.Height)).First();
        var dropped = deduped.Count - row.Count;
        if (dropped > 0) warnings.Add($"忽略 {dropped} 个不在卡片标题行的文字匹配。");
        return row;
    }

    static bool Overlaps(PixelRect a, PixelRect b) =>
        a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    async Task<List<OcrSegment>> OcrTiledAsync(PixelImage scaled, double scale, OcrStats stats, CancellationToken ct)
    {
        var max = (int)OcrEngine.MaxImageDimension;
        const int overlap = 240;
        var segments = new List<OcrSegment>();
        var xs = Starts(scaled.Width, max, overlap);
        var ys = Starts(scaled.Height, max, overlap);
        foreach (var y in ys)
            foreach (var x in xs)
            {
                var tile = new PixelRect(x, y, Math.Min(max, scaled.Width - x), Math.Min(max, scaled.Height - y));
                var pixels = tile.X == 0 && tile.Y == 0 && tile.Width == scaled.Width && tile.Height == scaled.Height ? scaled : scaled.Crop(tile);
                foreach (var s in await OcrAsync(pixels, stats, ct))
                {
                    var b = s.Bounds;
                    var mapped = new PixelRect((int)((b.X + tile.X) / scale), (int)((b.Y + tile.Y) / scale),
                        Math.Max(1, (int)Math.Ceiling(b.Width / scale)), Math.Max(1, (int)Math.Ceiling(b.Height / scale)));
                    if (!segments.Any(e => e.Text == s.Text && Overlaps(e.Bounds, mapped))) segments.Add(new(s.Text, mapped));
                }
            }
        return segments;
    }

    static int[] Starts(int length, int tile, int overlap)
    {
        if (length <= tile) return [0];
        var starts = new List<int>();
        for (var s = 0; ; s += tile - overlap)
        {
            if (s + tile >= length) { starts.Add(length - tile); break; }
            starts.Add(s);
        }
        return [.. starts];
    }

    async Task<(string Text, PixelRect Bounds)> OcrRegionAsync(ScreenshotImage image, PixelRect region, OcrStats stats, CancellationToken ct)
    {
        var scale = Math.Clamp(96.0 / region.Height, 2.0, 4.0);
        var crop = await image.GetPixelsAsync(scale, ct, region);
        foreach (var variant in new[] { crop, crop.ContrastStretched() })
        {
            var segs = await OcrAsync(variant, stats, ct);
            var text = string.Concat(segs.Select(s => s.Text));
            if (text.Length == 0) continue;
            var bounds = segs.Select(s => s.Bounds).Aggregate(default(PixelRect), (a, b) => a.Union(b));
            return (text, new PixelRect(region.X + (int)(bounds.X / scale), region.Y + (int)(bounds.Y / scale),
                Math.Max(1, (int)(bounds.Width / scale)), Math.Max(1, (int)(bounds.Height / scale))));
        }
        return ("", region);
    }

    // OCR one bitmap; split each line into segments at wide horizontal gaps so adjacent card
    // titles on the same baseline are not merged.
    async Task<List<OcrSegment>> OcrAsync(PixelImage pixels, OcrStats stats, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.Bgra.AsBuffer(), BitmapPixelFormat.Bgra8, pixels.Width, pixels.Height, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap).AsTask(ct);
        stats.Ms += watch.ElapsedMilliseconds;
        stats.Calls++;
        var segments = new List<OcrSegment>();
        foreach (var line in result.Lines)
        {
            var words = line.Words.Select(w => (w.Text, Rect: new PixelRect((int)w.BoundingRect.X, (int)w.BoundingRect.Y,
                (int)Math.Ceiling(w.BoundingRect.Width), (int)Math.Ceiling(w.BoundingRect.Height)))).OrderBy(w => w.Rect.X).ToList();
            if (words.Count == 0) continue;
            var height = words.Select(w => w.Rect.Height).Order().ElementAt(words.Count / 2);
            var text = words[0].Text;
            var bounds = words[0].Rect;
            for (var i = 1; i < words.Count; i++)
            {
                if (words[i].Rect.X - bounds.Right > height * 1.5)
                {
                    segments.Add(new(text, bounds));
                    text = "";
                    bounds = default;
                }
                text += words[i].Text;
                bounds = bounds.Union(words[i].Rect);
            }
            segments.Add(new(text, bounds));
        }
        return segments;
    }
}

// Decoded PNG/JPEG screenshot. Other formats are rejected with a clear error.
public sealed class ScreenshotImage : IDisposable
{
    readonly IRandomAccessStream stream;
    readonly BitmapDecoder decoder;
    public int Width => (int)decoder.OrientedPixelWidth;
    public int Height => (int)decoder.OrientedPixelHeight;

    ScreenshotImage(IRandomAccessStream stream, BitmapDecoder decoder)
    {
        this.stream = stream;
        this.decoder = decoder;
    }

    public static async Task<ScreenshotImage> FromPixelsAsync(PixelImage pixels, CancellationToken ct)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, stream).AsTask(ct);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)pixels.Width, (uint)pixels.Height, 96, 96, pixels.Bgra);
            await encoder.FlushAsync().AsTask(ct);
            stream.Seek(0);
            return new(stream, await BitmapDecoder.CreateAsync(stream).AsTask(ct));
        }
        catch { stream.Dispose(); throw; }
    }

    public static async Task<ScreenshotImage> OpenAsync(string path, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg"))
            throw new NotSupportedException($"不支持的图片格式“{ext}”。请使用 PNG 或 JPEG 截图。");
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(ct);
        var stream = await file.OpenAsync(FileAccessMode.Read).AsTask(ct);
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
            var codec = decoder.DecoderInformation.CodecId;
            if (codec != BitmapDecoder.PngDecoderId && codec != BitmapDecoder.JpegDecoderId)
                throw new NotSupportedException("文件内容不是 PNG 或 JPEG。");
            if (decoder.PixelWidth < 64 || decoder.PixelHeight < 64 || decoder.PixelWidth > 16384 || decoder.PixelHeight > 16384)
                throw new NotSupportedException($"图片尺寸 {decoder.PixelWidth}x{decoder.PixelHeight} 不在支持范围内。");
            return new(stream, decoder);
        }
        catch (Exception e) when (e is not NotSupportedException and not OperationCanceledException)
        {
            stream.Dispose();
            throw new NotSupportedException($"无法解码图片：{e.GetBaseException().Message}");
        }
        catch { stream.Dispose(); throw; }
    }

    // Pixels at the given scale, optionally cropped to a region in original coordinates.
    public async Task<PixelImage> GetPixelsAsync(double scale, CancellationToken ct, PixelRect? region = null)
    {
        var w = (uint)Math.Max(1, Math.Round(Width * scale));
        var h = (uint)Math.Max(1, Math.Round(Height * scale));
        var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
        if (region is { } r)
        {
            var x = (uint)Math.Min(w - 1, Math.Round(r.X * scale));
            var y = (uint)Math.Min(h - 1, Math.Round(r.Y * scale));
            transform.Bounds = new BitmapBounds
            {
                X = x, Y = y,
                Width = (uint)Math.Clamp(Math.Round(r.Width * scale), 1, w - x),
                Height = (uint)Math.Clamp(Math.Round(r.Height * scale), 1, h - y)
            };
        }
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        var bytes = data.DetachPixelData();
        var outW = region is null ? (int)w : (int)transform.Bounds.Width;
        var outH = region is null ? (int)h : (int)transform.Bounds.Height;
        return new PixelImage(outW, outH, bytes);
    }

    public void Dispose() => stream.Dispose();
}

public static class ImageCodec
{
    // Decodes PNG/JPEG bytes (e.g. cached catalog icons) to BGRA.
    public static async Task<PixelImage> DecodeAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        return new PixelImage((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }
}
