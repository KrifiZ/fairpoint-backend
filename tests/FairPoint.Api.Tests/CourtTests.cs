using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Court;
using FairPoint.Api.Features.Processing;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

public class AnonymiseTests
{
    static readonly Argument Arg = new() { SpeakerAName = "Ana", SpeakerBName = "Leo" };
    static readonly CourtCopy Copy = new(
        [new("A", "Ana asks Leo for help"), new("B", "Says no")], new("Dishes", "Wants help.", "Says no.", "unresolved"),
        [new("B", "No, Ana.", "21:05", "insult", "Rude to Ana")]);

    static AnalysisService Service(string reply)
    {
        var fake = new FakeClaude { Reply = _ => FakeClaude.Message(reply) };
        return new(fake.Client(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AnalysisService>.Instance);
    }

    [Fact]
    public async Task NamesTheModelMissedAreReplacedAndTheCaseNameIsChecked()
    {
        // The model left both names in, and "Anabel" must survive: only whole words are names.
        var reply = """
            {"nameDetails":["Kraków","Marek"],"script":[{"speaker":"A","text":"ana asks Leo for help, like Anabel did"},{"speaker":"B","text":"Says no"}],
             "summary":{"topic":"Dishes","positionA":"Wants help from Leo.","positionB":"Says no.","outcome":"unresolved"},
             "moments":[{"speaker":"B","quote":"No, Ana.","at":"21:05","tag":"insult","reason":"Rude to Partner A"}]}
            """;
        var result = await Service(reply).AnonymiseAsync(Arg, "Leo w Krakowie", Copy, default);
        Assert.Equal("Partner A asks Partner B for help, like Anabel did", result.Copy.Script[0].Text);
        Assert.Equal("Wants help from Partner B.", result.Copy.Summary.PositionA);
        Assert.Equal("No, Partner A.", result.Copy.Moments[0].Quote);
        // The model names the town as "Kraków" and the name says "w Krakowie": still a match.
        // "Marek" was only in the script, which is already rewritten, so the user isn't asked to take it out of the name.
        Assert.Equal(["Kraków", "Leo"], result.NameDetails);
    }

    [Fact]
    public async Task ACopyThatLostLinesIsRefused() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service("""
            {"nameDetails":[],"script":[{"speaker":"A","text":"Partner A asks"}],
             "summary":{"topic":"t","positionA":"a","positionB":"b","outcome":"agreed"},"moments":[]}
            """).AnonymiseAsync(Arg, "Dishes", Copy, default));
}

[Collection("api")]
public class CourtTests(ApiFactory api)
{
    // The API sends sides as "A" and "B".
    static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    // A finished argument straight in the database, as the pipeline leaves it: faster than waiting for Hangfire.
    async Task<Guid> VerdictAsync(string email, ArgumentStatus status = ArgumentStatus.Done)
    {
        var id = Guid.NewGuid();
        await api.WithDbAsync(async db =>
        {
            var owner = await db.Users.SingleAsync(u => u.Email == email);
            db.Arguments.Add(new Argument
            {
                Id = id, OwnerId = owner.Id, Source = ArgumentSource.Text, Status = status, SpeakerAName = "Ana", SpeakerBName = "Leo",
                MessageCount = 7, ConsentAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, DoneAt = DateTimeOffset.UtcNow,
                Result = new Result
                {
                    Script = JsonDocument.Parse("""[{"speaker":"A","text":"Ana says the dishes are never done"},{"speaker":"B","text":"Says he did them"}]"""),
                    Summary = JsonDocument.Parse("""{"topic":"Dishes","positionA":"Wants help.","positionB":"Thinks he helps.","outcome":"unresolved"}"""),
                    Verdict = status == ArgumentStatus.Flagged ? null : JsonDocument.Parse("""
                        {"scores":{"a":{"onTopic":{"score":9,"reason":"Ana stayed on it"},"listening":{"score":8,"reason":"r"},"consistency":{"score":8,"reason":"r"},"respect":{"score":9,"reason":"r"}},
                                   "b":{"onTopic":{"score":2,"reason":"r"},"listening":{"score":2,"reason":"r"},"consistency":{"score":2,"reason":"r"},"respect":{"score":2,"reason":"r"}}},
                         "moments":[{"speaker":"B","quote":"who took out the trash?","at":"21:05","tag":"changing_subject","reason":"r"}],
                         "winRate":{"a":81,"b":19,"draw":false}}
                        """),
                    SafetyFlag = status == ArgumentStatus.Flagged, Model = "claude-sonnet-5-5",
                },
            });
            return await db.SaveChangesAsync();
        });
        return id;
    }

    static object Post(Guid argumentId, string name = "Dinner, again", string topic = "Food", int days = 7, bool consent = true) =>
        new { argumentId, name, topic, days, partnerConsent = consent };

    async Task<int> PostAsync(HttpClient owner, Guid argumentId)
    {
        var res = await owner.PostAsJsonAsync("/api/court/cases", Post(argumentId));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<CasePosted>())!.CaseNo;
    }

    [Fact]
    public async Task PostingChecksTheFormAndTheArgument()
    {
        var (owner, email) = await api.SignUpAsync();
        var (stranger, _) = await api.SignUpAsync();
        var id = await VerdictAsync(email);

        foreach (var bad in new[] { Post(id, name: "ab"), Post(id, topic: "Cats"), Post(id, days: 5), Post(id, consent: false) })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/court/cases", bad)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync("/api/court/cases", Post(id))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/court/cases", Post(await VerdictAsync(email, ArgumentStatus.Flagged)))).StatusCode);

        // A real name in the case name is caught without trusting the model to spot it.
        var named = await owner.PostAsJsonAsync("/api/court/cases", Post(id, name: "Leo and the dishes"));
        Assert.Equal((HttpStatusCode)422, named.StatusCode);
        Assert.Contains("Leo", await named.Content.ReadAsStringAsync());

        var no = await PostAsync(owner, id);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/court/cases", Post(id))).StatusCode);
        Assert.Equal(no, (await owner.GetFromJsonAsync<FairPoint.Api.Features.Arguments.ArgumentDetails>($"/api/arguments/{id}", Json))!.CourtCaseNo);
    }

    [Fact]
    public async Task TheSplitStaysHiddenUntilYouVote()
    {
        var (owner, email) = await api.SignUpAsync();
        var (voter, _) = await api.SignUpAsync();
        var (other, _) = await api.SignUpAsync();
        var no = await PostAsync(owner, await VerdictAsync(email));
        var anonymous = api.CreateClient();

        // Nothing identifying in the public copy, and no split before a vote: not in the case, not on the docket.
        var page = await anonymous.GetStringAsync($"/api/court/cases/{no}");
        Assert.DoesNotContain("Ana", page);
        Assert.DoesNotContain("Leo", page);
        Assert.Null((await anonymous.GetFromJsonAsync<CaseView>($"/api/court/cases/{no}", Json))!.Split);
        var row = (await voter.GetFromJsonAsync<DocketPage>("/api/court/cases?sort=newest", Json))!.Items.Single(r => r.CaseNo == no);
        Assert.Equal(("Text", 7, null as Split), (row.Source, row.MessageCount, row.Split));
        Assert.Equal(HttpStatusCode.Forbidden, (await voter.GetAsync($"/api/court/cases/{no}/result")).StatusCode);
        Assert.Contains((await anonymous.GetFromJsonAsync<DocketPage>("/api/court/cases", Json))!.Items, r => r.CaseNo == no); // trending
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/court/cases?sort=unvoted")).StatusCode);
        Assert.Contains((await voter.GetFromJsonAsync<DocketPage>("/api/court/cases?sort=unvoted", Json))!.Items, r => r.CaseNo == no);
        Assert.DoesNotContain((await owner.GetFromJsonAsync<DocketPage>("/api/court/cases?sort=unvoted", Json))!.Items, r => r.CaseNo == no);

        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "A" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await voter.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "A", reasons = new[] { "looks" } })).StatusCode);
        var split = await (await voter.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "A", reasons = new[] { "consistency" } })).Content.ReadFromJsonAsync<Split>();
        Assert.Equal(new Split(1, 0, 100), split);
        Assert.Equal(HttpStatusCode.Conflict, (await voter.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "B" })).StatusCode);
        await other.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "B" });

        Assert.Equal(new Split(1, 1, 50), (await voter.GetFromJsonAsync<CaseView>($"/api/court/cases/{no}", Json))!.Split);
        var result = (await voter.GetFromJsonAsync<ResultView>($"/api/court/cases/{no}/result", Json))!;
        Assert.Equal((81, Side.A, "changing_subject"), (result.Ai.A, result.YourVote, result.KeyMoment!.Tag));
        Assert.Equal(new ReasonShare("consistency", 50), result.Reasons[0]);
        Assert.Equal(new VoterStats(1, 0, 1), result.Record); // a 1-1 crowd has no side; the AI picked A
        Assert.Equal(new VoterStats(1, 0, 1), await voter.GetFromJsonAsync<VoterStats>("/api/court/me/stats", Json));
    }

    [Fact]
    public async Task ThreeReportsHideACase()
    {
        var (owner, email) = await api.SignUpAsync();
        var no = await PostAsync(owner, await VerdictAsync(email));
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync($"/api/court/cases/{no}/report", new { reason = "mocks" })).StatusCode);
        for (var i = 0; i < 3; i++)
        {
            var (reporter, _) = await api.SignUpAsync();
            Assert.Equal(HttpStatusCode.NoContent, (await reporter.PostAsJsonAsync($"/api/court/cases/{no}/report", new { reason = "identifies" })).StatusCode);
            if (i == 0) await reporter.PostAsJsonAsync($"/api/court/cases/{no}/report", new { reason = "identifies" }); // twice counts once
        }
        Assert.Equal(HttpStatusCode.NotFound, (await api.CreateClient().GetAsync($"/api/court/cases/{no}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/court/cases/{no}/owner")).StatusCode); // the owner still sees it
    }

    [Fact]
    public async Task TheOwnerSharesThePageWithTheirPartnerAndCanRemoveTheCase()
    {
        var (owner, email) = await api.SignUpAsync();
        var (stranger, _) = await api.SignUpAsync();
        var no = await PostAsync(owner, await VerdictAsync(email));
        await stranger.PostAsJsonAsync($"/api/court/cases/{no}/vote", new { choice = "A" });

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/court/cases/{no}/owner")).StatusCode);
        var view = (await owner.GetFromJsonAsync<OwnerView>($"/api/court/cases/{no}/owner", Json))!;
        Assert.Equal(("Ana", "Leo", 1, 1, 100, (string?)null), (view.PartnerAName, view.PartnerBName, view.LastHour, view.Crowd.VotesA, view.Hourly[^1], view.ShareToken));

        var shared = (await (await owner.PatchAsJsonAsync($"/api/court/cases/{no}/owner", new { sharing = true, dailySummary = false })).Content.ReadFromJsonAsync<OwnerView>(Json))!;
        Assert.False(shared.DailySummary);
        var partner = await api.CreateClient().GetFromJsonAsync<OwnerView>($"/api/court/shared/{shared.ShareToken}", Json);
        Assert.Equal(("Leo", (string?)null), (partner!.PartnerBName, partner.ShareToken)); // the partner can't pass the link on as the owner
        await owner.PatchAsJsonAsync($"/api/court/cases/{no}/owner", new { sharing = false });
        Assert.Equal(HttpStatusCode.NotFound, (await api.CreateClient().GetAsync($"/api/court/shared/{shared.ShareToken}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/court/cases/{no}/owner")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/court/cases/{no}")).StatusCode);
        Assert.Equal(new VoterStats(0, 0, 0), await stranger.GetFromJsonAsync<VoterStats>("/api/court/me/stats", Json));
    }

    [Fact]
    public async Task OnlySixPaidTriesAnHourButFormMistakesAreFree()
    {
        var (owner, email) = await api.SignUpAsync();
        var id = await VerdictAsync(email);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/court/cases", Post(id, name: "ab"))).StatusCode); // free
        for (var i = 0; i < 6; i++) // each one reaches Claude, and the name is refused
            Assert.Equal((HttpStatusCode)422, (await owner.PostAsJsonAsync("/api/court/cases", Post(id, name: "Leo again"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await owner.PostAsJsonAsync("/api/court/cases", Post(id))).StatusCode);
    }

    [Fact]
    public async Task AFreeAccountHasTwoCasesOpenAtOnce()
    {
        var (owner, email) = await api.SignUpAsync();
        await PostAsync(owner, await VerdictAsync(email));
        await PostAsync(owner, await VerdictAsync(email));
        Assert.Equal(HttpStatusCode.PaymentRequired, (await owner.PostAsJsonAsync("/api/court/cases", Post(await VerdictAsync(email)))).StatusCode);
    }
}
