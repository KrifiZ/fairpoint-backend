using System.Text.Json;

namespace FairPoint.Api.Features.Processing;

// Talks to the self-hosted faster-whisper container (Stt:BaseUrl). The paid API is the fallback
// when a job waits too long or STT fails twice.
public class SpeechToTextClient(HttpClient http)
{
    public async Task<JsonDocument> TranscribeAsync(string wavPath, string language, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent
        {
            { new StreamContent(File.OpenRead(wavPath)), "file", Path.GetFileName(wavPath) },
            { new StringContent(language), "language" },
        };
        using var res = await http.PostAsync("/transcribe", form, ct);
        res.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    // Diarization fixed to exactly 2 speakers, run once over the whole (joined) audio.
    public async Task<JsonDocument> DiarizeAsync(string wavPath, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent { { new StreamContent(File.OpenRead(wavPath)), "file", Path.GetFileName(wavPath) } };
        using var res = await http.PostAsync("/diarize?speakers=2", form, ct);
        res.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}
