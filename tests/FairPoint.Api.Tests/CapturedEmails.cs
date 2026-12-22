using System.Collections.Concurrent;
using FairPoint.Api.Features.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FairPoint.Api.Tests;

// Keeps every email the API sends instead of sending it, so tests can read codes and links.
public class CapturedEmails(IConfiguration config, IHostEnvironment env, ILogger<EmailSender> log) : EmailSender(config, env, log)
{
    public ConcurrentQueue<(string To, string Subject, string Html)> Sent { get; } = new();

    public override Task SendAsync(string to, string subject, string html)
    {
        Sent.Enqueue((to, subject, html));
        return Task.CompletedTask;
    }

    // Email jobs run on Hangfire, which checks its queue every 15 seconds.
    public async Task<(string To, string Subject, string Html)> WaitForAsync(string to, string subjectStart)
    {
        for (var i = 0; i < 80; i++, await Task.Delay(500))
            if (Sent.LastOrDefault(m => m.To == to && m.Subject.StartsWith(subjectStart)) is { To: not null } m) return m;
        throw new TimeoutException($"no \"{subjectStart}\" email to {to}");
    }
}
