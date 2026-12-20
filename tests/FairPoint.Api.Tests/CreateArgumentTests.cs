using System.Net;
using System.Net.Http.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using FairPoint.Api.Features.Me;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class CreateArgumentTests(ApiFactory api)
{
    static readonly object Chat = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } };

    static Task<HttpResponseMessage> Create(HttpClient client, object? source = null, string? title = null, string? language = "pl", bool consent = true, object? messages = null) =>
        client.PostAsJsonAsync("/api/arguments", new { source = source ?? "Text", title, language, consent, emailWhenDone = true, messages = messages ?? Chat });

    [Fact]
    public async Task SavesTheArgumentAndCountsIt()
    {
        var (client, _) = await api.SignUpAsync();

        var res = await Create(client, title: "  Dishes  ");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var text = (await res.Content.ReadFromJsonAsync<ArgumentCreated>())!;
        Assert.Equal("Queued", text.Status);
        var upload = (await (await Create(client, "Upload", language: null)).Content.ReadFromJsonAsync<ArgumentCreated>())!;
        Assert.Equal("Uploading", upload.Status);

        var saved = await api.WithDbAsync(db => db.Arguments.SingleAsync(a => a.Id == text.Id));
        Assert.Equal(("Dishes", "pl", true, false), (saved.Title, saved.Language, saved.EmailWhenDone, saved.PostAfterVerdict));
        Assert.True(saved.ConsentAt > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal("auto", await api.WithDbAsync(db => db.Arguments.Where(a => a.Id == upload.Id).Select(a => a.Language).SingleAsync()));

        Assert.Equal(new UsageResponse(2, 3, "Free"), await client.GetFromJsonAsync<UsageResponse>("/api/me/usage"));
        Assert.Contains("fairpoint_arguments_created_total{", await client.GetStringAsync("/metrics"));
    }

    [Fact]
    public async Task RejectsBadInputWithoutUsingTheQuota()
    {
        var (client, _) = await api.SignUpAsync();
        HttpResponseMessage[] bad =
        [
            await Create(client, consent: false),
            await Create(client, language: "fr"),
            await Create(client, title: new string('x', 101)),
            await Create(client, "Telepathy"),
            await Create(client, 99),
            await client.PostAsJsonAsync("/api/arguments", new { consent = true }),
            await client.PostAsJsonAsync("/api/arguments", new { source = "Text", consent = true }),
            await Create(client, messages: new[] { new { sender = "Ana", text = "Hello?" } }),
            await Create(client, messages: new[] { new { text = "Who wrote this" }, new { text = "And this" } }),
        ];
        Assert.All(bad, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Equal(0, (await client.GetFromJsonAsync<UsageResponse>("/api/me/usage"))!.Used);
    }

    [Fact]
    public async Task ParallelRequestsCannotPassTheFreeQuota()
    {
        var (client, _) = await api.SignUpAsync();
        var codes = (await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Create(client)))).Select(r => r.StatusCode).ToList();
        Assert.Equal(3, codes.Count(c => c == HttpStatusCode.Created));
        Assert.Equal(7, codes.Count(c => c == HttpStatusCode.PaymentRequired));
    }

    [Fact]
    public async Task QuotaResetsMonthlyAndDoesNotApplyToPro()
    {
        var (client, email) = await api.SignUpAsync();
        for (var i = 0; i < 3; i++) await Create(client);
        Assert.Equal(HttpStatusCode.PaymentRequired, (await Create(client)).StatusCode);

        await api.WithDbAsync(db => db.Arguments.Where(a => db.Users.Any(u => u.Id == a.OwnerId && u.Email == email))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, DateTimeOffset.UtcNow.AddDays(-32))));
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.Created, (await Create(client)).StatusCode);
        Assert.Equal(HttpStatusCode.PaymentRequired, (await Create(client)).StatusCode);

        await api.WithDbAsync(db => db.Users.Where(u => u.Email == email).ExecuteUpdateAsync(s => s.SetProperty(u => u.Plan, Plan.Pro)));
        Assert.Equal(HttpStatusCode.Created, (await Create(client)).StatusCode);
    }

    [Fact]
    public async Task NeedsAVerifiedAccount()
    {
        var (unverified, _) = await api.SignUpAsync(verified: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await Create(unverified)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Create(api.CreateClient())).StatusCode);
    }
}
