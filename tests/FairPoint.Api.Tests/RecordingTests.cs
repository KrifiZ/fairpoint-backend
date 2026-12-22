using System.Net;
using System.Net.Http.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using FairPoint.Api.Features.Processing;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class RecordingTests(ApiFactory api)
{
    static Task<HttpResponseMessage> Send(HttpClient c, Guid id, int seq, byte[] audio) =>
        c.PostAsync($"/api/arguments/{id}/chunks/{seq}", new ByteArrayContent(audio));

    [Fact]
    public async Task PiecesAreJoinedInOrderAndSpeakersFoundOnceOverTheWhole()
    {
        // Every piece is 2 s and the fake hears the same three words in each; speakers change every 2 s of the joined audio.
        api.Stt.Turns = [new(0, 2, 0), new(2, 4, 1), new(4, 6, 0)];
        try
        {
            var (owner, _) = await api.SignUpAsync();
            var (stranger, _) = await api.SignUpAsync();
            var id = (await (await owner.PostAsJsonAsync("/api/arguments", new { source = "Record", consent = true })).Content.ReadFromJsonAsync<ArgumentCreated>())!.Id;
            var wav = UploadTests.Wav();

            Assert.Equal(HttpStatusCode.NotFound, (await Send(stranger, id, 0, wav)).StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, (await Send(owner, id, 0, wav)).StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, (await Send(owner, id, 1, wav)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(owner, id, 1, wav)).StatusCode); // sent twice: kept once
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Send(owner, id, 2, "not audio at all"u8.ToArray())).StatusCode);

            var early = await owner.PostAsJsonAsync($"/api/arguments/{id}/stop", new { chunks = 3 });
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
            var missing = (await early.Content.ReadFromJsonAsync<MissingChunks>())!.Missing;
            Assert.Equal(new[] { 2 }, missing);

            Assert.Equal(HttpStatusCode.Accepted, (await Send(owner, id, 2, wav)).StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync($"/api/arguments/{id}/stop", new { chunks = 3 })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(owner, id, 3, wav)).StatusCode); // stopped: no more pieces

            Argument? done = null;
            for (var i = 0; i < 80 && done?.Status is not (ArgumentStatus.Done or ArgumentStatus.Failed); i++, await Task.Delay(500))
                done = await api.WithDbAsync(db => db.Arguments.Include(a => a.Transcript).SingleAsync(a => a.Id == id));
            Assert.Equal((ArgumentStatus.Done, 6), (done!.Status, done.DurationSec));
            // Without moving each piece by the length of those before it, every word would sit in the first 2.5 s.
            var segments = done.Transcript!.Segments.RootElement.EnumerateArray().Select(s => (s.GetProperty("speaker").GetString(), s.GetProperty("text").GetString())).ToList();
            Assert.Equal([("A", "You never"), ("B", "Again? You never"), ("A", "Again? You never Again?")], segments);
            Assert.False(Directory.Exists(Path.Combine(api.MediaPath, id.ToString("N")))); // the audio is gone
            var details = (await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!;
            Assert.Equal((3, 3), (details.ChunksReceived, details.ChunksDone));
        }
        finally { api.Stt.Turns = FakeStt.TwoVoices; }
    }
}
