using System.IO;
using System.Net.Http;
using System.Net;
using System.Text;

namespace LolAi.Tests;

// Minimal dependency-free test harness, matching the existing self-test style.
internal static class T
{
    public static int Passed, Failed, Skipped;
    static string current = "";

    public static async Task Case(string name, Func<Task> body)
    {
        current = name;
        try
        {
            await body();
            Passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (SkipException s)
        {
            Skipped++;
            Console.WriteLine($"SKIP  {name}: {s.Message}");
        }
        catch (Exception e)
        {
            Failed++;
            Console.WriteLine($"FAIL  {name}: {e.GetType().Name}: {e.Message}");
        }
    }

    public static Task Case(string name, Action body) => Case(name, () => { body(); return Task.CompletedTask; });

    public static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception($"check failed: {label}");
    }

    public static void Equal<TV>(TV expected, TV actual, string label)
    {
        if (!EqualityComparer<TV>.Default.Equals(expected, actual))
            throw new Exception($"{label}: expected <{expected}> actual <{actual}>");
    }

    public static async Task Throws<TE>(Func<Task> body, string label) where TE : Exception
    {
        try { await body(); }
        catch (TE) { return; }
        catch (Exception e) { throw new Exception($"{label}: expected {typeof(TE).Name}, got {e.GetType().Name}: {e.Message}"); }
        throw new Exception($"{label}: expected {typeof(TE).Name}, nothing thrown");
    }

    public static void Throws<TE>(Action body, string label) where TE : Exception =>
        Throws<TE>(() => { body(); return Task.CompletedTask; }, label).GetAwaiter().GetResult();
}

internal sealed class SkipException(string message) : Exception(message);

// Scripted HTTP handler: no network access in tests.
internal sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        return await respond(request, ct);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
