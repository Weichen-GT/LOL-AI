using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LolAi.Core;

namespace LolAi.Tests;

// Renders SYNTHETIC augment-selection screenshots (no game assets, no player data) for OCR
// regression tests. Layout loosely follows the 716x855 fixture: icon above title, tag, description.
internal static class SyntheticScreens
{
    public sealed record Card(string Title, string Description, string IconSeed, bool Selected = false);
    public sealed record Spec(int Width, int Height, Card[] Cards, double Contrast = 1.0, double ClipRight = 0,
        string[]? NoiseText = null, double CardScale = 1.0, string Format = "png");

    public static PixelImage Icon(string seed, int size = 64)
    {
        // Deterministic smooth colorful pattern (bilinear blend of a 4x4 random color grid);
        // stands in for a catalog icon in tests.
        var rng = new Random(seed.Aggregate(17, (h, ch) => h * 31 + ch));
        var bytes = new byte[size * size * 4];
        const int grid = 4;
        var colors = Enumerable.Range(0, grid * grid).Select(_ => new[] { rng.Next(20, 255), rng.Next(20, 255), rng.Next(20, 255) }).ToArray();
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                double fx = x * (grid - 1.0) / (size - 1), fy = y * (grid - 1.0) / (size - 1);
                int x0 = Math.Min((int)fx, grid - 2), y0 = Math.Min((int)fy, grid - 2);
                double wx = fx - x0, wy = fy - y0;
                var i = (y * size + x) * 4;
                for (var ch = 0; ch < 3; ch++)
                    bytes[i + ch] = (byte)((colors[y0 * grid + x0][ch] * (1 - wx) + colors[y0 * grid + x0 + 1][ch] * wx) * (1 - wy) +
                        (colors[(y0 + 1) * grid + x0][ch] * (1 - wx) + colors[(y0 + 1) * grid + x0 + 1][ch] * wx) * wy);
                bytes[i + 3] = 255;
            }
        return new PixelImage(size, size, bytes);
    }

    public static string Render(Spec spec, string directory, string name)
    {
        string path = Path.Combine(directory, name + "." + spec.Format);
        Sta(() =>
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(8, 14, 24), Color.FromRgb(20, 28, 40), 90), null, new Rect(0, 0, spec.Width, spec.Height));
                var font = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var body = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                byte Fg(byte v) => (byte)Math.Round(30 + (v - 30) * spec.Contrast);
                var titleBrush = new SolidColorBrush(Color.FromRgb(Fg(240), Fg(230), Fg(200)));
                var textBrush = new SolidColorBrush(Color.FromRgb(Fg(200), Fg(200), Fg(200)));
                foreach (var (noise, i) in (spec.NoiseText ?? []).Select((n, i) => (n, i)))
                    dc.DrawText(Text(noise, body, spec.Height / 45.0, textBrush), new Point(spec.Width * 0.05, spec.Height * (0.08 + i * 0.07)));

                var unit = spec.Height / 1080.0 * spec.CardScale;
                double cardW = 300 * unit, cardH = 480 * unit, gap = 40 * unit;
                var totalW = spec.Cards.Length * cardW + (spec.Cards.Length - 1) * gap;
                var left = (spec.Width - totalW) / 2;
                var top = (spec.Height - cardH) / 2;
                for (var k = 0; k < spec.Cards.Length; k++)
                {
                    var card = spec.Cards[k];
                    var x = left + k * (cardW + gap);
                    dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(16, 24, 34)),
                        new Pen(new SolidColorBrush(card.Selected ? Colors.Gold : Color.FromRgb(140, 150, 160)), 3 * unit), new Rect(x, top, cardW, cardH), 8 * unit, 8 * unit);
                    var titleSize = 30 * unit;
                    var title = Text(card.Title, font, titleSize, titleBrush);
                    var titleY = top + 250 * unit;
                    // Glyph box height ≈ 0.95 em; icon geometry follows ScreenshotRecognizer.IconRegion.
                    var glyph = titleSize * 0.95;
                    var iconSize = glyph * 4.4;
                    var iconBottom = titleY + (title.Height - glyph) / 2 - glyph * 1.2;
                    dc.DrawImage(ToBitmap(Icon(card.IconSeed)), new Rect(x + cardW / 2 - iconSize / 2, iconBottom - iconSize, iconSize, iconSize));
                    dc.DrawText(title, new Point(x + cardW / 2 - title.Width / 2, titleY));
                    var tag = Text("银色", body, 16 * unit, textBrush);
                    dc.DrawText(tag, new Point(x + cardW / 2 - tag.Width / 2, titleY + 46 * unit));
                    var desc = Text(card.Description, body, 17 * unit, textBrush);
                    desc.MaxTextWidth = cardW - 40 * unit;
                    desc.MaxLineCount = 3;
                    dc.DrawText(desc, new Point(x + 20 * unit, titleY + 90 * unit));
                    var reroll = Text("重随", body, 18 * unit, textBrush);
                    dc.DrawText(reroll, new Point(x + cardW / 2 - reroll.Width / 2, top + cardH + 24 * unit));
                }
            }
            var visibleWidth = (int)Math.Round(spec.Width * (1 - spec.ClipRight));
            var bitmap = new RenderTargetBitmap(spec.Width, spec.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            BitmapSource output = visibleWidth < spec.Width ? new CroppedBitmap(bitmap, new Int32Rect(0, 0, visibleWidth, spec.Height)) : bitmap;
            BitmapEncoder encoder = spec.Format switch
            {
                "png" => new PngBitmapEncoder(),
                "jpg" => new JpegBitmapEncoder { QualityLevel = 85 },
                "bmp" => new BmpBitmapEncoder(),
                _ => throw new ArgumentException(spec.Format)
            };
            encoder.Frames.Add(BitmapFrame.Create(output));
            using var file = File.Create(path);
            encoder.Save(file);
        });
        return path;
    }

    static FormattedText Text(string s, Typeface face, double size, Brush brush) =>
        new(s, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, face, size, brush, 1.0);

    static BitmapSource ToBitmap(PixelImage image)
    {
        var b = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null, image.Bgra, image.Width * 4);
        b.Freeze();
        return b;
    }

    static void Sta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { error = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException("Synthetic render failed: " + error.Message, error);
    }
}
