using LolAi.Core;

namespace LolAi.Recognition;

// Game data and window pixels for the live loop. Implementations only read the localhost Live
// Client API and capture the game window; they never touch game memory or send input.
public interface ILiveSource
{
    Task<GameSession?> ReadGameAsync(CancellationToken ct);   // null: no game / API not responding
    Task<GameFrame?> CaptureAsync(CancellationToken ct);        // null: window missing or minimized
    // Passive primary-button clicks (screen pixels) observed while watching is on; never sends input.
    void SetClickWatch(bool on) { }
    IReadOnlyList<ScreenClick> TakeClicks() => [];
}

public readonly record struct ScreenClick(int X, int Y, DateTimeOffset At);

public sealed record GameFrame(PixelImage Pixels, PixelRect ScreenRect, bool Foreground);

public interface ILiveView
{
    void Update(LiveViewState state);
}

public sealed record LiveCard(string Id, string Name, AugmentRarity Rarity, int? Rank, string? Strengths, string? Tradeoffs, string? Synergies);

// Manual record buttons on the overlay: a round that closed without a detected pick (Correction=false), or a
// recent automatic record that can be changed (Correction=true, Recorded = the recorded card's name).
public sealed record ManualPick(int Round, string[] Names, bool Correction, string? Recorded);

public sealed record LiveViewState(bool Visible, PixelRect? GameRect, string Header, string Status, LiveCard[] Cards,
    string? Recommendation, string? Basis, string[] Warnings, bool Busy, int? Round,
    ItemPick[]? Items = null, string? ItemStatus = null, string? Usage = null, string? Reroll = null,
    ItemPick? Boots = null, string? BootsNote = null, string? Tactics = null, ManualPick? Manual = null, string? Debug = null,
    string? ItemBasis = null);

// MinCards and the vertical band guard against HUD text (tooltips, scoreboard) that happens to
// match an augment title: the selection screen shows several cards across the middle of the window.
public sealed record LiveOptions(bool RequireMayhem = true, TimeSpan? GamePollInterval = null, TimeSpan? RecognizeInterval = null,
    int MinCards = 2, double BandTop = 0.25, double BandBottom = 0.8)
{
    public TimeSpan GamePoll => GamePollInterval ?? TimeSpan.FromSeconds(2);
    public TimeSpan Recognize => RecognizeInterval ?? TimeSpan.FromSeconds(2.5);
}

// Live loop: poll game data, capture the game window, recognize augment cards, track rounds and
// rerolls, analyze new options automatically (budgeted and cached), and push state to the overlay.
// The pick itself is recorded only when the user presses the confirm hotkey.
public sealed class LiveController(ILiveSource source, ILiveView view, ScreenshotRecognizer recognizer, AugmentCatalog catalog,
    AugmentAnalyzer analyzer, DataDragon? dataDragon, ChampionPreference[] preferences, IconSource? icons, LiveOptions options,
    ItemAdvisor? itemAdvisor = null)
{
    readonly LiveAugmentTracker tracker = new();
    readonly Dictionary<string, UltimateInfo?> ultimates = new();
    readonly Dictionary<string, ChampionAbility[]> abilities = new();
    readonly Dictionary<string, SpellTiming[]> spellTimings = new();
    // Ability augments: the champion ability each one acts on, read from the card text (this game only).
    readonly Dictionary<string, ChampionAbility> abilitySlots = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ChampionAbility> AbilitySlots => abilitySlots;
    GameSession? game;
    DateTimeOffset lastGamePoll = DateTimeOffset.MinValue, lastRecognize = DateTimeOffset.MinValue;
    double lastGameTime;
    ulong[]? lastSignature;
    GameFrame? lastFrame;
    CancellationTokenSource? analysisCts;
    AnalysisOutcome? outcome;
    string status = "等待对局…";
    string[] warnings = [];
    bool busy;
    // Automatic pick detection: a click on a card followed by the selection screen closing.
    PixelRect[] cardTitles = [];
    (int Index, DateTimeOffset At)? pendingClick;
    (int Round, string[] Options, DateTimeOffset At)? lastAuto;
    static readonly TimeSpan ClickToClose = TimeSpan.FromSeconds(15), CorrectionWindow = TimeSpan.FromSeconds(90),
        CorrectionButtons = TimeSpan.FromSeconds(25);
    // Rounds whose screen closed without a detected pick: recorded later with the overlay buttons or hotkeys.
    readonly List<(int Round, string[] Options)> unrecorded = [];
    DateTimeOffset closedAt = DateTimeOffset.MinValue;
    static readonly TimeSpan RerollGap = TimeSpan.FromSeconds(10), ButtonsFor = TimeSpan.FromMinutes(3);
    string? clickNote;
    string? tactics;   // attack priority, fixed for the game
    DateTimeOffset clock;
    DateTimeOffset lastItemRefresh = DateTimeOffset.MinValue;
    static readonly TimeSpan ItemRefreshInterval = TimeSpan.FromMinutes(1);
    string? aiAugmentKey;   // confirmed augments at the last AI item request
    // Raised with the frame when a round shows fewer than three cards (saved locally to diagnose a missed card).
    public event Action<GameFrame, int>? FewCards;
    // Item advice: refreshed when enemies, completed items or confirmed augments change, or on request.
    string? itemKey;
    ItemAdvice? itemAdvice;
    string? itemStatus;
    Task itemTask = Task.CompletedTask;

    public AugmentSession? Session { get; private set; }
    public Task PendingAnalysis { get; private set; } = Task.CompletedTask;
    public Task PendingItems => itemTask;
    public GameFrame? LastFrame => lastFrame;
    public RecognitionReport? LastReport { get; private set; }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(DateTimeOffset.UtcNow, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { status = "实时识别出错：" + e.GetBaseException().Message; Publish(null); }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
        analysisCts?.Cancel();
    }

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        clock = now;
        if (now - lastGamePoll >= options.GamePoll)
        {
            lastGamePoll = now;
            var next = await source.ReadGameAsync(ct);
            if (next is not null) OnGame(next);
            else if (game is not null) status = "本地对局 API 未响应（加载中或对局已结束）";
            game = next ?? game;
            if (next is null && Session is null) { status = "等待对局…（未检测到本地对局 API）"; Publish(null); return; }
        }
        if (game is null || Session is null) { Publish(null); return; }
        if (options.RequireMayhem && !game.IsMayhem)
        {
            status = $"当前模式 {game.Mode}，不是海克斯大乱斗";
            Publish(null);
            return;
        }
        MaybeRefreshItems(force: false, ct);

        var frame = await source.CaptureAsync(ct);
        if (frame is null || !frame.Foreground) { Publish(frame); return; }   // hidden when the game is not in front
        lastFrame = frame;
        ProcessClicks(frame.ScreenRect);
        var signature = Signature(frame.Pixels);
        var changed = lastSignature is null || Distance(signature, lastSignature) > 6;
        var due = now - lastRecognize >= (tracker.ScreenVisible ? options.Recognize : options.Recognize * 2);
        if (!changed && !due) { Publish(frame); return; }
        lastSignature = signature;
        lastRecognize = now;

        var report = await Task.Run(() => recognizer.RecognizeAsync(frame.Pixels, catalog, icons, ct), ct);
        LastReport = report;
        var inBand = report.Cards.Where(c => c.TitleBounds.CenterY >= report.Height * options.BandTop &&
            c.TitleBounds.CenterY <= report.Height * options.BandBottom).ToArray();
        if (inBand.Length < options.MinCards) report = report with { Cards = [] };
        else if (inBand.Length != report.Cards.Length) report = report with { Cards = inBand };
        var confident = report.Cards.Where(c => c.Status == CardStatus.Recognized && c.Match.Single is not null).Select(c => c.Match.Single!.Id).ToArray();
        await ResolveAbilitySlotsAsync(report.Cards, ct);
        var partial = report.Cards.Length > 0 && confident.Length != report.Cards.Length;
        var distinct = confident.Distinct(StringComparer.Ordinal).Count() == confident.Length;
        var ev = tracker.Observe(report.Cards.Length == 0 ? null : distinct ? confident : null, partial || !distinct);
        if (!partial && distinct && confident.Length > 0) cardTitles = [.. report.Cards.Select(c => c.TitleBounds)];
        warnings = partial ? ["有卡片未能确定识别，等待下一帧…"] : [];
        HandleEvent(ev, ct);
        Publish(frame);
    }

    async Task ResolveAbilitySlotsAsync(RecognizedCard[] cards, CancellationToken ct)
    {
        if (Session is not { } session || dataDragon is null) return;
        var pending = cards.Where(c => c.Status == CardStatus.Recognized && c.Match.Single is { } a &&
            AbilityAugments.NeedsSlot(a) && !abilitySlots.ContainsKey(a.Id)).ToArray();
        if (pending.Length == 0) return;
        var key = session.ChampionKey;
        if (!abilities.TryGetValue(key, out var list))
        {
            try { list = await dataDragon.AbilitiesAsync(key, ct); } catch (Exception) when (!ct.IsCancellationRequested) { list = []; }
            abilities[key] = list;
        }
        foreach (var c in pending)
            if (AbilityAugments.Resolve(c.Match.Single!, c.Body, list) is { } ability) abilitySlots[c.Match.Single!.Id] = ability;
    }

    void OnGame(GameSession next)
    {
        var self = next.Self;
        var key = self?.ChampionKey;
        var newGame = Session is null || key is null || !string.Equals(Session.ChampionKey, key, StringComparison.OrdinalIgnoreCase) ||
            next.GameTime + 10 < lastGameTime;
        lastGameTime = next.GameTime;
        if (key is null) { status = "无法确定自己的英雄"; return; }
        if (newGame)
        {
            Session = new AugmentSession(catalog.Version, key, startedFromFirstRound: next.GameTime < 90);
            abilitySlots.Clear();
            unrecorded.Clear();
            lastAuto = null;
            tactics = null;
            aiAugmentKey = null;
            tracker.Reset();
            analysisCts?.Cancel();
            outcome = null;
            analyzer.ResetSession();
            itemAdvisor?.ResetSession();
            itemKey = null;
            itemAdvice = null;
            itemStatus = null;
        }
        // Keep round-specific prompts (e.g. "press Alt+Shift+1–4") until something else replaces them.
        if (newGame || status.StartsWith("本地对局 API") || status.StartsWith("等待对局") || status.StartsWith("无法确定"))
            status = "对局中 · 等待海克斯选择界面";
    }

    void HandleEvent(LiveEvent ev, CancellationToken ct)
    {
        var session = Session!;
        var snap = session.Snapshot();
        switch (ev.Kind)
        {
            case LiveEventKind.NewRound when snap.OpenRound is not null && snap.Options.SequenceEqual(ev.Options, StringComparer.Ordinal):
                status = "海克斯选择中";   // flicker: same still-open round
                break;
            case LiveEventKind.NewRound:
            case LiveEventKind.Reroll:
            {
                // The reroll animation can hide the cards long enough to look like a closed screen: a "new" set that
                // appears soon after an unrecorded close and keeps all but one card is the same round, rerolled.
                var sameRound = ev.Kind == LiveEventKind.NewRound && snap.OpenRound is int still && unrecorded.Any(u => u.Round == still) &&
                    clock - closedAt <= RerollGap && ev.Options.Intersect(snap.Options).Count() >= Math.Max(1, snap.Options.Length - 1);
                if (sameRound) unrecorded.RemoveAll(u => u.Round == snap.OpenRound);
                var lastRound = Math.Max(snap.OpenRound ?? 0, snap.Confirmed.Length == 0 ? 0 : snap.Confirmed.Max(c => c.Round));
                var round = (ev.Kind == LiveEventKind.Reroll || sameRound) && snap.OpenRound is int open ? open : lastRound + 1;
                pendingClick = null;   // a reroll click must never count as a pick
                try { session.ObserveOptions(round, ev.Options); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException) { status = "无法记录选项：" + e.Message; return; }
                status = ev.Kind == LiveEventKind.Reroll || sameRound ? $"第 {round} 轮 · 已重随，重新分析…" : $"第 {round} 轮 · 分析中…";
                if (ev.Options.Length < 3 && lastFrame is { } few) FewCards?.Invoke(few, round);
                StartAnalysis(ct);
                break;
            }
            case LiveEventKind.ScreenClosed:
                closedAt = clock;
                if (snap.OpenRound is int r && pendingClick is { } click && clock - click.At <= ClickToClose &&
                    click.Index < snap.Options.Length && session.TryConfirm(r, snap.Revision, snap.Options[click.Index]))
                {
                    lastAuto = (r, snap.Options, clock);
                    analysisCts?.Cancel();
                    busy = false;
                    outcome = null;
                    status = $"已自动记录第 {r} 轮：{catalog.DisplayName(snap.Options[click.Index])}（如有误，点悬浮框按钮或按 Alt+Shift+数字键更正）";
                    itemKey = null;
                }
                else if (snap.OpenRound is int open2)
                {
                    unrecorded.RemoveAll(u => u.Round == open2);
                    unrecorded.Add((open2, snap.Options));
                    status = $"第 {open2} 轮未识别到所选 · 点悬浮框里的海克斯记录（或 Alt+Shift+数字键）";
                }
                else status = "对局中 · 等待海克斯选择界面";
                pendingClick = null;
                break;
        }
        source.SetClickWatch(tracker.ScreenVisible && Session?.Snapshot().OpenRound is not null);
    }

    void StartAnalysis(CancellationToken ct)
    {
        analysisCts?.Cancel();
        analysisCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = analysisCts.Token;
        outcome = null;
        busy = true;
        PendingAnalysis = AnalyzeAsync(token);
    }

    async Task AnalyzeAsync(CancellationToken ct)
    {
        try
        {
            var context = await BuildContextAsync(ct);
            if (context is null) return;
            var result = await analyzer.AnalyzeAsync(context, ct);
            if (Session?.Snapshot().Revision != result.Revision) return;   // rerolled or recorded meanwhile: stale
            outcome = result;
            status = result.Result is null ? result.Message : result.Status == AnalysisStatus.Cached ? "分析完成（缓存）" : "分析完成";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { status = "分析失败：" + e.GetBaseException().Message; }
        finally
        {
            if (!ct.IsCancellationRequested) { busy = false; Publish(lastFrame); }
        }
    }

    async Task<AnalysisContext?> BuildContextAsync(CancellationToken ct)
    {
        if (Session is not { } session || game is not { } g || g.Self is not { } self) return null;
        var key = session.ChampionKey;
        if (!ultimates.TryGetValue(key, out var ult) && dataDragon is not null)
        {
            try { ult = await dataDragon.UltimateAsync(key, ct); } catch (Exception) when (!ct.IsCancellationRequested) { ult = null; }
            ultimates[key] = ult;
        }
        var champ = dataDragon?.FindChampion(key);
        var pref = preferences.FirstOrDefault(p => p.ChampionKey.Equals(key, StringComparison.OrdinalIgnoreCase));
        var items = self.ItemIds.Select(id => dataDragon?.Item(dataDragon.Canonical(id)) ?? new ItemRef(id, null, false));
        if (!abilities.TryGetValue(key, out var kit) && dataDragon is not null)
        {
            try { kit = await dataDragon.AbilitiesAsync(key, ct); } catch (Exception) when (!ct.IsCancellationRequested) { kit = []; }
            abilities[key] = kit;
        }
        if (!spellTimings.TryGetValue(key, out var spells) && dataDragon is not null)
        {
            try { spells = await dataDragon.SpellTimingsAsync(key, ct); } catch (Exception) when (!ct.IsCancellationRequested) { spells = []; }
            spellTimings[key] = spells;
        }
        var itemUltimateHaste = Completed(self).Sum(UltimatePlanner.UltimateHaste);
        // Projection runs the simulator (CPU): keep it off the caller's thread.
        return await Task.Run(() => AnalysisContext.Build(catalog, session.Snapshot(), new ChampionFact(key, champ?.Name, ult, kit, spells, itemUltimateHaste, dataDragon?.Profile(key)), g.SelfLevel is >= 1 and <= 30 ? g.SelfLevel : null,
            g.Allies.Select(p => p.ChampionKey), g.Enemies.Select(p => p.ChampionKey), items, pref, null, g.SelfStats,
            g.UltimateRank is >= 0 and <= 3 ? g.UltimateRank : null, abilitySlots), ct);
    }

    ItemInfo[] Completed(Player p) => dataDragon is null ? [] : [.. p.ItemIds.Select(dataDragon.Canonical).Select(dataDragon.CompletedItem).OfType<ItemInfo>()];

    // Hotkey (Alt+Shift+I): refresh item advice now even if nothing changed.
    public void RequestItems(CancellationToken ct = default) => MaybeRefreshItems(force: true, ct);

    void MaybeRefreshItems(bool force, CancellationToken ct)
    {
        if (itemAdvisor is null || dataDragon is null || game?.Self is not { } self || Session is not { } session || !itemTask.IsCompleted) return;
        var snap = session.Snapshot();
        var owned = Completed(self).Select(i => i.Id).Order();
        // Enemy items matter only when the enemy team is considered (not for ultimate-priority champions), and only as
        // the team profile the rules use (damage type, armor/resist stacking, healing): a new item of the same kind
        // does not change the advice, so it does not trigger a refresh.
        var ignoresEnemies = Preferences.UltimatePriority(preferences.FirstOrDefault(p => p.ChampionKey.Equals(session.ChampionKey, StringComparison.OrdinalIgnoreCase)));
        var enemyItems = game.Enemies.SelectMany(e => Completed(e)).ToArray();
        int Count(params string[] tags) => enemyItems.Count(i => i.Tags.Any(tags.Contains));
        var enemies = string.Join(",", game.Enemies.Select(e => e.ChampionKey).Order(StringComparer.Ordinal)) +
            (ignoresEnemies ? "" : $":ap{Count("SpellDamage") / 3}ad{Count("Damage", "CriticalStrike") / 3}ar{Count("Armor") / 2}mr{Count("SpellBlock") / 2}" +
                $"heal{game.Enemies.Count(e => Completed(e).Any(i => i.Tags.Any(t => t is "LifeSteal" or "SpellVamp" or "HealthRegen")))}");
        var ownKey = string.Join(",", owned) + "|" + string.Join(",", snap.Confirmed.Select(c => c.Id));
        var key = enemies + "|" + ownKey;
        if (!force && key == itemKey) return;
        // Own completed items or augments: refresh now. Enemy profile only: at most once a minute.
        var ownChanged = itemKey is null || !itemKey.EndsWith("|" + ownKey, StringComparison.Ordinal);
        if (!force && !ownChanged && clock - lastItemRefresh < ItemRefreshInterval) return;   // retried on a later tick
        lastItemRefresh = clock;
        itemKey = key;
        // Owner decision: the AI is asked only when a new augment is confirmed (or on the hotkey); everything else
        // (game start, bought items, enemy items) is local rule scoring on top of the last AI advice: no tokens.
        var augmentKey = string.Join(",", snap.Confirmed.Select(c => c.Id));
        var useAi = force || (snap.Confirmed.Length > 0 && augmentKey != aiAugmentKey);
        if (useAi) { aiAugmentKey = augmentKey; itemStatus = "出装建议生成中…"; }
        var g = game;
        itemTask = RecommendItemsAsync(g, session.ChampionKey, snap, useAi, ct);
    }

    async Task RecommendItemsAsync(GameSession g, string championKey, AugmentSnapshot snap, bool useAi, CancellationToken ct)
    {
        try
        {
            if (!ultimates.TryGetValue(championKey, out var ult))
            {
                try { ult = await dataDragon!.UltimateAsync(championKey, ct); } catch (Exception) when (!ct.IsCancellationRequested) { ult = null; }
                ultimates[championKey] = ult;
            }
            TeamMember Member(Player p, bool withItems)
            {
                var c = dataDragon!.FindChampion(p.ChampionKey);
                var built = withItems ? Completed(p) : [];
                return new(p.ChampionKey, c?.Tags ?? [], c?.Attack ?? 0, c?.Magic ?? 0,
                    built.Length == 0 ? null : [.. built.SelectMany(i => i.Tags)], built.Length == 0 ? null : [.. built.Select(i => i.Name)], c?.Name);
            }
            var champ = dataDragon!.FindChampion(championKey);
            var augments = snap.Confirmed.Where(c => catalog.Get(c.Id) is not null)
                .Select(c => AbilityAugments.Fact(catalog, c.Id, abilitySlots)).ToArray();
            var context = ItemAdvisor.BuildContext(catalog.Data.Patch, new ChampionFact(championKey, champ?.Name, ult), champ?.Tags ?? [],
                g.SelfLevel, g.SelfStats, [.. g.Allies.Select(p => Member(p, false))], [.. g.Enemies.Select(p => Member(p, true))],
                [.. g.Self!.ItemIds.Select(dataDragon.Canonical).Select(dataDragon.Item)], augments,
                preferences.FirstOrDefault(p => p.ChampionKey.Equals(championKey, StringComparison.OrdinalIgnoreCase)), dataDragon.CompletedItems, dataDragon.AugmentItems, dataDragon.ItemGroups);
            // Previous picks the player has started (owns components of) stay first.
            var building = ItemAdvisor.Building(itemAdvice?.Picks.Select(p => p.Id) ?? [], g.Self!.ItemIds.Select(dataDragon.Canonical), dataDragon.CompletedItem);
            if (building.Length > 0) context = context with { Building = building };
            if (!useAi)
            {
                var local = ItemAdvisor.RuleAdvice(context, itemAdvice, dataDragon.CompletedItems);
                tactics ??= local.Tactics;   // owner decision: the attack priority is set once per game and never changes
                itemAdvice = local with { Tactics = tactics };
                return;
            }
            // Keep advice stable: the model sees its last picks (still unowned) and changes them only for a clear reason.
            var previous = itemAdvice?.Picks.Where(p => context.Candidates.Any(c => c.Id == p.Id)).Select(p => p.Id).ToArray();
            if (previous is { Length: > 0 }) context = context with { Previous = previous };
            var result = await itemAdvisor!.RecommendAsync(context, ct);
            if (Session?.ChampionKey != championKey) return;
            if (result.Advice is { } advice)
            {
                tactics ??= advice.Tactics;
                itemAdvice = ItemAdvisor.KeepBuilding(advice, context) with { Tactics = tactics };
            }
            else if (itemAdvice is null)   // AI unavailable or over budget: local advice instead of nothing
                itemAdvice = ItemAdvisor.RuleAdvice(context, null, dataDragon.CompletedItems) with { Tactics = tactics };
            itemStatus = result.Ok ? null : result.Message;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { itemStatus = "出装建议失败：" + e.GetBaseException().Message; }
        finally { if (!ct.IsCancellationRequested) Publish(lastFrame); }
    }

    // Hotkey: the user states which card they actually picked (1-based screen order).
    // Maps passive clicks onto the last recognized card columns: any click in a card's column, from well above
    // its title (icon) to well below it (description), is a pick candidate. A click on a reroll button changes
    // that card, and the reroll event clears the candidate, so a low click never needs to be rejected here.
    void ProcessClicks(PixelRect game)
    {
        foreach (var click in source.TakeClicks())
        {
            if (cardTitles.Length == 0 || Session?.Snapshot().OpenRound is null) continue;
            int x = click.X - game.X, y = click.Y - game.Y;
            var spacing = cardTitles.Length > 1
                ? cardTitles.Zip(cardTitles.Skip(1), (a, b) => b.CenterX - a.CenterX).Average()
                : cardTitles[0].Width * 2.2;
            var hit = -1;
            for (var i = 0; i < cardTitles.Length; i++)
            {
                var t = cardTitles[i];
                if (Math.Abs(x - t.CenterX) > spacing / 2) continue;
                var h = Math.Max(8, t.Height);
                if (y >= t.Y - 12 * h && y <= t.Bottom + 14 * h) { pendingClick = (i, click.At); hit = i; }
                break;
            }
            // Diagnostics (live.log): click position relative to the card titles, no image data.
            clickNote = $"click({x},{y})→{(hit < 0 ? "-" : (hit + 1).ToString())} titles=" +
                string.Join(";", cardTitles.Select(t => $"{t.CenterX:0},{t.Y:0},h{t.Height:0}"));
        }
    }

    public bool ConfirmChoice(int index)
    {
        if (Session is not { } session) return false;
        var snap = session.Snapshot();
        // Correct a recent automatic record (wrong card detected).
        if (snap.OpenRound is null && lastAuto is { } auto && clock - auto.At <= CorrectionWindow &&
            index >= 1 && index <= auto.Options.Length)
        {
            var wanted = auto.Options[index - 1];
            if (snap.Confirmed.Any(c => c.Round == auto.Round && c.Id == wanted)) return true;
            if (!session.RemoveConfirmed(auto.Round) || !session.ConfirmManual(auto.Round, wanted)) return false;
            lastAuto = null;
            status = $"已更正第 {auto.Round} 轮：{catalog.DisplayName(wanted)}";
            itemKey = null;
            Publish(lastFrame);
            return true;
        }
        // The open selection screen comes first; otherwise the latest round that closed without a recorded pick.
        if (!tracker.ScreenVisible && unrecorded.Count > 0) return RecordManual(unrecorded[^1].Round, index);
        if (snap.OpenRound is not int round || index < 1 || index > snap.Options.Length) return false;
        var id = snap.Options[index - 1];
        if (!session.TryConfirm(round, snap.Revision, id)) return false;
        unrecorded.RemoveAll(u => u.Round == round);
        analysisCts?.Cancel();
        busy = false;
        outcome = null;
        itemKey = null;
        status = $"已记录第 {round} 轮：{catalog.DisplayName(id)}";
        Publish(lastFrame);
        return true;
    }

    // Overlay button: record (or correct) the pick of `round` as its `index`-th card (1-based screen order).
    public bool RecordManual(int round, int index)
    {
        if (Session is not { } session) return false;
        if (lastAuto is { } auto && auto.Round == round && unrecorded.All(u => u.Round != round)) return ConfirmChoice(index);
        var pending = unrecorded.FirstOrDefault(u => u.Round == round);
        if (pending.Options is null || index < 1 || index > pending.Options.Length) return false;
        var id = pending.Options[index - 1];
        var snap = session.Snapshot();
        var ok = snap.OpenRound == round ? session.TryConfirm(round, snap.Revision, id) : session.ConfirmManual(round, id);
        if (!ok) return false;
        unrecorded.RemoveAll(u => u.Round == round);
        if (snap.OpenRound == round) { analysisCts?.Cancel(); busy = false; outcome = null; }
        itemKey = null;
        status = $"已记录第 {round} 轮：{catalog.DisplayName(id)}";
        Publish(lastFrame);
        return true;
    }

    ManualPick? Manual()
    {
        if (tracker.ScreenVisible || Session is not { } session) return null;
        if (unrecorded.Count > 0 && clock - closedAt <= ButtonsFor)
        {
            var (round, options) = unrecorded[^1];
            return new(round, [.. options.Select(catalog.DisplayName)], false, null);
        }
        if (lastAuto is { } auto && clock - auto.At <= CorrectionButtons &&
            session.Snapshot().Confirmed.FirstOrDefault(c => c.Round == auto.Round) is { } recorded)
            return new(auto.Round, [.. auto.Options.Select(catalog.DisplayName)], true, catalog.DisplayName(recorded.Id));
        return null;
    }

    void Publish(GameFrame? frame)
    {
        var snap = Session?.Snapshot();
        var cards = Array.Empty<LiveCard>();
        string? recommendation = null, basis = null, reroll = null;
        if (snap is { OpenRound: not null })
        {
            var result = outcome?.Revision == snap.Revision ? outcome.Result : null;
            cards = [.. snap.Options.Select(id =>
            {
                var e = catalog.Get(id)!;
                var o = result?.Options.FirstOrDefault(x => x.Id == id);
                var rank = result is { Ranking.Length: > 0 } ? Array.IndexOf(result.Ranking, id) + 1 : (int?)null;
                return new LiveCard(id, e.Name(catalog.Data.PrimaryLocale), e.Rarity, rank, o?.Strengths, o?.Tradeoffs, o?.Synergies);
            })];
            if (result is { Ranking.Length: > 0 }) recommendation = catalog.DisplayName(result.Ranking[0]);
            basis = result?.RankingBasis;
            if (result?.Reroll is { } r && snap.Options.Contains(r)) reroll = catalog.DisplayName(r);
        }
        var self = game?.Self;
        var header = self is null ? "LOL-AI" : $"LOL-AI · {dataDragon?.FindChampion(self.ChampionKey)?.Name ?? self.ChampionKey}" +
            (game?.SelfLevel is int lvl ? $" Lv{lvl}" : "") + (snap is null ? "" : $" · 已记录 {snap.Confirmed.Length} 个海克斯" + (snap.HistoryComplete ? "" : "（不完整）"));
        var extra = outcome?.Result?.Warnings ?? [];
        view.Update(new(frame is { Foreground: true } && Session is not null, frame?.ScreenRect, header, status, cards,
            recommendation, basis, [.. warnings, .. extra], busy, snap?.OpenRound, itemAdvice?.Picks, itemStatus, UsageSummary(), reroll,
            itemAdvice?.Boots, itemAdvice?.BootsNote, itemAdvice?.Tactics, Manual(),
            $"own={string.Join(",", self?.ItemIds ?? [])} {clickNote}", itemAdvice?.Basis));
    }

    public string UsageSummary()
    {
        var a = analyzer.SessionUsage;
        var i = itemAdvisor?.SessionUsage ?? AiUsage.Zero;
        var calls = analyzer.CallsThisSession + (itemAdvisor?.CallsThisSession ?? 0);
        return $"AI 请求 {calls} 次（海克斯 {analyzer.CallsThisSession}，出装 {itemAdvisor?.CallsThisSession ?? 0}）· 输入 {a.InputTokens + i.InputTokens}" +
            $"（缓存 {a.CachedInputTokens + i.CachedInputTokens}）· 输出 {a.OutputTokens + i.OutputTokens} tokens";
    }

    // 32x18 grayscale thumbnail packed as luminance values, for cheap change detection.
    static ulong[] Signature(PixelImage image)
    {
        var small = image.Resize(32, 18);
        var values = new ulong[32 * 18];
        for (var i = 0; i < values.Length; i++)
            values[i] = PixelImage.Luma(small.Bgra[i * 4], small.Bgra[i * 4 + 1], small.Bgra[i * 4 + 2]);
        return values;
    }

    static double Distance(ulong[] a, ulong[] b) =>
        a.Length != b.Length ? double.MaxValue : a.Zip(b).Average(p => Math.Abs((double)p.First - p.Second));
}
