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

    // Scores 9,8,8,9 against 2,2,2,2: 81% to 19%.
    public const string Verdict = """
        {"safety":{"flagged":false,"concerns":[]},
         "scores":{"A":{"onTopic":{"score":9,"reason":"r"},"listening":{"score":8,"reason":"r"},"consistency":{"score":8,"reason":"r"},"respect":{"score":9,"reason":"r"}},
                   "B":{"onTopic":{"score":2,"reason":"r"},"listening":{"score":2,"reason":"r"},"consistency":{"score":2,"reason":"r"},"respect":{"score":2,"reason":"r"}}},
         "moments":[{"speaker":"B","quote":"who took out the trash?","at":"21:05","tag":"changing_subject","reason":"r"}]}
        """;

    // The court copy of Script and Verdict above, with nothing left to anonymise.
    public const string Anonymised = """
        {"nameDetails":[],
         "script":[{"speaker":"A","text":"Says the dishes are never done"},{"speaker":"B","text":"Says \"I did them yesterday\""}],
         "summary":{"topic":"Dishes","positionA":"Wants help.","positionB":"Thinks he helps.","outcome":"unresolved"},
         "moments":[{"speaker":"B","quote":"who took out the trash?","at":"21:05","tag":"changing_subject","reason":"r"}]}
        """;

    public List<(HttpRequestMessage Request, JsonDocument Body)> Requests { get; } = [];
    // The verdict request is the one whose schema asks for "safety".
    public Func<JsonDocument, string> Reply { get; set; } = body => Message(IsVerdict(body) ? Verdict : IsAnonymise(body) ? Anonymised : Script);

    // The court's anonymising request is the one whose schema asks for "nameDetails".
    public static bool IsAnonymise(JsonDocument body) =>
        body.RootElement.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetProperty("properties").TryGetProperty("nameDetails", out _);

    public static bool IsVerdict(JsonDocument body) =>
        body.RootElement.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetProperty("properties").TryGetProperty("safety", out _);

    public AnthropicClient Client() => new() { ApiKey = "test", HttpClient = new HttpClient(this) };

    public static string Message(string text, string stop = "end_turn", string details = "null", object? usage = null) => JsonSerializer.Serialize(new
    {
        id = "msg_1", type = "message", role = "assistant", model = "claude-sonnet-5-5",
        content = text.Length == 0 ? [] : new object[] { new { type = "text", text } },
        stop_reason = stop, stop_sequence = (string?)null, stop_details = JsonDocument.Parse(details).RootElement,
        usage = usage ?? new { input_tokens = 1000, output_tokens = 500 },
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        lock (Requests) Requests.Add((request, body));
        return new(HttpStatusCode.OK) { Content = new StringContent(Reply(body), Encoding.UTF8, "application/json") };
    }
}
