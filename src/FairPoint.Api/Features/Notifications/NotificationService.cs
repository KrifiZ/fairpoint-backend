using System.Linq.Expressions;
using System.Net;
using System.Net.Mail;
using Azure;
using Azure.Communication.Email;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Hubs;
using Hangfire;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Notifications;

// Every event writes one row and pushes the new unread count to the bell.
public class NotificationService(AppDbContext db, IHubContext<LiveHub> live, IBackgroundJobClient jobs, IConfiguration config)
{
    public const string SettingsPath = "/settings/notifications";

    // A full link into the app, for emails.
    public string Url(string path) => $"{config["App:BaseUrl"]}{path}";

    // Queues an email from EmailTemplates. With a switch, only if the user's switch for that kind of email is on
    // (it is until they turn it off); account and payment emails pass no switch and always go.
    public async Task EmailAsync(Guid userId, Expression<Func<NotificationSettings, bool>>? wants, Email email, CancellationToken ct)
    {
        if (wants is not null && await db.NotificationSettings.Where(n => n.UserId == userId).Select(wants).ToListAsync(ct) is [false]) return;
        var to = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).SingleAsync(ct);
        if (to is not null) jobs.Enqueue<EmailSender>(e => e.SendAsync(to, email.Subject, email.Html));
    }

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
// Sends through whichever is configured: SMTP (Email:Smtp:Host, e.g. Gmail with an app password, free for low volume)
// or Azure Communication Services (Email:ConnectionString). With neither, as in development, it only logs.
public class EmailSender(IConfiguration config, IHostEnvironment env, ILogger<EmailSender> log)
{
    readonly EmailClient? _acs = config["Email:ConnectionString"] is { Length: > 0 } cs ? new EmailClient(cs) : null;

    // Run as a Hangfire job: a failed send retries on its own, without holding up whoever asked for it.
    public virtual async Task SendAsync(string to, string subject, string html)
    {
        var from = config["Email:From"] ?? "hello@fairpoint.app";
        if (config["Email:Smtp:Host"] is { Length: > 0 } host)
        {
            // ponytail: System.Net.Mail is enough for one STARTTLS login; MailKit if a provider ever needs more.
            using var smtp = new SmtpClient(host, config.GetValue("Email:Smtp:Port", 587))
            {
                EnableSsl = config.GetValue("Email:Smtp:Ssl", true), // STARTTLS; off only for a local test server
                Credentials = new NetworkCredential(config["Email:Smtp:User"], config["Email:Smtp:Password"]),
            };
            using var message = new MailMessage(new MailAddress(from, "FairPoint"), new MailAddress(to)) { Subject = subject, Body = html, IsBodyHtml = true };
            await smtp.SendMailAsync(message);
            return;
        }
        if (_acs is not null)
        {
            await _acs.SendAsync(WaitUntil.Started, from, to, subject, html);
            return;
        }
        log.LogInformation("Email (not sent, no SMTP or ACS configured) to {To}: {Subject}", to, subject);
        // Dev only: shows verification codes and links in the console.
        if (env.IsDevelopment()) log.LogInformation("{Html}", html);
    }
}
