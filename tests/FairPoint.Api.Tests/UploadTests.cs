using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using FairPoint.Api.Features.Processing;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

public class SpeakerMergeTests
{
    [Fact]
    public void WordsGoToTheOverlappingOrNearestTurnAndTheFirstVoiceIsA()
    {
        // Speaker 1 talks first, so speaker 1 is A even though diarization numbered it 1.
        List<SttTurn> turns = [new(0.0, 1.0, 1), new(1.5, 3.0, 0), new(3.2, 4.0, 1)];
        List<SttWord> words =
        [
            new(0.1, 0.4, " Who"), new(0.5, 0.9, " cooked?"),
            new(1.3, 1.45, " Me."), // in the gap, nearer the second turn
            new(1.6, 2.0, " Every"), new(2.1, 2.9, " night."),
            new(3.3, 3.8, " Thanks."),
        ];
        var segments = SpeakerMerge.Merge(words, turns);
        Assert.Equal(
            [new("A", 0.1, 0.9, "Who cooked?"), new("B", 1.3, 2.9, "Me. Every night."), new("A", 3.3, 3.8, "Thanks.")],
            segments);
    }

    [Fact]
    public void MediaIsRecognisedByItsBytesNotItsName()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [.. "RIFF\0\0\0\0WAVEfmt "u8]);
            Assert.True(UploadEndpoints.LooksLikeMedia(path));
            File.WriteAllBytes(path, [0, 0, 0, 0x20, .. "ftypM4A "u8]);
            Assert.True(UploadEndpoints.LooksLikeMedia(path));
            File.WriteAllText(path, "Ana: this is a chat, not audio");
            Assert.False(UploadEndpoints.LooksLikeMedia(path));
        }
        finally { File.Delete(path); }
    }
}

[Collection("api")]
public class UploadTests(ApiFactory api)
{
    // Two seconds of silence as 16 kHz mono WAV: ffmpeg accepts it, and the fake STT decides what was said.
    internal static byte[] Wav()
    {
        var data = new byte[2 * 16000 * 2];
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(data.Length); w.Write(data);
        return ms.ToArray();
    }

    static Task<HttpResponseMessage> PutPart(HttpClient c, Guid id, byte[] file, int from, int to)
    {
        var part = new ByteArrayContent(file[from..(to + 1)]);
        part.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
        return c.PutAsync($"/api/arguments/{id}/upload", part);
    }

    async Task<(HttpClient Owner, Guid Id)> NewUploadAsync()
    {
        var (owner, _) = await api.SignUpAsync();
        var created = await (await owner.PostAsJsonAsync("/api/arguments", new { source = "Upload", consent = true })).Content.ReadFromJsonAsync<ArgumentCreated>();
        Assert.Equal("Uploading", created!.Status);
        return (owner, created.Id);
    }

    async Task<Argument> WaitForAsync(Guid id, params ArgumentStatus[] statuses)
    {
        // Hangfire checks its queue every 15 seconds.
        for (var i = 0; i < 80; i++, await Task.Delay(500))
            if (await api.WithDbAsync(db => db.Arguments.Include(a => a.Transcript).SingleAsync(a => a.Id == id)) is var a && statuses.Contains(a.Status))
                return a;
        throw new TimeoutException($"argument never reached {string.Join(" or ", statuses)}");
    }

    [Fact]
    public async Task AnUploadResumesWhereItStoppedAndEndsInAVerdict()
    {
        var (owner, id) = await NewUploadAsync();
        var (stranger, _) = await api.SignUpAsync();
        var wav = Wav();
        var half = wav.Length / 2;

        Assert.Equal(0, (await owner.GetFromJsonAsync<UploadProgress>($"/api/arguments/{id}/upload"))!.Received);
        Assert.Equal(HttpStatusCode.NotFound, (await PutPart(stranger, id, wav, 0, half - 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutPart(owner, id, wav, 0, half - 1)).StatusCode);

        // The connection dropped and the client lost count: it sends from 0 again and is told where to carry on.
        var resend = await PutPart(owner, id, wav, 0, half - 1);
        Assert.Equal(HttpStatusCode.Conflict, resend.StatusCode);
        Assert.Equal(half, (await resend.Content.ReadFromJsonAsync<UploadProgress>())!.Received);

        Assert.Equal(HttpStatusCode.Accepted, (await PutPart(owner, id, wav, half, wav.Length - 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PutPart(owner, id, wav, half, wav.Length - 1)).StatusCode); // no longer uploading

        var done = await WaitForAsync(id, ArgumentStatus.Done, ArgumentStatus.Failed);
        Assert.Equal((ArgumentStatus.Done, 2, "pl"), (done.Status, done.DurationSec, done.Language)); // measured from the 2-second WAV
        Assert.NotNull(done.MediaDeletedAt);
        Assert.False(Directory.Exists(Path.Combine(api.MediaPath, id.ToString("N"))));
        var segments = done.Transcript!.Segments.RootElement.EnumerateArray().Select(s => (s.GetProperty("speaker").GetString(), s.GetProperty("text").GetString())).ToList();
        Assert.Equal([("A", "You never"), ("B", "Again?")], segments);
    }

    [Fact]
    public async Task AFileThatIsNotAudioIsRefused()
    {
        var (owner, id) = await NewUploadAsync();
        var text = "Ana: this is a chat export renamed to .mp3"u8.ToArray();
        var res = await PutPart(owner, id, text, 0, text.Length - 1);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, res.StatusCode);
        Assert.Equal(0, (await owner.GetFromJsonAsync<UploadProgress>($"/api/arguments/{id}/upload"))!.Received);
    }

    [Fact]
    public async Task ARecordingWithOneVoiceFailsWithAReason()
    {
        api.Stt.Turns = [new(0.0, 3.0, 0)];
        try
        {
            var (owner, id) = await NewUploadAsync();
            var wav = Wav();
            Assert.Equal(HttpStatusCode.Accepted, (await PutPart(owner, id, wav, 0, wav.Length - 1)).StatusCode);
            var failed = await WaitForAsync(id, ArgumentStatus.Failed, ArgumentStatus.Done);
            Assert.Equal(ArgumentStatus.Failed, failed.Status);
            Assert.StartsWith("We could only make out one voice", failed.Error);
            Assert.False((await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!.CanRetry); // the audio is gone
        }
        finally { api.Stt.Turns = FakeStt.TwoVoices; }
    }
}
