using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FairPoint.Api.Features.Arguments;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class ParseChatEndpointTests(ApiFactory api)
{
    const string Export = "[31.12.2023, 21:41:05] Żaneta: Hej\n[31.12.2023, 21:42:10] Leo: No hej";

    static Task<HttpResponseMessage> Upload(HttpClient client, string name, byte[] content) =>
        client.PostAsync("/api/arguments/parse-chat", new MultipartFormDataContent { { new ByteArrayContent(content), "file", name } });

    static byte[] Zip(params (string Name, string Text)[] files)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create))
            foreach (var (name, text) in files)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(text);
        return bytes.ToArray();
    }

    [Fact]
    public async Task AChatGoesFromFileToSavedTranscript()
    {
        var (client, _) = await api.SignUpAsync();
        var transcripts = await api.WithDbAsync(db => db.Transcripts.CountAsync());
        var chat = (await (await Upload(client, "chat.zip", Zip(("_chat.txt", Export), ("00001-PHOTO.jpg", "not read"), ("notes.txt", "sent as a file"))))
            .Content.ReadFromJsonAsync<ParsedChat>())!;
        Assert.Equal(["Żaneta", "Leo"], chat.Senders);
        Assert.Equal(transcripts, await api.WithDbAsync(db => db.Transcripts.CountAsync())); // reading saves nothing

        var created = (await (await client.PostAsJsonAsync("/api/arguments", new { source = "Text", consent = true, messages = chat.Messages }))
            .Content.ReadFromJsonAsync<ArgumentCreated>())!;
        var saved = await api.WithDbAsync(db => db.Arguments.Include(a => a.Transcript).SingleAsync(a => a.Id == created.Id));
        Assert.Equal("Queued", created.Status);
        Assert.Equal(("Żaneta", "Leo", (int?)2), (saved.SpeakerAName, saved.SpeakerBName, saved.MessageCount));
        var second = saved.Transcript!.Segments.RootElement[1];
        Assert.Equal(("B", "No hej", "2023-12-31T21:42:10"),
            (second.GetProperty("speaker").GetString(), second.GetProperty("text").GetString(), second.GetProperty("at").GetString()));
    }

    [Fact]
    public async Task ATextArgumentGetsItsScriptAndVerdictInTheBackground()
    {
        var (client, _) = await api.SignUpAsync();
        var created = (await (await client.PostAsJsonAsync("/api/arguments", new
        {
            source = "Text", consent = true,
            messages = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } },
        })).Content.ReadFromJsonAsync<ArgumentCreated>())!;

        // Hangfire checks its queue every 15 seconds.
        Domain.Argument? done = null;
        for (var i = 0; i < 80 && done?.Status != Domain.ArgumentStatus.Done; i++, await Task.Delay(500))
            done = await api.WithDbAsync(db => db.Arguments.Include(a => a.Result).SingleAsync(a => a.Id == created.Id));
        Assert.Equal(Domain.ArgumentStatus.Done, done!.Status);
        Assert.Equal(("claude-sonnet-5-5", 0.014m, 2000, "Dishes"), (done.Result!.Model, done.Result.CostUsd, done.Result.TokensIn, done.Result.Summary.RootElement.GetProperty("topic").GetString()));
        Assert.Equal(81, done.Result.Verdict!.RootElement.GetProperty("winRate").GetProperty("a").GetInt32());
        Assert.Contains(api.Claude.Requests, r => r.Body.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString()!.Contains("B (Leo): I did yesterday"));
    }

    [Fact]
    public async Task ReadsPlainFilesAndPastedText()
    {
        var (client, _) = await api.SignUpAsync();
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, "chat.txt", Encoding.UTF8.GetBytes(Export))).StatusCode);
        var pasted = await client.PostAsync("/api/arguments/parse-chat", new MultipartFormDataContent { { new StringContent(Export), "text" } });
        Assert.Equal("whatsapp", (await pasted.Content.ReadFromJsonAsync<ParsedChat>())!.Format);
        Assert.Contains("fairpoint_chats_parsed_total{", await client.GetStringAsync("/metrics"));
    }

    [Fact]
    public async Task RejectsBadFiles()
    {
        var (client, _) = await api.SignUpAsync();
        (byte[] File, string Expected)[] bad =
        [
            ("not a zip"u8.ToArray(), "couldn't open this zip"),
            (Zip(("photo.jpg", "x")), "no chat in this zip"),
            (Zip(("a/message_1.json", "{}"), ("b/message_1.json", "{}")), "more than one chat"),
            (Zip(("_chat.txt", new string('x', 2_100_000))), "too long"), // a few KB zipped
        ];
        foreach (var (file, expected) in bad)
        {
            var res = await Upload(client, "chat.zip", file);
            var body = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{expected}: {res.StatusCode} {body}");
            Assert.Contains(expected, (await res.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        }
    }
}
