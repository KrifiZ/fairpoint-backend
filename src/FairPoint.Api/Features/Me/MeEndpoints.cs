using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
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

        g.MapDelete("/", Todo); // close account: hidden at once, deleted by a daily job within 30 days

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
