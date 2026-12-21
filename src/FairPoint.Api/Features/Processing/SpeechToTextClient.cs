using System.Net.Http.Json;

namespace FairPoint.Api.Features.Processing;

public record SttWord(double Start, double End, string Word);
public record SttTranscript(string Language, double Duration, List<SttWord> Words);
public record SttTurn(double Start, double End, int Speaker);

// Talks to the self-hosted faster-whisper container (Stt:BaseUrl). The paid API is the fallback
// when a job waits too long or STT fails twice.
public class SpeechToTextClient(HttpClient http)
{
    public async Task<SttTranscript> TranscribeAsync(string wavPath, string language, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent
        {
            { new StreamContent(File.OpenRead(wavPath)), "file", Path.GetFileName(wavPath) },
            { new StringContent(language), "language" },
        };
        using var res = await http.PostAsync("/transcribe", form, ct);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<SttTranscript>(ct))!;
    }

    // Diarization fixed to exactly 2 speakers, run once over the whole (joined) audio.
    public async Task<List<SttTurn>> DiarizeAsync(string wavPath, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent { { new StreamContent(File.OpenRead(wavPath)), "file", Path.GetFileName(wavPath) } };
        using var res = await http.PostAsync("/diarize?speakers=2", form, ct);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<List<SttTurn>>(ct))!;
    }
}

public record AudioSegment(string Speaker, double Start, double End, string Text);

public static class SpeakerMerge
{
    // Each word goes to the speaker whose turn overlaps it most, or the nearest turn when none does
    // (diarization drops short pauses that Whisper still puts words in). Runs of one speaker become one segment.
    // The first voice heard is A.
    // ponytail: words x turns scan, about 10^7 steps for an hour; walk both lists together if it ever shows up in a profile.
    public static List<AudioSegment> Merge(IReadOnlyList<SttWord> words, IReadOnlyList<SttTurn> turns)
    {
        var segments = new List<AudioSegment>();
        int? first = null;
        foreach (var w in words)
        {
            var who = SpeakerOf(w, turns);
            first ??= who;
            var speaker = who == first ? "A" : "B";
            if (segments.Count > 0 && segments[^1].Speaker == speaker)
                segments[^1] = segments[^1] with { End = w.End, Text = segments[^1].Text + w.Word };
            else
                segments.Add(new AudioSegment(speaker, w.Start, w.End, w.Word));
        }
        return [.. segments.Select(s => s with { Text = s.Text.Trim() })];
    }

    // Overlap is negative when they don't touch, and then it is minus the gap, so the largest value is also the nearest turn.
    static int SpeakerOf(SttWord w, IReadOnlyList<SttTurn> turns) =>
        turns.Count == 0 ? 0 : turns.MaxBy(t => Math.Min(w.End, t.End) - Math.Max(w.Start, t.Start))!.Speaker;
}
