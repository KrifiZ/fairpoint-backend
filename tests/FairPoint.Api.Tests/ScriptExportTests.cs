using System.Net;
using System.Text.Json;
using FairPoint.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class ScriptExportTests(ApiFactory api)
{
    async Task<Guid> DoneAsync(string email, string title)
    {
        var id = Guid.NewGuid();
        await api.WithDbAsync(async db =>
        {
            var owner = await db.Users.SingleAsync(u => u.Email == email);
            db.Arguments.Add(new Argument
            {
                Id = id, OwnerId = owner.Id, Source = ArgumentSource.Text, Status = ArgumentStatus.Done, Title = title,
                SpeakerAName = "Ola", SpeakerBName = "Kuba", ConsentAt = DateTimeOffset.UtcNow, CreatedAt = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero),
                Result = new Result
                {
                    Script = JsonDocument.Parse("""[{"speaker":"A","text":"Pyta o naczynia"},{"speaker":"B","text":"Mówi, że zmywał wczoraj"}]"""),
                    Summary = JsonDocument.Parse("""{"topic":"Naczynia","positionA":"Chce pomocy.","positionB":"Uważa, że pomaga.","outcome":"unresolved"}"""),
                    Verdict = JsonDocument.Parse("""{"winRate":{"a":62,"b":38,"draw":false},"scores":{},"moments":[]}"""),
                    Model = "m",
                },
            });
            return await db.SaveChangesAsync();
        });
        return id;
    }

    [Fact]
    public async Task ProDownloadsTheScriptAsTextFreeDoesNot()
    {
        var (client, email) = await api.SignUpAsync();
        var (stranger, _) = await api.SignUpAsync();
        var id = await DoneAsync(email, "Zmywanie łazienki, znowu");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/arguments/{id}/script.txt")).StatusCode);
        await api.WithDbAsync(db => db.Users.Where(u => u.Email == email).ExecuteUpdateAsync(s => s.SetProperty(u => u.Plan, Plan.Pro)));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/arguments/{id}/script.txt")).StatusCode);

        var res = await client.GetAsync($"/api/arguments/{id}/script.txt");
        Assert.Equal("fairpoint-zmywanie-lazienki-znowu.txt", res.Content.Headers.ContentDisposition!.FileName);
        var text = await res.Content.ReadAsStringAsync();
        Assert.Contains("Ola: Pyta o naczynia\r\nKuba: Mówi, że zmywał wczoraj".Replace("\r\n", Environment.NewLine), text);
        Assert.Contains("Ola argued fairer: Ola 62%, Kuba 38%.", text);
        Assert.Contains("20 December 2026", text);
    }
}
