using System.Net;
using System.Text;
using System.Text.Json;
using FairPoint.Api.Features.Processing;

namespace FairPoint.Api.Tests;

// Stands in for the faster-whisper container. Two people by default: A says words 1-2, B says word 3.
public class FakeStt : HttpMessageHandler
{
    public SttTranscript Transcript { get; set; } = Default;
    public List<SttTurn> Turns { get; set; } = TwoVoices;

    public static readonly SttTranscript Default = new("pl", 4.2, [new(0.1, 0.5, " You"), new(0.6, 1.0, " never"), new(2.0, 2.5, " Again?")]);
    public static readonly List<SttTurn> TwoVoices = [new(0.0, 1.2, 0), new(1.8, 3.0, 1)];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        object body = request.RequestUri!.AbsolutePath == "/transcribe" ? Transcript : Turns;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        });
    }
}
