using System.IO;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Tests;

internal static class LiveTests
{
    sealed class FakeSource : ILiveSource
    {
        public GameSession? Game;
        public PixelImage? Frame;
        public bool Foreground = true;
        public int Captures;
        public List<ScreenClick> Clicks = [];
        public bool Watching;
        public void SetClickWatch(bool on) => Watching = on;
        public IReadOnlyList<ScreenClick> TakeClicks() { var c = Clicks.ToArray(); Clicks.Clear(); return c; }
        public Task<GameSession?> ReadGameAsync(CancellationToken ct) => Task.FromResult(Game);
        public Task<GameFrame?> CaptureAsync(CancellationToken ct)
        {
            Captures++;
            return Task.FromResult(Frame is null ? null : new GameFrame(Frame, new PixelRect(100, 50, Frame.Width, Frame.Height), Foreground));
        }
    }

    sealed class FakeView : ILiveView
    {
        public LiveViewState? Last;
        public void Update(LiveViewState state) => Last = state;
    }

    static GameSession Game(string mode = "KIWI", double time = 30, string champion = "Ashe") => new(mode, time, 1000,
    [
        new("x", "game_character_displayname_" + champion, "ORDER", true, [3031], 3),
        new("x", "game_character_displayname_Sivir", "ORDER", false, [], 3),
        new("x", "game_character_displayname_Brand", "CHAOS", false, [], 3)
    ], 3, new(10, 0, 80, 0.7, 0, 700, 30, 30, 340), 0);

    public static async Task Run()
    {
        await T.Case("live tracker: new round, reroll, flicker tolerance, close", () =>
        {
            var t = new LiveAugmentTracker();
            T.Equal(LiveEventKind.None, t.Observe(null, false).Kind, "no screen");
            T.Equal(LiveEventKind.NewRound, t.Observe(["a", "b", "c"], false).Kind, "opens");
            T.Equal(LiveEventKind.None, t.Observe(["a", "b", "c"], false).Kind, "unchanged");
            T.Equal(LiveEventKind.None, t.Observe(null, true).Kind, "partial frame ignored");
            var reroll = t.Observe(["a", "d", "c"], false);
            T.Check(reroll.Kind == LiveEventKind.Reroll && reroll.Options[1] == "d", "reroll while open");
            T.Equal(LiveEventKind.None, t.Observe(null, false).Kind, "single miss tolerated");
            T.Equal(LiveEventKind.None, t.Observe(["a", "d", "c"], false).Kind, "back after one miss");
            t.Observe(null, false);
            T.Equal(LiveEventKind.ScreenClosed, t.Observe(null, false).Kind, "closes after two misses");
            T.Equal(LiveEventKind.NewRound, t.Observe(["e", "f", "g"], false).Kind, "next screen is a new round");
        });

        await T.Case("live client TLS: only chains ending at Riot's published root are trusted", () =>
        {
            var root = RiotRootCertificate.Load();
            T.Equal(RiotRootCertificate.Sha256, root.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), "embedded root fingerprint");
            T.Check(LiveClient.ValidatesToRiotRoot(root, root, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors), "Riot root anchors");
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", key,
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var other = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            T.Check(!LiveClient.ValidatesToRiotRoot(other, root, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors), "foreign self-signed rejected");
            T.Check(!LiveClient.ValidatesToRiotRoot(root, root, System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable), "missing certificate rejected");
            using var client = new LiveClient();
            T.Equal(LiveTlsMode.RiotRoot, client.Mode, "default mode");
        });

        if (!ScreenshotRecognizer.IsChineseOcrAvailable)
        {
            await T.Case("live controller: synthetic frames", () => throw new SkipException("Simplified Chinese OCR not installed"));
            return;
        }

        var c = CatalogTests.Excerpt();
        var dir = Path.Combine(Path.GetTempPath(), "lolai-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            async Task<PixelImage> Frame(string name, params string[] ids)
            {
                var spec = new SyntheticScreens.Spec(1920, 1080, [.. ids.Select(id => new SyntheticScreens.Card(c.DisplayName(id), c.Get(id)!.Description.Split('\n')[0], id))]);
                var path = SyntheticScreens.Render(spec, dir, name);
                return await ImageCodec.DecodeAsync(await File.ReadAllBytesAsync(path), default);
            }
            var round1 = await Frame("r1", "ARAM_UltimateRevolution", "ARAM_SkilledSniper", "ARAM_CelestialBody");
            var reroll = await Frame("r1b", "ARAM_UltimateRevolution", "ARAM_StuckInHereWithMe", "ARAM_CelestialBody");
            var empty = await Frame("empty");
            var round2 = await Frame("r2", "ARAM_ItsCritical", "ARAM_WithHaste", "ARAM_ThreadtheNeedle");
            var single = await Frame("single", "ARAM_ItsCritical");
            var four = await Frame("four", "ARAM_UltimateRevolution", "ARAM_SkilledSniper", "ARAM_CelestialBody", "ARAM_WithHaste");

            await T.Case("live controller: detect, analyze, reroll, close, confirm by hotkey, next round", async () =>
            {
                var source = new FakeSource { Game = Game(), Frame = round1 };
                var view = new FakeView();
                var fake = new FakeAiProvider();
                var analyzer = new AugmentAnalyzer(fake, new());
                var prefs = Preferences.Load("config/champion-preferences.json");
                var dd = await ItemTests.SyntheticDataDragon(Path.Combine(dir, "dd"));
                var itemFake = new FakeAiProvider();
                var live = new LiveController(source, view, ScreenshotRecognizer.Create(), c, analyzer, dd, prefs, null,
                    new LiveOptions(GamePollInterval: TimeSpan.Zero, RecognizeInterval: TimeSpan.Zero), new ItemAdvisor(itemFake));
                var now = DateTimeOffset.UtcNow;
                async Task Tick() { now = now.AddSeconds(3); await live.TickAsync(now, default); await live.PendingAnalysis; await live.PendingItems; }

                await Tick();
                var s = view.Last!;
                T.Check(s.Visible && s.Round == 1 && s.Cards.Length == 3, $"round 1 shown: {s.Status}");
                T.Equal("终极变革", s.Recommendation, "rule recommendation (ultimate preference)");
                T.Check(s.Cards.Single(x => x.Id == "ARAM_SkilledSniper").Rank == 3, "non-ultimate ranked last");
                T.Check(s.GameRect == new PixelRect(100, 50, 1920, 1080), "overlay anchored to game rect");
                await live.PendingItems;
                T.Check(view.Last!.Items is { Length: 3 } && view.Last.Tactics is not null && itemFake.Calls == 0, "game start: local item advice, no AI call");
                live.RequestItems();
                await live.PendingItems;
                T.Check(view.Last!.Items is { Length: 3 } its && its.All(i => i.Id != 3031), "item advice shown, owned item excluded");
                T.Equal(1, itemFake.Calls, "identical item context requested again: served from cache");

                await Tick();
                T.Equal(1, fake.Calls, "unchanged frame: no new analysis");

                source.Frame = reroll;
                await Tick();
                s = view.Last!;
                T.Check(s.Round == 1 && s.Cards.Any(x => x.Id == "ARAM_StuckInHereWithMe") && fake.Calls == 2, "reroll re-analyzed in same round");

                source.Frame = empty;
                await Tick();
                await Tick();
                source.Frame = single;
                await Tick();
                T.Check(live.Session!.Snapshot().OpenRound == 1, "a lone matching title (e.g. HUD tooltip) never opens a round");
                T.Check(view.Last!.Status.Contains("未识别到所选") && view.Last.Manual is { Round: 1, Correction: false, Names.Length: 3 }, "screen closed, record buttons: " + view.Last.Status);
                T.Check(live.ConfirmChoice(1) && live.Session!.Snapshot().Confirmed.Single().Id == "ARAM_UltimateRevolution", "hotkey records pick");
                await Tick();
                T.Equal(2, itemFake.Calls, "confirmed augment refreshes item advice");
                T.Check(!live.ConfirmChoice(1), "no open round after recording");

                source.Frame = round2;
                await Tick();
                var snap = live.Session!.Snapshot();
                T.Check(snap.OpenRound == 2 && snap.HistoryComplete && view.Last!.Cards.Length == 3, "round 2 with complete history");

                T.Check(live.ConfirmChoice(2), "round 2 recorded");
                source.Frame = empty; await Tick(); await Tick();
                source.Frame = four;
                await Tick();
                T.Check(view.Last!.Round == 3 && view.Last.Cards.Length == 4 && view.Last.Cards.Count(x => x.Rank is not null) is 0 or 4, "four-card round analyzed");
                T.Check(live.ConfirmChoice(4) && live.Session!.Snapshot().Confirmed.Last().Id == "ARAM_WithHaste", "fourth card recorded with Alt+Shift+4");

                // Automatic pick: a click on card 2, then the screen closes -> recorded without a hotkey.
                source.Frame = empty; await Tick(); await Tick();
                source.Frame = round1;
                await Tick();
                T.Check(view.Last!.Round == 4 && source.Watching, "round 4 open; click watch on");
                var titles = live.LastReport!.Cards.Select(k => k.TitleBounds).ToArray();
                // A click low on card 1 (description), then on card 2's icon: the last click counts.
                source.Clicks.Add(new(100 + (int)titles[0].CenterX, 50 + titles[0].Bottom + 9 * titles[0].Height, now));
                source.Clicks.Add(new(100 + (int)titles[1].CenterX, 50 + titles[1].Y - 3 * titles[1].Height, now));
                source.Frame = empty; await Tick(); await Tick();
                var last = live.Session!.Snapshot().Confirmed.Last();
                T.Check(last.Round == 4 && last.Id == "ARAM_SkilledSniper" && view.Last!.Status.Contains("自动记录"), "auto-recorded from click: " + view.Last.Status);
                T.Check(!source.Watching, "click watch off after the screen closed");
                T.Check(view.Last!.Manual is { Round: 4, Correction: true, Recorded: not null }, "correction buttons after an automatic record");
                T.Check(live.ConfirmChoice(3) && live.Session.Snapshot().Confirmed.Last() is { Round: 4, Id: "ARAM_CelestialBody" }, "hotkey corrects the automatic record");

                // A click on a reroll button changes that card: the reroll clears the click, nothing auto-recorded.
                source.Frame = round2; await Tick();
                var t2 = live.LastReport!.Cards[0].TitleBounds;
                source.Clicks.Add(new(100 + (int)t2.CenterX, 50 + t2.Bottom + 20 * t2.Height, now));
                source.Frame = reroll; await Tick();
                source.Frame = empty; await Tick(); await Tick();
                T.Check(live.Session.Snapshot().OpenRound == 5 && view.Last!.Manual is { Round: 5, Correction: false }, "reroll click is not a pick; buttons shown");
                // Overlay button records it later, even after the next round has opened and closed (rounds are minutes apart).
                for (var i = 0; i < 4; i++) await Tick();
                source.Frame = round1; await Tick();
                source.Frame = empty; await Tick(); await Tick();
                T.Check(view.Last!.Manual is { Round: 6 }, "latest unrecorded round first");
                T.Check(live.RecordManual(6, 2) && view.Last!.Manual is { Round: 5 }, "round 6 recorded by button; round 5 next");
                var taken = live.Session.Snapshot().Confirmed.Select(x => x.Id).ToHashSet();
                var free = Array.FindIndex(view.Last!.Manual!.Names, n => !taken.Any(id => c.DisplayName(id) == n)) + 1;
                T.Check(!live.RecordManual(5, 99) && free > 0 && live.RecordManual(5, free) && view.Last!.Manual is null, "round 5 recorded late");
                var rounds = live.Session.Snapshot().Confirmed.Select(x => x.Round).ToArray();
                T.Check(rounds.SequenceEqual([1, 2, 3, 4, 5, 6]) && live.Session.Snapshot().HistoryComplete, "complete history: " + string.Join(",", rounds));

                // Reroll animation hides the cards briefly: the set reappearing with one card changed is the same round.
                source.Frame = round1; await Tick();
                var r7 = view.Last!.Round;
                source.Frame = empty; await Tick(); await Tick();
                source.Frame = reroll; await Tick();
                T.Check(view.Last!.Round == r7 && view.Last.Cards.Any(x => x.Id == "ARAM_StuckInHereWithMe") && view.Last.Manual is null, $"reroll after a brief close stays round {r7}: {view.Last.Round} {view.Last.Status}");

                source.Foreground = false;
                await Tick();
                T.Check(!view.Last!.Visible, "hidden when game not in front");
                source.Foreground = true;

                source.Game = Game(time: 5, champion: "Jinx");
                await Tick();
                T.Check(live.Session!.ChampionKey == "Jinx" && live.Session.Snapshot().Confirmed.Length == 0, "new game resets session");
            });

            await T.Case("live controller: non-Mayhem mode and no game are ignored", async () =>
            {
                var source = new FakeSource { Game = Game(mode: "ARAM"), Frame = round1 };
                var view = new FakeView();
                var live = new LiveController(source, view, ScreenshotRecognizer.Create(), c, new AugmentAnalyzer(new FakeAiProvider(), new()), null, [], null,
                    new LiveOptions(GamePollInterval: TimeSpan.Zero));
                await live.TickAsync(DateTimeOffset.UtcNow, default);
                T.Check(source.Captures == 0 && view.Last!.Status.Contains("不是海克斯大乱斗"), "no capture outside Mayhem");
                var none = new FakeSource { Frame = round1 };
                var live2 = new LiveController(none, view, ScreenshotRecognizer.Create(), c, new AugmentAnalyzer(new FakeAiProvider(), new()), null, [], null, new());
                await live2.TickAsync(DateTimeOffset.UtcNow, default);
                T.Check(none.Captures == 0 && !view.Last!.Visible, "no game: no capture, hidden");
            });
        }
        finally { Directory.Delete(dir, true); }
    }
}
