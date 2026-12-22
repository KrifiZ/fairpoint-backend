using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Me;
using FairPoint.Api.Features.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FairPoint.Api.Tests;

public class EmailTemplateTests
{
    [Fact]
    public void WhatUsersTypeIsEncodedAndOnlySwitchableEmailsOfferTheSwitch()
    {
        var summary = EmailTemplates.DailySummary(412, "<script>x</script> & co", 5, 20, 60, "https://f/court/412/owner", "https://f/settings/notifications");
        Assert.Contains("&lt;script&gt;x&lt;/script&gt; &amp; co", summary.Html);
        Assert.Contains("email settings", summary.Html);
        Assert.DoesNotContain("email settings", EmailTemplates.PasswordChanged().Html);
        Assert.Equal("123456 is your FairPoint code", EmailTemplates.VerificationCode("123456", "https://f/v").Subject);
    }
}

[Collection("api")]
public class AccountTests(ApiFactory api)
{
    async Task<Guid> IdAsync(string email) => await api.WithDbAsync(db => db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync());

    Task NotifyAsync(Guid userId, NotificationType type, int minutesAgo) => api.WithDbAsync(async db =>
    {
        db.Notifications.Add(new Notification { UserId = userId, Type = type, Title = type.ToString(), Body = "", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo) });
        return await db.SaveChangesAsync();
    });

    [Fact]
    public async Task NotificationsFilterPageAndRemember()
    {
        var (client, email) = await api.SignUpAsync();
        var (other, _) = await api.SignUpAsync();
        var id = await IdAsync(email);
        for (var i = 0; i < 22; i++) await NotifyAsync(id, NotificationType.CourtVotes, i + 10);
        await NotifyAsync(id, NotificationType.VerdictReady, 1);

        var first = (await client.GetFromJsonAsync<NotificationPage>("/api/notifications"))!;
        Assert.Equal((20, 23, "VerdictReady"), (first.Items.Count, first.Unread, first.Items[0].Type));
        var second = (await client.GetFromJsonAsync<NotificationPage>($"/api/notifications?cursor={Uri.EscapeDataString(first.NextCursor!.Value.ToString("O"))}"))!;
        Assert.Equal((3, (DateTimeOffset?)null), (second.Items.Count, second.NextCursor));
        Assert.Single((await client.GetFromJsonAsync<NotificationPage>("/api/notifications?filter=verdicts"))!.Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/notifications?filter=cats")).StatusCode);

        var verdict = first.Items[0].Id;
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/notifications/{verdict}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/notifications/{verdict}/read", null)).StatusCode);
        Assert.Equal(22, (await client.GetFromJsonAsync<NotificationPage>("/api/notifications?filter=unread"))!.Unread);

        // Defaults until changed, then exactly what was saved.
        Assert.Equal(new NotificationSettingsDto(true, true, true, false), await client.GetFromJsonAsync<NotificationSettingsDto>("/api/me/notification-settings"));
        await client.PutAsJsonAsync("/api/me/notification-settings", new NotificationSettingsDto(false, true, false, true));
        Assert.Equal(new NotificationSettingsDto(false, true, false, true), await client.GetFromJsonAsync<NotificationSettingsDto>("/api/me/notification-settings"));
    }

    [Fact]
    public async Task ALoginLinkWorksOnceAndCreatesTheAccount()
    {
        var anonymous = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        anonymous.DefaultRequestHeaders.Add("X-Forwarded-For", "10.9.9.9");
        var email = $"{Guid.NewGuid():N}@example.com";
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/api/auth/login-link", new { email = "not an email" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await anonymous.PostAsJsonAsync("/api/auth/login-link", new { email, returnTo = "//evil.example/steal" })).StatusCode);

        var mail = await api.Emails.WaitForAsync(email, "Your FairPoint login link");
        var link = Regex.Match(mail.Html, @"/login/link\?id=([0-9a-f-]+)&amp;secret=([\w-]+)&amp;returnTo=([^""]+)");
        Assert.Equal("%2Fcourt", link.Groups[3].Value); // somewhere else after login is not allowed
        var (id, secret) = (Guid.Parse(link.Groups[1].Value), link.Groups[2].Value);

        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/api/auth/login-link/confirm", new { id, secret = "wrong" })).StatusCode);
        var me = await (await anonymous.PostAsJsonAsync("/api/auth/login-link/confirm", new { id, secret })).Content.ReadFromJsonAsync<MeResponse>();
        Assert.NotNull(me!.EmailVerifiedAt); // the link proves the address
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/api/auth/login-link/confirm", new { id, secret })).StatusCode); // once
    }

    [Fact]
    public async Task ClosingAnAccountHidesItAtOnceAndTheJobDeletesEverything()
    {
        var (client, email) = await api.SignUpAsync();
        var id = await IdAsync(email);
        await NotifyAsync(id, NotificationType.VerdictReady, 1);
        await client.PostAsJsonAsync("/api/arguments", new
        {
            source = "Text", consent = true,
            messages = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } },
        });

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode); // signed out
        var again = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.PostAsJsonAsync("/api/auth/login", new { email, password = "long enough password" })).StatusCode);
        await api.Emails.WaitForAsync(email, "Your FairPoint account is closing");

        using (var scope = api.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccountJobs>().DeleteClosedAsync(default);
        Assert.Equal((0, 0, 0), await api.WithDbAsync(async db => (
            await db.Users.CountAsync(u => u.Id == id),
            await db.Arguments.IgnoreQueryFilters().CountAsync(a => a.OwnerId == id),
            await db.Notifications.CountAsync(n => n.UserId == id))));
    }

    [Fact]
    public async Task TheLastFreeArgumentOfTheMonthIsAnnounced()
    {
        var (client, email) = await api.SignUpAsync();
        for (var i = 0; i < MeEndpoints.FreeArgumentsPerMonth; i++)
            await client.PostAsJsonAsync("/api/arguments", new
            {
                source = "Text", consent = true,
                messages = new[] { new { sender = "Ana", text = "You never wash up" }, new { sender = "Leo", text = "I did yesterday" } },
            });
        var id = await IdAsync(email);
        Assert.Equal(1, await api.WithDbAsync(db => db.Notifications.CountAsync(n => n.UserId == id && n.Type == NotificationType.Quota)));
        await api.Emails.WaitForAsync(email, "You've used your free arguments");
    }
}
