using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Notifications;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Court;

public class CourtJobs(AppDbContext db, NotificationService notifications)
{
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
