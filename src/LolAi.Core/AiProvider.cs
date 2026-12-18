using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LolAi.Core;

public sealed record AiRequest(string Instructions, string Input, string SchemaName, JsonObject Schema, int MaxOutputTokens);
public sealed record AiUsage(int InputTokens, int CachedInputTokens, int OutputTokens, int ReasoningTokens)
{
    public static readonly AiUsage Zero = new(0, 0, 0, 0);
    public AiUsage Add(AiUsage o) => new(InputTokens + o.InputTokens, CachedInputTokens + o.CachedInputTokens,
        OutputTokens + o.OutputTokens, ReasoningTokens + o.ReasoningTokens);
}
public sealed record AiResponse(string Text, AiUsage Usage, string? RequestId);

public enum AiErrorKind { MissingKey, Unauthorized, Forbidden, RateLimited, Timeout, Http, TokenLimit, Refusal, Malformed }

public sealed class AiProviderException(AiErrorKind kind, string message, AiUsage? usage = null) : Exception(message)
{
    public AiErrorKind Kind { get; } = kind;
    public AiUsage? Usage { get; } = usage;
}

public interface IAiProvider
{
    string Name { get; }
    string Model { get; }
    bool IsBillable { get; }
    Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken ct);
}

public sealed record OpenAiOptions(string ApiKey, string Model, string? ReasoningEffort, TimeSpan Timeout)
{
    public const string DefaultModel = "gpt-5.4-mini";

    // Key is read from OPENAI_API_KEY only; never persisted or logged.
    public static OpenAiOptions? FromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) return null;
        var model = Environment.GetEnvironmentVariable("LOLAI_OPENAI_MODEL");
        var effort = Environment.GetEnvironmentVariable("LOLAI_OPENAI_REASONING");
        return new(key.Trim(), string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim(),
            effort is null ? "none" : effort.Trim() is "" or "none-sent" ? null : effort.Trim(), TimeSpan.FromSeconds(30));
    }
}

// OpenAI Responses API with strict JSON schema output and store=false. One request per call,
// no automatic retries. Uses an injected HttpClient that must not follow redirects.
public sealed class OpenAiResponsesProvider(HttpClient http, OpenAiOptions options) : IAiProvider
{
    static readonly Uri Endpoint = new("https://api.openai.com/v1/responses");
    public string Name => "OpenAI";
    public string Model => options.Model;
    public bool IsBillable => true;

    public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey)) throw new AiProviderException(AiErrorKind.MissingKey, "未设置 OPENAI_API_KEY。");
        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["store"] = false,
            // Static instructions come first and are identical per request kind: a stable key helps the
            // automatic prompt cache route repeat requests to the same cached prefix (cheaper cached input).
            ["prompt_cache_key"] = "lolai-" + request.SchemaName,
            ["max_output_tokens"] = request.MaxOutputTokens,
            ["instructions"] = request.Instructions,
            ["input"] = request.Input,
            ["text"] = new JsonObject
            {
                ["format"] = new JsonObject
                {
                    ["type"] = "json_schema", ["name"] = request.SchemaName,
                    ["schema"] = request.Schema.DeepClone(), ["strict"] = true
                }
            }
        };
        if (options.ReasoningEffort is { Length: > 0 } effort) body["reasoning"] = new JsonObject { ["effort"] = effort };

        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Timeout);
        HttpResponseMessage response;
        try { response = await http.SendAsync(message, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new AiProviderException(AiErrorKind.Timeout, $"请求超时（{options.Timeout.TotalSeconds:0} 秒）；未自动重试。"); }
        catch (HttpRequestException e)
        { throw new AiProviderException(AiErrorKind.Http, $"网络错误（{e.HttpRequestError}）；未自动重试。"); }

        using (response)
        {
            var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null;
            if (!response.IsSuccessStatusCode)
            {
                var suffix = requestId is null ? "" : $" (request {requestId})";
                throw response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new AiProviderException(AiErrorKind.Unauthorized, "HTTP 401：API key 无效。" + suffix),
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound => new AiProviderException(AiErrorKind.Forbidden, $"HTTP {(int)response.StatusCode}：项目权限或模型 {options.Model} 不可用。" + suffix),
                    HttpStatusCode.TooManyRequests => new AiProviderException(AiErrorKind.RateLimited, "HTTP 429：额度、速率或账单限制；未自动重试。" + suffix),
                    _ => new AiProviderException(AiErrorKind.Http, $"HTTP {(int)response.StatusCode}。" + suffix)
                };
            }
            string json;
            try { json = await response.Content.ReadAsStringAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new AiProviderException(AiErrorKind.Timeout, "读取响应超时。"); }
            return Parse(json, requestId);
        }
    }

    public static AiResponse Parse(string json, string? requestId)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { throw new AiProviderException(AiErrorKind.Malformed, "响应不是有效 JSON。"); }
        using (doc)
        {
            var root = doc.RootElement;
            var usage = ParseUsage(root);
            var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (status == "incomplete")
            {
                var reason = root.TryGetProperty("incomplete_details", out var d) && d.ValueKind == JsonValueKind.Object &&
                    d.TryGetProperty("reason", out var r) ? r.GetString() : null;
                throw new AiProviderException(reason == "max_output_tokens" ? AiErrorKind.TokenLimit : AiErrorKind.Malformed,
                    reason == "max_output_tokens" ? "输出 token 上限已用尽，结果不完整；可调高上限或降低推理强度。" : $"响应未完成（{reason}）。", usage);
            }
            if (status != "completed") throw new AiProviderException(AiErrorKind.Malformed, $"响应状态：{status ?? "未知"}。", usage);
            var text = new StringBuilder();
            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                foreach (var item in output.EnumerateArray())
                    if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                        foreach (var part in content.EnumerateArray())
                        {
                            var type = part.TryGetProperty("type", out var t) ? t.GetString() : null;
                            if (type == "refusal") throw new AiProviderException(AiErrorKind.Refusal, "模型拒绝回答。", usage);
                            if (type == "output_text" && part.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                                text.Append(tx.GetString());
                        }
            if (text.Length == 0) throw new AiProviderException(AiErrorKind.Malformed, "响应没有文本输出。", usage);
            return new(text.ToString(), usage, requestId);
        }
    }

    static AiUsage ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return AiUsage.Zero;
        static int Int(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.TryGetInt32(out var n) ? n : 0;
        static int Nested(JsonElement e, string o, string k) =>
            e.TryGetProperty(o, out var d) && d.ValueKind == JsonValueKind.Object ? Int(d, k) : 0;
        return new(Int(u, "input_tokens"), Nested(u, "input_tokens_details", "cached_tokens"),
            Int(u, "output_tokens"), Nested(u, "output_tokens_details", "reasoning_tokens"));
    }

    public static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan   // per-request timeout is enforced via OpenAiOptions.Timeout
    };
}

// Deterministic, offline, rule-based stand-in used for CI and demos without a key. It reads the
// same compact JSON input and quotes catalog effects; it does not rank options.
public sealed class FakeAiProvider : IAiProvider
{
    public string Name => "演示（规则，非 AI）";
    public string Model => "fake-deterministic-v1";
    public bool IsBillable => false;
    public int Calls { get; private set; }
    public Func<AiRequest, string>? Override { get; set; }

    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls++;
        if (Override is not null) return Task.FromResult(new AiResponse(Override(request), new(request.Input.Length / 2, 0, 50, 0), null));
        using var doc = JsonDocument.Parse(request.Input);
        var root = doc.RootElement;
        if (request.SchemaName == "item_recommendation") return Task.FromResult(Items(root, request));
        var prefersUlt = root.TryGetProperty("preference", out var p) && p.ValueKind == JsonValueKind.String && p.GetString()!.Contains("大招");
        var historyComplete = root.GetProperty("history").GetProperty("complete").GetBoolean();
        var confirmed = root.GetProperty("history").GetProperty("confirmed").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString() ?? "").ToArray();
        var options = new JsonArray();
        var relations = new List<(string Id, UltimateRelation Relation)>();
        var tagged = new List<(string Id, int Rank)>();
        var fits = new List<(string Id, int Rank)>();
        foreach (var o in root.GetProperty("options").EnumerateArray())
        {
            var effect = o.GetProperty("effect").GetString() ?? "";
            var complete = o.GetProperty("effectComplete").GetBoolean();
            var first = effect.Split('\n', '。')[0].Trim();
            var ult = EffectText.Ultimate(effect);
            relations.Add((o.GetProperty("id").GetString()!, ult));
            var label = o.TryGetProperty("ultimate", out var tagNode) && tagNode.ValueKind == JsonValueKind.String ? tagNode.GetString() : null;
            tagged.Add((o.GetProperty("id").GetString()!, UltimateTags.RankOf(label)));
            var fit = o.TryGetProperty("fit", out var fitNode) && fitNode.ValueKind == JsonValueKind.String ? fitNode.GetString() : null;
            if (fit is not null) fits.Add((o.GetProperty("id").GetString()!, AugmentAxes.RankOf(fit)));
            options.Add(new JsonObject
            {
                ["id"] = o.GetProperty("id").GetString(),
                ["strengths"] = first.Length == 0 ? "效果文本缺失" : Clip("效果要点：" + first, 80),
                ["tradeoffs"] = "演示模式不评估取舍。",
                ["synergies"] = prefersUlt && label is not null ? Clip(label, 60)
                    : prefersUlt && ult == UltimateRelation.Blocks ? "效果会阻止使用终极技能，与大招频率偏好冲突。"
                    : prefersUlt && ult == UltimateRelation.Affects ? "效果涉及终极技能，与大招频率偏好相关（需核实具体数值）。"
                    : prefersUlt && ult == UltimateRelation.ExcludesUltimate ? "效果只作用于非终极技能，不直接提升大招频率。"
                    : !prefersUlt && fit is not null ? Clip(fit, 60)
                    : confirmed.Length > 0 ? $"需人工比较与已选「{string.Join("、", confirmed)}」的关系。" : "无已确认的前序海克斯。",
                ["uncertainty"] = (complete ? "" : "部分数值未知。") + (historyComplete ? "" : "前序选择不完整。") is { Length: > 0 } u ? u : "仅依据目录文本。"
            });
        }
        // Rule-based order only for an ultimate-frequency preference with a clear text difference.
        // With the ultimate classification (config) use its rank; otherwise fall back to the effect text.
        static int Score(UltimateRelation r) => r switch { UltimateRelation.Affects => 0, UltimateRelation.None => 1, UltimateRelation.ExcludesUltimate => 2, _ => 3 };
        var byTag = tagged.Any(t => t.Rank != UltimateTags.Unrelated);
        var byFit = !prefersUlt && fits.Count == relations.Count && fits.Select(f => f.Rank).Distinct().Count() > 1;
        var order = prefersUlt ? (byTag ? tagged : relations.Select(r => (r.Id, Rank: Score(r.Relation))).ToList()) : fits;
        var ranked = (prefersUlt && order.Select(r => r.Rank).Distinct().Count() > 1) || byFit;
        // Reroll the worst card when nothing suits: no ultimate-related card once the ultimate direction is set,
        // or (without that preference) no card that fits or is at least neutral for the champion.
        var locked = root.TryGetProperty("strategy", out var st) && st.ValueKind == JsonValueKind.String && st.GetString()!.StartsWith("主线：无限大招");
        string? reroll = null;
        if (prefersUlt && locked && tagged.Count > 0 && tagged.All(t => t.Rank >= UltimateTags.Unrelated))
            reroll = tagged.OrderByDescending(t => t.Rank).First().Id;
        else if (!prefersUlt && fits.Count == relations.Count && fits.Count > 0 && fits.All(f => f.Rank >= AugmentAxes.Unrelated))
            reroll = fits.OrderByDescending(f => f.Rank).First().Id;
        var result = new JsonObject
        {
            ["options"] = options,
            ["ranking"] = ranked ? new JsonArray([.. order.OrderBy(r => r.Rank).Select(r => (JsonNode)JsonValue.Create(r.Id)!)]) : new JsonArray(),
            ["rankingBasis"] = !ranked ? "演示模式：无明确规则差异，不排序。"
                : byFit ? "规则：按构筑契合度排序（契合 > 通用 > 无关 > 不契合）（非 AI）。"
                : byTag ? "规则：按与大招的关系排序（大招频率 > 大招效果 > 无关 > 阻碍）（演示，非 AI）。" : "规则：按效果是否涉及终极技能排序（演示，非 AI）。",
            ["reroll"] = reroll ?? "",
            ["insufficientData"] = !ranked
        };
        return Task.FromResult(new AiResponse(result.ToJsonString(), new(request.Input.Length / 2, 0, 120, 0), null));
    }

    // Candidates arrive ordered by the deterministic rule score; take the first three.
    static AiResponse Items(JsonElement root, AiRequest request)
    {
        var picks = new JsonArray();
        foreach (var c in root.GetProperty("candidates").EnumerateArray().Take(ItemAdvisor.Picks))
        {
            var stats = c.TryGetProperty("stats", out var st) ? st.GetString() ?? "" : "";
            picks.Add(new JsonObject
            {
                ["id"] = c.GetProperty("id").GetString(),
                ["reason"] = stats.Length > 0 ? Clip("规则匹配定位/阵容/海克斯：" + stats, 60) : "规则匹配（演示，非 AI）"
            });
        }
        // Boots: the best-scored option (bootOptions are in rule order), with the reason from its stats.
        var boots = new JsonObject { ["id"] = "", ["reason"] = "" };
        if (root.TryGetProperty("bootOptions", out var bo) && bo.ValueKind == JsonValueKind.Array && bo.GetArrayLength() > 0)
        {
            var b = bo[0];
            var bs = b.TryGetProperty("stats", out var bst) ? bst.GetString() ?? "" : "";
            boots["id"] = b.GetProperty("id").GetString();
            boots["reason"] = ItemAdvisor.BootsReason(bs);
        }
        var result = new JsonObject
        {
            ["items"] = picks, ["boots"] = boots, ["tactics"] = Tactics(root),
            ["basis"] = "规则：按英雄定位、敌方伤害类型、已选海克斯和偏好打分（演示，非 AI）。",
            ["insufficientData"] = picks.Count < ItemAdvisor.Picks
        };
        return new AiResponse(result.ToJsonString(), new(request.Input.Length / 2, 0, 90, 0), null);
    }

    // Attack priority: squishy carries first (marksman, mage, assassin), tanks last; more items first within a role.
    // Enemies arrive as "名字(Tag/Tag)[装备,装备]".
    static string Tactics(JsonElement root)
    {
        var list = root.TryGetProperty("enemies", out var e) && e.GetArrayLength() > 0 ? e
            : root.TryGetProperty("opponents", out var o) ? o : default;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) return "";
        var enemies = list.EnumerateArray().Select(x => x.GetString() ?? "").Select(text =>
        {
            var open = text.IndexOf('(');
            var close = text.IndexOf(')');
            var name = open > 0 ? text[..open] : text;
            var tags = open > 0 && close > open ? text[(open + 1)..close].Split('/') : [];
            var items = text.IndexOf('[') is var at and >= 0 ? text[at..].Count(c => c == ',') + 1 : 0;
            return (name, tags, items);
        }).ToArray();
        static int Squishy(string[] t) => t.FirstOrDefault() switch
            { "Marksman" => 4, "Mage" => 3, "Assassin" => 3, "Support" => 2, "Fighter" => 1, _ => 0 };
        return "集火 " + string.Join(" > ", enemies.OrderByDescending(x => Squishy(x.tags)).ThenByDescending(x => x.items).Select(x => x.name));
    }

    static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

public enum UltimateRelation { None, Affects, ExcludesUltimate, Blocks }

public static class EffectText
{
    static readonly string[] Blockers = ["无法使用", "不能使用", "无法施放", "不能施放"];

    // Classifies how a catalog effect text relates to the ultimate. "非终极技能" (non-ultimate)
    // and "无法使用终极技能" (cannot use) must not be read as ultimate synergy.
    public static UltimateRelation Ultimate(string effect)
    {
        bool affects = false, excludes = false;
        foreach (var term in new[] { "终极技能", "大招" })
            for (var i = effect.IndexOf(term, StringComparison.Ordinal); i >= 0; i = effect.IndexOf(term, i + term.Length, StringComparison.Ordinal))
            {
                var before = effect[Math.Max(0, i - 4)..i];
                if (Blockers.Any(before.EndsWith)) return UltimateRelation.Blocks;
                if (before.EndsWith('非')) excludes = true;
                else affects = true;
            }
        return affects ? UltimateRelation.Affects : excludes ? UltimateRelation.ExcludesUltimate : UltimateRelation.None;
    }
}
