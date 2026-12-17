using System.IO;
using System.Diagnostics;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Tests;

internal static class RecognitionTests
{
    sealed record Expect(string Name, SyntheticScreens.Spec Spec, string?[] Ids, CardStatus[]? Statuses = null);

    public static async Task Run()
    {
        var c = CatalogTests.Excerpt();
        string Desc(string id) => c.Get(id)!.Description.Split('\n')[0];
        SyntheticScreens.Card Card(string id, string? seed = null, string? title = null) =>
            new(title ?? c.DisplayName(id), Desc(id), seed ?? id);

        await T.Case("image: crop, resize, contrast stretch and difference hash", () =>
        {
            var icon = SyntheticScreens.Icon("a", 64);
            T.Equal(0, PixelImage.HammingDistance(icon.DifferenceHash(), icon.Scale(2.5).DifferenceHash()), "scale invariant");
            T.Check(PixelImage.HammingDistance(icon.DifferenceHash(), SyntheticScreens.Icon("b", 64).DifferenceHash()) > 12, "distinct icons differ");
            var crop = icon.Crop(new(60, 60, 20, 20));
            T.Check(crop.Width == 4 && crop.Height == 4, "crop clamps to image");
            var stretched = icon.ContrastStretched();
            T.Check(stretched.Bgra.Where((_, i) => i % 4 == 0).Max() == 255, "stretch to full range");
            T.Equal(new PixelRect(0, 0, 10, 10), new PixelRect(-5, -5, 15, 15).Clamp(10, 10), "rect clamp");
        });

        if (!ScreenshotRecognizer.IsChineseOcrAvailable)
        {
            await T.Case("ocr: synthetic screenshots", () => throw new SkipException(
                $"Simplified Chinese OCR not installed (available: {string.Join(",", ScreenshotRecognizer.AvailableLanguages)})"));
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "lolai-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var recognizer = ScreenshotRecognizer.Create();
            var three = new[] { "ARAM_UltimateUnstoppable", "ARAM_escAPADe", "ARAM_UltimateRevolution" };
            var cases = new List<Expect>
            {
                new("1920x1080 three cards", new(1920, 1080, [.. three.Select(id => Card(id))]), three),
                new("2560x1080 three cards", new(2560, 1080, [.. three.Select(id => Card(id))]), three),
                new("3440x1440 three cards", new(3440, 1440, [.. three.Select(id => Card(id))]), three),
                new("1280x720 three cards", new(1280, 720, [.. three.Select(id => Card(id))]), three),
                new("716x855 two cards (fixture-sized)", new(716, 855, [Card(three[0]), Card(three[1])], CardScale: 1.15), [three[0], three[1]]),
                new("one card", new(1920, 1080, [Card("ARAM_CelestialBody")]), ["ARAM_CelestialBody"]),
                new("four cards 1920x1080", new(1920, 1080, [.. three.Select(id => Card(id)), Card("ARAM_ItsCritical")]), [.. three, "ARAM_ItsCritical"]),
                new("four cards 2560x1080", new(2560, 1080, [.. three.Select(id => Card(id)), Card("ARAM_WithHaste")]), [.. three, "ARAM_WithHaste"]),
                new("JPEG input", new(1920, 1080, [.. three.Select(id => Card(id))], Format: "jpg"), three),
                new("low contrast", new(1920, 1080, [.. three.Select(id => Card(id))], Contrast: 0.35), three),
                new("rerolled options", new(1920, 1080, [Card("ARAM_ItsCritical"), Card("ARAM_WithHaste"), Card("ARAM_ThreadtheNeedle")]),
                    ["ARAM_ItsCritical", "ARAM_WithHaste", "ARAM_ThreadtheNeedle"]),
                new("duplicate title needs confirmation", new(1920, 1080, [Card("SteadfastPresence"), Card("ARAM_SkilledSniper")]),
                    [null, "ARAM_SkilledSniper"], [CardStatus.NeedsConfirmation, CardStatus.Recognized]),
                new("right card clipped: no inferred card", new(1920, 1080, [.. three.Select(id => Card(id))], ClipRight: 0.36), [three[0], three[1]]),
                new("non-card screenshot", new(1920, 1080, [], NoiseText: ["设置 视频 声音 界面", "分辨率 2560 x 1080 无边界模式", "按 Esc 返回游戏 以及其他终极技能说明"]), []),
            };

            await T.Case("ocr: card description text is kept per card (ability-augment slot)", async () =>
            {
                var spec = new SyntheticScreens.Spec(2560, 1080, [
                    new(c.DisplayName(three[0]), "使用其它技能会重置魔法水晶箭的冷却时间。", three[0]),
                    new(c.DisplayName(three[1]), "获得60%攻击速度。", three[1]),
                    new(c.DisplayName(three[2]), "你的万箭齐发获得100技能加速。", three[2])]);
                var report = await recognizer.RecognizeAsync(SyntheticScreens.Render(spec, dir, "bodies"), c, null, default);
                T.Equal(3, report.Cards.Length, "three cards");
                ChampionAbility[] ashe = [new("Q", "射手的专注"), new("W", "万箭齐发"), new("E", "鹰击长空"), new("R", "魔法水晶箭")];
                T.Equal("R", AbilityAugments.FromCardText(report.Cards[0].Body, ashe)?.Slot, "card 1 body: " + report.Cards[0].Body);
                T.Check(AbilityAugments.FromCardText(report.Cards[1].Body, ashe) is null, "card 2 names no ability: " + report.Cards[1].Body);
                T.Equal("W", AbilityAugments.FromCardText(report.Cards[2].Body, ashe)?.Slot, "card 3 body: " + report.Cards[2].Body);
            });

            var exact = 0;
            var expected = 0;
            var unknown = 0;
            var times = new List<long>();
            foreach (var x in cases)
            {
                await T.Case($"ocr: {x.Name}", async () =>
                {
                    var path = SyntheticScreens.Render(x.Spec, dir, x.Name.Replace(' ', '_').Replace(':', '_'));
                    var report = await recognizer.RecognizeAsync(path, c, null, default);
                    times.Add(report.TotalMs);
                    var got = report.Cards.Select(k => k.Status == CardStatus.Recognized ? k.Match.Single?.Id : null).ToArray();
                    expected += x.Ids.Count(i => i is not null);
                    exact += got.Zip(x.Ids).Count(p => p.First is not null && p.First == p.Second);
                    unknown += report.Cards.Count(k => k.Status != CardStatus.Recognized);
                    var detail = string.Join(" | ", report.Cards.Select(k => $"{k.OcrText}→{k.Match.Kind}/{k.Status}"));
                    T.Equal(x.Ids.Length, report.Cards.Length, $"card count [{detail}] warnings: {string.Join(";", report.Warnings)}");
                    T.Check(got.SequenceEqual(x.Ids), $"ids [{detail}]");
                    if (x.Statuses is not null) T.Check(report.Cards.Select(k => k.Status).SequenceEqual(x.Statuses), $"statuses [{detail}]");
                    Console.WriteLine($"      {report.Width}x{report.Height}: {report.TotalMs} ms total, {report.OcrMs} ms OCR in {report.OcrCalls} calls; {detail}");
                });
            }

            await T.Case("ocr: spaced and near-miss titles are never silently accepted", async () =>
            {
                var path = SyntheticScreens.Render(new(1920, 1080, [Card(three[0], title: "终 极 无 阻"), Card(three[1], title: "赴险如夷外")]), dir, "spacing");
                var report = await recognizer.RecognizeAsync(path, c, null, default);
                T.Check(report.Cards.Length == 2, "two cards");
                T.Check(report.Cards[0].Status == CardStatus.Recognized && report.Cards[0].Match.Single?.Id == three[0], "spaced title matches exactly");
                T.Check(report.Cards[1].Status == CardStatus.NeedsConfirmation && report.Cards[1].Match.Kind == TitleMatchKind.Near, "near match needs confirmation");
            });

            await T.Case("ocr: icon corroboration (consistent vs mismatch)", async () =>
            {
                var path = SyntheticScreens.Render(new(1920, 1080, [Card(three[0]), Card(three[1], seed: "wrong-icon")]), dir, "icons");
                IconSource icons = (entry, _) => Task.FromResult<PixelImage?>(SyntheticScreens.Icon(entry.Id));
                var report = await recognizer.RecognizeAsync(path, c, icons, default);
                var detail = string.Join(" | ", report.Cards.Select(k => $"{k.OcrText}:{k.Icon}/{k.IconDistance}"));
                T.Check(report.Cards[0].Icon == IconCheck.Consistent && report.Cards[0].Status == CardStatus.Recognized, "matching icon corroborates " + detail);
                T.Check(report.Cards[1].Icon != IconCheck.Consistent, "different icon does not corroborate " + detail);
                T.Check(report.Cards[1].Icon != IconCheck.Mismatch || report.Cards[1].Note.Contains("图标未能佐证"), "mismatch reported, exact title not vetoed");
            });

            await T.Case("ocr: manual region fallback", async () =>
            {
                var path = SyntheticScreens.Render(new(1920, 1080, [.. three.Select(id => Card(id))]), dir, "region");
                var full = await recognizer.RecognizeAsync(path, c, null, default);
                var title = full.Cards[1].TitleBounds;
                var pad = new PixelRect(title.X - 20, title.Y - 10, title.Width + 40, title.Height + 20);
                var card = await recognizer.RecognizeRegionAsync(path, pad, c, null, default);
                T.Check(card.Match.Single?.Id == three[1] && card.Source == "manual-region", card.OcrText);
            });

            await T.Case("ocr: unsupported and corrupt files give clear errors", async () =>
            {
                var bmp = SyntheticScreens.Render(new(800, 600, [Card(three[0])], Format: "bmp"), dir, "bitmap");
                await T.Throws<NotSupportedException>(() => recognizer.RecognizeAsync(bmp, c, null, default), "bmp");
                var corrupt = Path.Combine(dir, "corrupt.png");
                File.WriteAllBytes(corrupt, [1, 2, 3, 4, 5]);
                await T.Throws<NotSupportedException>(() => recognizer.RecognizeAsync(corrupt, c, null, default), "corrupt");
            });

            await T.Case("ocr: cancellation", async () =>
            {
                var path = SyntheticScreens.Render(new(1920, 1080, [.. three.Select(id => Card(id))]), dir, "cancel");
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await T.Throws<OperationCanceledException>(() => recognizer.RecognizeAsync(path, c, null, cts.Token), "cancelled");
            });

            if (times.Count > 0)
            {
                // First recognition includes engine warmup; report it separately.
                var warm = times.Skip(1).DefaultIfEmpty(times[0]).Order().ToArray();
                Console.WriteLine($"      SYNTHETIC OCR SUMMARY: {exact}/{expected} expected titles recognized exactly; " +
                    $"{unknown} cards flagged unknown/needs-confirmation; first {times[0]} ms; warm median {warm[warm.Length / 2]} ms, max {warm[^1]} ms " +
                    $"over {times.Count} screenshots. Synthetic renders only — not real game screenshots.");
            }
        }
        finally { if (Environment.GetEnvironmentVariable("LOLAI_KEEP_TEST_IMAGES") is null) Directory.Delete(dir, true); else Console.WriteLine("Kept " + dir); }
    }
}
