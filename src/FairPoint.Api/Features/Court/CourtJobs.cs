using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Notifications;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Court;

public class CourtJobs(AppDbContext db, NotificationService notifications, IConfiguration config)
{
    // Daily, for open cases whose owner kept the summary on, and only when there were new votes.
    // The case name is the one shown in public; no script text goes in the email.
    public async Task DailySummaryAsync(CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        var cases = await db.CourtCases
            .Where(c => c.Status == CaseStatus.Open && c.DailySummary)
            .Select(c => new { c.CaseNo, c.Name, c.OwnerId, c.VotesA, c.VotesB, New = db.Votes.Count(v => v.CaseId == c.Id && v.CreatedAt >= since) })
            .Where(c => c.New > 0).ToListAsync(ct);
        foreach (var c in cases)
        {
            var total = c.VotesA + c.VotesB;
            await notifications.EmailAsync(c.OwnerId, s => s.DailySummary, $"Your court case: {c.New:N0} new votes today",
                $"""<p>#{c.CaseNo:D4} {System.Net.WebUtility.HtmlEncode(c.Name)} got {c.New:N0} new votes. Partner A has {Math.Round(100.0 * c.VotesA / total)}% of {total:N0} so far.</p><p><a href="{config["App:BaseUrl"]}/court/{c.CaseNo}/owner">See your case</a></p>""", ct);
        }
    }

    // Scheduled for closes_at when the case opens. Freezes the split and makes the result public.
    public async Task CloseCaseAsync(Guid caseId, CancellationToken ct)
    {
        var c = await db.CourtCases.FindAsync([caseId], ct);
        if (c is null || c.Status != CaseStatus.Open) return;

        var total = c.VotesA + c.VotesB;
        c.FinalAPct = total == 0 ? null : Math.Round(100m * c.VotesA / total, 1);
        c.Status = CaseStatus.Closed;
        await db.SaveChangesAsync(ct);

        var link = $"/court/{c.CaseNo}/result";
        await notifications.NotifyAsync(c.OwnerId, NotificationType.CaseClosed, "Your court case closed", $"#{c.CaseNo:D4} {c.Name}", link, ct);
        // ponytail: one notification per voter in a loop; batch insert if cases get thousands of voters.
        var voters = await db.Votes.Where(v => v.CaseId == caseId).Select(v => v.UserId).ToListAsync(ct);
        foreach (var voter in voters)
            await notifications.NotifyAsync(voter, NotificationType.CaseClosed, "A case you voted on closed", $"#{c.CaseNo:D4} {c.Name}", link, ct);
    }
}
