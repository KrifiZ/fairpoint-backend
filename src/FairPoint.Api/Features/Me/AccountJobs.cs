using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Processing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Me;

public class AccountJobs(AppDbContext db, UserManager<User> users, MediaService media, ILogger<AccountJobs> log)
{
    // Daily. Deletes every closed account and everything it owns, well inside the 30 days the Terms promise.
    // Votes it cast stay counted in other people's splits; only the rows that tie them to the account go.
    public async Task DeleteClosedAsync(CancellationToken ct)
    {
        var closed = await db.Users.Where(u => u.ClosingAt != null).Select(u => u.Id).ToListAsync(ct);
        foreach (var userId in closed)
        {
            var args = await db.Arguments.IgnoreQueryFilters().Where(a => a.OwnerId == userId).Select(a => a.Id).ToListAsync(ct);
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var cases = db.CourtCases.Where(c => c.OwnerId == userId).Select(c => c.Id);
                await db.Votes.Where(v => cases.Contains(v.CaseId) || v.UserId == userId).ExecuteDeleteAsync(ct);
                await db.Reports.Where(r => cases.Contains(r.CaseId) || r.UserId == userId).ExecuteDeleteAsync(ct);
                await db.CourtCases.Where(c => c.OwnerId == userId).ExecuteDeleteAsync(ct);
                await db.Results.Where(r => args.Contains(r.ArgumentId)).ExecuteDeleteAsync(ct);
                await db.Transcripts.Where(t => args.Contains(t.ArgumentId)).ExecuteDeleteAsync(ct);
                await db.RecordingChunks.Where(c => args.Contains(c.ArgumentId)).ExecuteDeleteAsync(ct);
                await db.Arguments.IgnoreQueryFilters().Where(a => a.OwnerId == userId).ExecuteDeleteAsync(ct);
                await db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);
                await db.NotificationSettings.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);
                await db.OneTimeCodes.Where(c => c.UserId == userId).ExecuteDeleteAsync(ct);
                await db.Subscriptions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
            }
            foreach (var id in args) media.DeleteAll(id);
            // Identity's own rows (logins, claims, tokens) go with the user.
            if (await users.FindByIdAsync(userId.ToString()) is { } user) await users.DeleteAsync(user);
            log.LogInformation("Deleted closed account {UserId} with {Arguments} arguments", userId, args.Count);
        }
    }
}
