using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using FairPoint.Api.Features.Me;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class ArgumentDetailsTests(ApiFactory api)
{
    // A text argument, analysed by the fake Claude in the background.
    async Task<(HttpClient Owner, Guid Id)> AnalysedArgumentAsync()
    {
        var (owner, _) = await api.SignUpAsync();
        var created = (await (await owner.PostAsJsonAsync("/api/arguments", new
        {
            source = "Text", title = "Dishes", consent = true,
            messages = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } },
        })).Content.ReadFromJsonAsync<ArgumentCreated>())!;
        // Hangfire checks its queue every 15 seconds.
        for (var i = 0; i < 80; i++, await Task.Delay(500))
            if (await api.WithDbAsync(db => db.Arguments.AnyAsync(a => a.Id == created.Id && a.Status == ArgumentStatus.Done))) break;
        return (owner, created.Id);
    }

    [Fact]
    public async Task TheOwnerSeesEverythingAndNobodyElseSeesAnything()
    {
        var (owner, id) = await AnalysedArgumentAsync();
        var details = (await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!;
        Assert.Equal(("Dishes", "Done", "Ana", "Leo", 2, false), (details.Title, details.Status, details.SpeakerAName, details.SpeakerBName, details.MessageCount, details.SafetyFlag));
        Assert.Equal("unresolved", details.Summary!.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, details.Script!.RootElement.GetArrayLength());
        Assert.Equal(81, details.Verdict!.RootElement.GetProperty("winRate").GetProperty("a").GetInt32());
        Assert.NotNull(details.MediaDeletedAt);
        Assert.DoesNotContain("cost", await owner.GetStringAsync($"/api/arguments/{id}"), StringComparison.OrdinalIgnoreCase);
        var listed = (await owner.GetFromJsonAsync<JsonElement>("/api/arguments"))[0];
        Assert.Equal(("Dishes", "Ana", "Leo", "Done"), (listed.GetProperty("title").GetString(), listed.GetProperty("speakerAName").GetString(),
            listed.GetProperty("speakerBName").GetString(), listed.GetProperty("status").GetString()));

        var (stranger, _) = await api.SignUpAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/arguments/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/arguments/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().GetAsync($"/api/arguments/{id}")).StatusCode);
    }

    [Fact]
    public async Task OnlyTheOwnerCanRenameThePeople()
    {
        var (owner, id) = await AnalysedArgumentAsync();
        var (stranger, _) = await api.SignUpAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PutAsJsonAsync($"/api/arguments/{id}/speakers", new { speakerAName = "X", speakerBName = "Y" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"/api/arguments/{id}/speakers", new { speakerAName = " ", speakerBName = "Y" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsJsonAsync($"/api/arguments/{id}/speakers", new { speakerAName = " Anna ", speakerBName = "Leon" })).StatusCode);

        var details = (await owner.GetFromJsonAsync<ArgumentDetails>($"/api/arguments/{id}"))!;
        Assert.Equal(("Anna", "Leon"), (details.SpeakerAName, details.SpeakerBName));
    }

    [Fact]
    public async Task DeletingRemovesEverythingButStillCountsTowardsTheQuota()
    {
        var (owner, id) = await AnalysedArgumentAsync();
        var (stranger, _) = await api.SignUpAsync();
        var caseId = Guid.NewGuid();
        await api.WithDbAsync(async db =>
        {
            var empty = JsonDocument.Parse("[]");
            db.CourtCases.Add(new CourtCase { Id = caseId, ArgumentId = id, Name = "n", Topic = "t", ShareToken = Guid.NewGuid().ToString(), Script = empty, Summary = empty, Verdict = empty });
            db.Votes.Add(new Vote { CaseId = caseId, UserId = Guid.NewGuid(), Choice = Side.A });
            db.Reports.Add(new Report { CaseId = caseId, UserId = Guid.NewGuid(), Reason = "r" });
            return await db.SaveChangesAsync();
        });
        var media = Path.Combine(api.MediaPath, id.ToString("N"));
        Directory.CreateDirectory(media);
        await File.WriteAllTextAsync(Path.Combine(media, "audio.wav"), "x");
        var used = (await owner.GetFromJsonAsync<UsageResponse>("/api/me/usage"))!.Used;

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/arguments/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/arguments/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/arguments/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/arguments/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync($"/api/arguments/{id}")).StatusCode);
        Assert.DoesNotContain(id.ToString(), await owner.GetStringAsync("/api/arguments"));
        Assert.False(Directory.Exists(media));
        Assert.Equal((0, 0, 0, 0, 0), await api.WithDbAsync(async db => (
            await db.Transcripts.CountAsync(t => t.ArgumentId == id), await db.Results.CountAsync(r => r.ArgumentId == id),
            await db.CourtCases.CountAsync(c => c.ArgumentId == id), await db.Votes.CountAsync(v => v.CaseId == caseId),
            await db.Reports.CountAsync(r => r.CaseId == caseId))));

        // What stays is an empty row that still counts this month.
        var row = await api.WithDbAsync(db => db.Arguments.IgnoreQueryFilters().SingleAsync(a => a.Id == id));
        Assert.Equal((null, "", ""), (row.Title, row.SpeakerAName, row.SpeakerBName));
        Assert.Equal(used, (await owner.GetFromJsonAsync<UsageResponse>("/api/me/usage"))!.Used);
    }
}
