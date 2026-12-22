using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Notifications;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Me;

public record MeResponse(Guid Id, string DisplayName, string Email, DateTimeOffset? EmailVerifiedAt, string Plan)
{
    public static MeResponse From(User u) => new(u.Id, u.DisplayName, u.Email!, u.EmailVerifiedAt, u.Plan.ToString());
}

// Limit is null when the plan has none.
public record UsageResponse(int Used, int? Limit, string Plan);

public static class MeEndpoints
{
    public const int FreeArgumentsPerMonth = 3;

    public static void MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/me").WithTags("Me").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal p, AppDbContext db) =>
            await db.Users.Where(u => u.Id == p.UserId())
                .Select(u => new MeResponse(u.Id, u.DisplayName, u.Email!, u.EmailVerifiedAt, u.Plan.ToString()))
                .FirstOrDefaultAsync() is { } me ? Results.Ok(me) : Results.NotFound()).Produces<MeResponse>();

        // Close the account: hidden at once (signed out here, other devices within the 5-minute stamp check, its court
        // cases off the docket), then AccountJobs deletes everything within a day.
        g.MapDelete("/", async (ClaimsPrincipal p, UserManager<User> users, SignInManager<User> signIn, AppDbContext db,
            NotificationService notifications, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(p) is not { } user) return Results.NotFound();
            var now = DateTimeOffset.UtcNow;
            user.ClosingAt = now;
            await users.UpdateAsync(user);
            await users.UpdateSecurityStampAsync(user);
            await db.CourtCases.Where(c => c.OwnerId == user.Id && c.Status != CaseStatus.Removed)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CaseStatus.Removed), ct);
            await notifications.EmailAsync(user.Id, null, EmailTemplates.AccountClosing(now.AddDays(30)), ct);
            await signIn.SignOutAsync();
            return Results.NoContent();
        });

        g.MapGet("/usage", (ClaimsPrincipal p, AppDbContext db, CancellationToken ct) => UsageAsync(db, p.UserId(), ct));
    }

    // Also the quota check when an argument is created, so the number shown and the number enforced can't differ.
    public static async Task<UsageResponse> UsageAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var used = await db.Arguments.IgnoreQueryFilters().CountAsync(a => a.OwnerId == userId && a.CreatedAt >= monthStart, ct);
        var plan = await db.Users.Where(u => u.Id == userId).Select(u => u.Plan).FirstAsync(ct);
        // ponytail: Pro limit is still [PRO LIMIT] in the design -> null (unlimited) until decided.
        return new UsageResponse(used, plan == Plan.Free ? FreeArgumentsPerMonth : null, plan.ToString());
    }
}
