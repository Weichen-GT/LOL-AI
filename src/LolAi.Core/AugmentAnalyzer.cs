using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LolAi.Core;

public sealed record OptionAnalysis(string Id, string Strengths, string Tradeoffs, string Synergies, string Uncertainty);
// Reroll: the offered card most worth rerolling when no option suits the champion or the chosen direction (null: pick now).
public sealed record AnalysisResult(OptionAnalysis[] Options, string[] Ranking, string RankingBasis, bool InsufficientData, string[] Warnings,
    string? Reroll = null);

public enum AnalysisStatus { Completed, Cached, BudgetExhausted, Failed, Invalid }

public sealed record AnalysisOutcome(AnalysisStatus Status, string ContextHash, int Revision, AnalysisResult? Result,
    string Message, AiUsage Usage, AiErrorKind? Error = null)
{
    public bool HasResult => Result is not null;
}

public sealed record AnalyzerOptions(int MaxOutputTokens = 800, int MaxCallsPerSession = 12, int CacheSize = 32)
{
    public static AnalyzerOptions FromEnvironment()
    {
        static int Read(string name, int fallback, int min, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v >= min && v <= max ? v : fallback;
        return new(Read("LOLAI_MAX_OUTPUT_TOKENS", 800, 64, 4000), Read("LOLAI_MAX_CALLS", 24, 0, 200));
    }
}

public sealed record AiPricing(decimal InputPerMillion, decimal CachedInputPerMillion, decimal OutputPerMillion)
{
    // Only user-supplied, verified prices are used; nothing is hardcoded.
    public static AiPricing? FromEnvironment()
    {
        static decimal? Read(string n) => decimal.TryParse(Environment.GetEnvironmentVariable(n),
            System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;
        return Read("LOLAI_PRICE_INPUT_PER_MTOK") is { } i && Read("LOLAI_PRICE_OUTPUT_PER_MTOK") is { } o
            ? new(i, Read("LOLAI_PRICE_CACHED_INPUT_PER_MTOK") ?? i, o) : null;
    }

    public decimal Estimate(AiUsage u) =>
        ((u.InputTokens - u.CachedInputTokens) * InputPerMillion + u.CachedInputTokens * CachedInputPerMillion +
         u.OutputTokens * OutputPerMillion) / 1_000_000m;
}

// Explicit, user-triggered offline analysis. Deduplicates by canonical context hash, coalesces
// identical in-flight requests, enforces a per-session call budget, validates structured output.
public sealed partial class AugmentAnalyzer(IAiProvider provider, AnalyzerOptions options)
{
    public const string PromptVersion = "augment-live-v10";
    readonly object gate = new();
    readonly Dictionary<string, AnalysisResult> cache = new();
    readonly LinkedList<string> order = new();
    readonly Dictionary<string, Task<AnalysisOutcome>> inflight = new();

    public IAiProvider Provider => provider;
    public int CallsThisSession { get; private set; }
    public int CacheHits { get; private set; }
    public AiUsage SessionUsage { get; private set; } = AiUsage.Zero;
    public int CallsRemaining => Math.Max(0, options.MaxCallsPerSession - CallsThisSession);

    public void ResetSession()
    {
        lock (gate) { CallsThisSession = 0; CacheHits = 0; SessionUsage = AiUsage.Zero; }
    }

    public static readonly string Instructions =
        "你是《英雄联盟》海克斯大乱斗（ARAM Mayhem）的海克斯选择助手。只使用输入中提供的海克斯效果、英雄与装备信息；" +
        "不得编造数值、机制、版本改动、胜率或评分。effectComplete=false 或“?”表示数值未知，必须在 uncertainty 中说明。" +
        "效果中的“某技能”表示该海克斯作用于游戏指定的某个技能但未识别出是哪个（可能是终极技能），必须在 uncertainty 中说明；已识别的会写成“Q技能「名称」”或“终极技能（R「名称」）”。" +
        "stats 是当前对局的实时属性；ultimateCooldownEstimate 仅按通用技能急速估算，不含终极技能急速、重置与充能。" +
        "history.complete=false 表示前序选择不完整，不要假设未知的选择。区分机制事实与推测。preference 写明玩家偏好及其优先级，按其执行。" +
        "为每个 options 中的 id 输出一项（不可增删），用简体中文，玩家在对局中只有几秒，文字极简：每个字段不超过 20 字，不写客套与解释性铺垫。" +
        "champion.kit 是英雄被动与 Q/W/E/R 的简述（可能截断），options 的 ultimate 字段是该海克斯与大招的关系（人工分类）。" +
        "champion.profile 是英雄的伤害类型与构筑方向；options 的 fit 是该海克斯奖励的构筑方向与英雄的契合度（人工分类，非胜率）：没有大招主线时是主要排序依据，但仍要对照技能判断（如“看英雄机制”需检查 kit）。" +
        "combos 是该英雄与当前选项或已选海克斯相关的组合：[大招频率] 为按版本技能数据模拟的上限，[其它玩法] 为网络来源、机制与原文一致的特殊玩法；均含加点与来源级别，相关时在理由中给出加点，并说明不是实战胜率。" +
        "strategy 是玩家的定调规则（前两张海克斯定主线：无限大招 > 特殊玩法 > 常规最优），按它排序；options 的 ultimateProjection 是拿这张牌前后的模拟大招间隔（按当前急速，不含尚未购买的装备），用它判断后期大招牌是值得改道、只作额外收益，还是不值得；与主线互斥的玩法要说明互斥。" +
        "结合英雄（含大招机制）、等级与属性、阵容、已有海克斯和装备，逐一检查每个选项与该英雄技能和现有装备的具体配合（例如效果按某类伤害、普攻、技能或某种属性放大）；给出 ranking（按 id 由优到劣，须包含全部选项），rankingBasis 不超过 20 字、直接给结论（如“大招3秒一次，E点4级”），相关时含加点；" +
        "reroll：每个栏位可单独重随（剩余次数输入中未知）。只有当全部选项都明显不合适时（fit 为无关或不契合，或有大招主线却都与大招无关），填最差那张的 id 作为建议重随；有可取选项时为空字符串。" +
        "只有信息严重不足以比较时，ranking 才为空数组且 insufficientData=true。";

    public static JsonObject Schema()
    {
        static JsonObject Str() => new() { ["type"] = "string" };
        return new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["required"] = new JsonArray("options", "ranking", "rankingBasis", "reroll", "insufficientData"),
            ["properties"] = new JsonObject
            {
                ["options"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object", ["additionalProperties"] = false,
                        ["required"] = new JsonArray("id", "strengths", "tradeoffs", "synergies", "uncertainty"),
                        ["properties"] = new JsonObject
                        {
                            ["id"] = Str(), ["strengths"] = Str(), ["tradeoffs"] = Str(),
                            ["synergies"] = Str(), ["uncertainty"] = Str()
                        }
                    }
                },
                ["ranking"] = new JsonObject { ["type"] = "array", ["items"] = Str() },
                ["rankingBasis"] = Str(),
                ["reroll"] = Str(),
                ["insufficientData"] = new JsonObject { ["type"] = "boolean" }
            }
        };
    }

    public bool TryGetCached(AnalysisContext context, out AnalysisResult? result)
    {
        lock (gate) return cache.TryGetValue(context.Hash(provider.Model, PromptVersion), out result);
    }

    public Task<AnalysisOutcome> AnalyzeAsync(AnalysisContext context, CancellationToken ct)
    {
        var hash = context.Hash(provider.Model, PromptVersion);
        lock (gate)
        {
            if (cache.TryGetValue(hash, out var hit))
            {
                CacheHits++;
                Touch(hash);
                return Task.FromResult(new AnalysisOutcome(AnalysisStatus.Cached, hash, context.Revision, hit,
                    "相同输入，使用缓存结果（未发送请求）。", AiUsage.Zero));
            }
            if (inflight.TryGetValue(hash, out var running)) return running;
            // Owner decision (token saving): when the rules leave no real choice, answer locally without a request.
            if (RuleShortcut(context) is { } rule)
            {
                RuleAnswers++;
                cache[hash] = rule;
                Touch(hash);
                return Task.FromResult(new AnalysisOutcome(AnalysisStatus.Completed, hash, context.Revision, rule,
                    "规则判断（未请求 AI）。", AiUsage.Zero));
            }
            if (CallsThisSession >= options.MaxCallsPerSession)
                return Task.FromResult(new AnalysisOutcome(AnalysisStatus.BudgetExhausted, hash, context.Revision, null,
                    $"本局分析次数已达上限（{options.MaxCallsPerSession}）。", AiUsage.Zero));
            CallsThisSession++;
            var task = RunAsync(context, hash, ct);
            inflight[hash] = task;
            _ = task.ContinueWith(_ => { lock (gate) inflight.Remove(hash); }, TaskScheduler.Default);
            return task;
        }
    }

    public int RuleAnswers { get; private set; }

    // A decisive case: exactly one card clearly fits and every other card is unrelated or worse — for an
    // ultimate-priority champion the only card that raises ultimate frequency, otherwise the only card that fits
    // the build. Special playstyles (combos) always go to the model.
    public static AnalysisResult? RuleShortcut(AnalysisContext context)
    {
        if (context.Options.Length < 2 || context.Combos is { Length: > 0 }) return null;
        string? basis = null;
        var prefersUlt = context.PreferenceGuidance?.Contains("大招") == true;
        if (prefersUlt)
        {
            var ranks = context.Options.Select(o => UltimateTags.RankOf(o.Ultimate)).ToArray();
            if (ranks.Count(r => r == 0) == 1 && ranks.All(r => r == 0 || r >= UltimateTags.Unrelated)) basis = "规则：唯一提升大招频率的选项，其余与大招无关";
        }
        else if (context.Options.All(o => o.Fit is not null))
        {
            var ranks = context.Options.Select(o => AugmentAxes.RankOf(o.Fit)).ToArray();
            if (ranks.Count(r => r == AugmentAxes.Fits) == 1 && ranks.All(r => r == AugmentAxes.Fits || r >= AugmentAxes.Unrelated))
                basis = "规则：唯一契合你构筑的选项，其余无关或不契合";
        }
        if (basis is null) return null;
        var input = context.ToPromptJson();
        var response = new FakeAiProvider().CompleteAsync(new(Instructions, input, "augment_offline_review", Schema(), 800), default).GetAwaiter().GetResult();
        if (!TryValidate(response.Text, context, input, out var result, out _) || result is not { Ranking.Length: > 0 }) return null;
        return result with { RankingBasis = basis };
    }

    async Task<AnalysisOutcome> RunAsync(AnalysisContext context, string hash, CancellationToken ct)
    {
        await Task.Yield();
        var input = context.ToPromptJson();
        AiResponse response;
        try
        {
            response = await provider.CompleteAsync(new(Instructions, input, "augment_offline_review", Schema(), options.MaxOutputTokens), ct);
        }
        catch (AiProviderException e)
        {
            AddUsage(e.Usage ?? AiUsage.Zero);
            return new(AnalysisStatus.Failed, hash, context.Revision, null, e.Message, e.Usage ?? AiUsage.Zero, e.Kind);
        }
        AddUsage(response.Usage);
        if (!TryValidate(response.Text, context, input, out var result, out var error))
            return new(AnalysisStatus.Invalid, hash, context.Revision, null, "结果无效：" + error, response.Usage, AiErrorKind.Malformed);
        lock (gate)
        {
            cache[hash] = result!;
            Touch(hash);
            while (order.Count > options.CacheSize) { cache.Remove(order.Last!.Value); order.RemoveLast(); }
        }
        return new(AnalysisStatus.Completed, hash, context.Revision, result, "分析完成。", response.Usage);
    }

    void AddUsage(AiUsage u) { lock (gate) SessionUsage = SessionUsage.Add(u); }

    void Touch(string hash)
    {
        order.Remove(hash);
        order.AddFirst(hash);
    }

    public const int MaxFieldLength = 160;

    public static bool TryValidate(string text, AnalysisContext context, string input, out AnalysisResult? result, out string error)
    {
        result = null;
        error = "";
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { error = "不是有效 JSON。"; return false; }
        if (node is not JsonObject root || root["options"] is not JsonArray options || root["ranking"] is not JsonArray ranking ||
            root["insufficientData"] is not JsonValue insufficientValue || !insufficientValue.TryGetValue<bool>(out var insufficient))
        { error = "缺少必需字段。"; return false; }

        var offered = context.OptionIds.ToHashSet(StringComparer.Ordinal);
        var parsed = new List<OptionAnalysis>();
        foreach (var o in options)
        {
            if (o is not JsonObject obj) { error = "选项格式错误。"; return false; }
            string? F(string k) => obj[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;
            var id = F("id");
            if (id is null || !offered.Contains(id)) { error = $"未提供的海克斯 ID：{id}"; return false; }
            if (parsed.Any(p => p.Id == id)) { error = $"重复的海克斯 ID：{id}"; return false; }
            var fields = new[] { F("strengths"), F("tradeoffs"), F("synergies"), F("uncertainty") };
            if (fields.Any(f => f is null)) { error = $"{id} 缺少字段。"; return false; }
            if (fields.Any(f => f!.Length > MaxFieldLength)) { error = $"{id} 字段过长。"; return false; }
            parsed.Add(new(id, fields[0]!, fields[1]!, fields[2]!, fields[3]!));
        }
        if (parsed.Count != offered.Count) { error = "结果未覆盖全部选项。"; return false; }
        var rank = new List<string>();
        foreach (var r in ranking)
        {
            var id = r is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (id is null || !offered.Contains(id) || rank.Contains(id)) { error = $"排序包含无效或重复 ID：{id}"; return false; }
            rank.Add(id);
        }
        if (rank.Count != 0 && rank.Count != offered.Count) { error = "排序必须为空或包含全部选项。"; return false; }
        if (insufficient && rank.Count > 0) { error = "声明证据不足却给出排序。"; return false; }
        var basis = root["rankingBasis"] is JsonValue b && b.TryGetValue<string>(out var bs) ? bs.Trim() : "";
        if (basis.Length > MaxFieldLength * 2) basis = basis[..(MaxFieldLength * 2)] + "…";
        // Optional for older providers; when present it must name an offered card.
        var reroll = root["reroll"] is JsonValue rv && rv.TryGetValue<string>(out var rs) && rs.Trim().Length > 0 ? rs.Trim() : null;
        if (reroll is not null && !offered.Contains(reroll)) { error = $"重随建议不是本轮选项：{reroll}"; return false; }

        // Numbers that never appear in the verified input are flagged as possibly fabricated.
        var known = Number().Matches(input).Select(m => m.Value).ToHashSet();
        var warnings = new List<string>();
        foreach (var p in parsed)
        {
            var unknown = Number().Matches(string.Join(" ", p.Strengths, p.Tradeoffs, p.Synergies))
                .Select(m => m.Value).Where(n => !known.Contains(n)).Distinct().ToArray();
            if (unknown.Length > 0)
                warnings.Add($"{context.Options.First(o => o.Id == p.Id).Name}：数值 {string.Join("、", unknown)} 不在已验证输入中，可能不准确。");
        }
        result = new([.. parsed.OrderBy(p => Array.IndexOf(context.OptionIds, p.Id))], [.. rank], basis, insufficient || rank.Count == 0, [.. warnings], reroll);
        return true;
    }

    [GeneratedRegex(@"\d+(\.\d+)?")] private static partial Regex Number();
}
