using Azure;
using Azure.Communication.Email;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Notifications;

// Every event writes one row and pushes the new unread count to the bell.
public class NotificationService(AppDbContext db, IHubContext<LiveHub> live)
{
    public async Task NotifyAsync(Guid userId, NotificationType type, string title, string body, string? link, CancellationToken ct)
    {
        db.Notifications.Add(new Notification
        {
            UserId = userId, Type = type, Title = title, Body = body, Link = link, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);

        var unread = await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);
        await live.Clients.User(userId.ToString()).SendAsync("NotificationCreated", new { unread }, ct);
    }
}

// Run as a Hangfire job so a failed send retries without blocking processing.
// Never put transcript or script text in an email.
public class EmailSender(IConfiguration config, IHostEnvironment env, ILogger<EmailSender> log)
{
    readonly EmailClient? _client = config["Email:ConnectionString"] is { Length: > 0 } cs ? new EmailClient(cs) : null;

    public async Task SendAsync(string to, string subject, string html)
    {
        if (_client is null)
        {
            // ponytail: no ACS connection string in dev -> log instead of send.
            log.LogInformation("Email (not sent, no ACS configured) to {To}: {Subject}", to, subject);
            // Dev only: shows verification codes and reset links in the console.
            if (env.IsDevelopment()) log.LogInformation("{Html}", html);
            return;
        }
        await _client.SendAsync(WaitUntil.Started, config["Email:From"] ?? "hello@fairpoint.app", to, subject, html);
    }
}
