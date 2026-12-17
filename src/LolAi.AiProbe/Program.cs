using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;
var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.Error.WriteLine("Missing OPENAI_API_KEY. Set it locally in PowerShell.");
    return 1;
}

var model = Environment.GetEnvironmentVariable("LOLAI_OPENAI_MODEL");
if (string.IsNullOrWhiteSpace(model)) model = "gpt-5.4-mini";
using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(45)
};
using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
request.Content = JsonContent.Create(new
{
    model,
    store = false,
    max_output_tokens = 300,
    instructions = "You are testing a local League companion using synthetic data only. Answer in Simplified Chinese. Use only the provided mechanics; do not invent current patch facts.",
    input = "模拟场景，非真实对局：艾希偏好频繁释放大招。选项 A 增加大招急速，选项 B 增加移动速度，选项 C 增加生命值。请用三句短中文说明三个选项的取舍，并声明实际效果必须核实版本。"
});
try
{
    using var response = await client.SendAsync(request);
    if (!response.IsSuccessStatusCode)
    {
        Console.Error.WriteLine($"OpenAI HTTP {(int)response.StatusCode}. Check API key, billing, model access or rate limits.");
        if (response.Headers.TryGetValues("x-request-id", out var ids))
            Console.Error.WriteLine($"Request ID: {string.Join(", ", ids)}");
        return 1;
    }
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var root = json.RootElement;
    if (root.TryGetProperty("status", out var status) && status.GetString() != "completed")
    {
        Console.Error.WriteLine($"Response not completed: {status.GetString()}");
        return 1;
    }
    var lines = new List<string>();
    if (root.TryGetProperty("output", out var output))
        foreach (var item in output.EnumerateArray())
            if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                foreach (var part in content.EnumerateArray())
                    if (part.TryGetProperty("type", out var type) && type.GetString() == "output_text"
                        && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        lines.Add(text.GetString()!);
    if (lines.Count == 0)
    {
        Console.Error.WriteLine("API returned no displayable text.");
        return 1;
    }
    Console.WriteLine($"API OK | {model} | synthetic offline test");
    Console.WriteLine(string.Join(Environment.NewLine, lines));
    return 0;
}
catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
{
    Console.Error.WriteLine($"API test failed ({e.GetType().Name}). Check connectivity and retry manually.");
    return 1;
}
