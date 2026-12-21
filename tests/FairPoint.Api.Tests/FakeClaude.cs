using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;

namespace FairPoint.Api.Tests;

// Stands in for the Claude API, so tests never spend money. Records what was sent.
public class FakeClaude : HttpMessageHandler
{
    public const string Script = """
        {"script":[{"speaker":"A","text":"Says the dishes are never done"},{"speaker":"B","text":"Says \"I did them yesterday\""}],
         "summary":{"topic":"Dishes","positionA":"Wants help.","positionB":"Thinks he helps.","outcome":"unresolved"}}
        """;

    public List<(HttpRequestMessage Request, JsonDocument Body)> Requests { get; } = [];
    public Func<string> Reply { get; set; } = () => Message(Script);

    public AnthropicClient Client() => new() { ApiKey = "test", HttpClient = new HttpClient(this) };

    public static string Message(string text, string stop = "end_turn", string details = "null") => JsonSerializer.Serialize(new
    {
        id = "msg_1", type = "message", role = "assistant", model = "claude-sonnet-5-5",
        content = text.Length == 0 ? [] : new object[] { new { type = "text", text } },
        stop_reason = stop, stop_sequence = (string?)null, stop_details = JsonDocument.Parse(details).RootElement,
        usage = new { input_tokens = 1000, output_tokens = 500 },
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        lock (Requests) Requests.Add((request, body));
        return new(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
    }
}
