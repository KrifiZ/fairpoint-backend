using System.Net;
using System.Net.Http.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class RetryTests(ApiFactory api)
{
    async Task WaitForAsync(Guid id, ArgumentStatus status)
    {
        // Hangfire checks its queue every 15 seconds.
        for (var i = 0; i < 80; i++, await Task.Delay(500))
            if (await api.WithDbAsync(db => db.Arguments.AnyAsync(a => a.Id == id && a.Status == status))) return;
        Assert.Fail($"argument never reached {status}");
    }

    Task<bool> NotifiedAsync(Guid id, NotificationType type) =>
        api.WithDbAsync(db => db.Notifications.AnyAsync(n => n.Type == type && n.Link == $"/arguments/{id}"));

    [Fact]
    public async Task AFailedVerdictCanBeTriedAgainWithoutPayingForTheScriptTwice()
    {
        var original = api.Claude.Reply;
        // A score out of range makes the verdict step throw, after the script is already saved.
        var broken = FakeClaude.Verdict.Replace("\"score\":9", "\"score\":11");
        api.Claude.Reply = b => FakeClaude.Message(FakeClaude.IsVerdict(b) ? broken : FakeClaude.Script);
        try
        {
            var (owner, _) = await api.SignUpAsync();
            var (stranger, _) = await api.SignUpAsync();
            var id = (await (await owner.PostAsJsonAsync("/api/arguments", new
            {
                source = "Text", consent = true,
                messages = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } },
            })).Content.ReadFromJsonAsync<ArgumentCreated>())!.Id;

            await WaitForAsync(id, ArgumentStatus.Failed);
            var failed = (await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!;
            Assert.Equal(("Something went wrong on our side.", true, true), (failed.Error, failed.CanRetry, failed.Script is not null));
            Assert.True(await NotifiedAsync(id, NotificationType.ProcessingFailed));

            api.Claude.Reply = original;
            var sent = api.Claude.Requests.Count;
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/arguments/{id}/retry", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsync($"/api/arguments/{id}/retry", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync($"/api/arguments/{id}/retry", null)).StatusCode); // already queued

            await WaitForAsync(id, ArgumentStatus.Done);
            Assert.Equal(1, api.Claude.Requests.Count - sent); // only the verdict, the script was kept
            var done = (await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!;
            Assert.Equal((null, false), (done.Error, done.CanRetry));
            Assert.True(await NotifiedAsync(id, NotificationType.VerdictReady));
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync($"/api/arguments/{id}/retry", null)).StatusCode);
        }
        finally { api.Claude.Reply = original; }
    }
}
