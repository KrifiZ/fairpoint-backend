using FairPoint.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Auth;

public class AuthJobs(AppDbContext db)
{
    public static readonly TimeSpan UnverifiedLifetime = TimeSpan.FromDays(7);

    // Daily. Frees emails that someone registered but never verified. Such accounts can't start an argument or vote,
    // so they own only codes and notifications. Identity's own rows go with the user by cascade.
    // ponytail: terms_accepted_at doubles as the sign-up time; add created_at if re-accepting new terms lands.
    public async Task DeleteUnverifiedAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - UnverifiedLifetime;
        var stale = db.Users.Where(u => u.EmailVerifiedAt == null && u.TermsAcceptedAt < cutoff);
        var ids = stale.Select(u => u.Id);
        await db.OneTimeCodes.Where(c => ids.Contains(c.UserId)).ExecuteDeleteAsync(ct);
        await db.Notifications.Where(n => ids.Contains(n.UserId)).ExecuteDeleteAsync(ct);
        await stale.ExecuteDeleteAsync(ct);
    }
}
