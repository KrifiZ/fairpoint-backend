using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Features.Auth;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Court;

public static class CourtEndpoints
{
    public static void MapCourtEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/court").WithTags("Court");

        // Docket is public. The split is never returned here: the API, not the UI, hides it until the caller votes.
        // ponytail: only sort=newest so far; trending / close / unvoted are TODO.
        g.MapGet("/cases", async (AppDbContext db, string? topic, int? cursor) =>
        {
            var q = db.CourtCases.Where(c => c.Status == CaseStatus.Open);
            if (topic is not null) q = q.Where(c => c.Topic == topic);
            if (cursor is not null) q = q.Where(c => c.CaseNo < cursor);
            var items = await q.OrderByDescending(c => c.CaseNo).Take(20)
                .Select(c => new { c.CaseNo, c.Name, c.Topic, c.OpenedAt, c.ClosesAt, Votes = c.VotesA + c.VotesB })
                .ToListAsync();
            return new { items, nextCursor = items.Count == 20 ? items[^1].CaseNo : (int?)null };
        });

        g.MapGet("/cases/{no:int}", Todo);                                  // anonymised script + summary, vote count
        g.MapGet("/shared/{token}", Todo);                                  // partner's read-only owner view

        var auth = g.MapGroup("").RequireAuthorization();
        auth.MapPost("/cases", Todo);                                       // post a verdict: name, topic, days, partner consent
        auth.MapPost("/cases/{no:int}/vote", Todo).RequireRateLimiting("vote").RequireAuthorization(AuthEndpoints.VerifiedPolicy); // A or B, final; returns the split
        auth.MapGet("/cases/{no:int}/result", Todo);                        // 403 until voted or closed
        auth.MapPost("/cases/{no:int}/report", Todo);                       // 3 reports hide the case
        auth.MapGet("/me/stats", Todo);
        auth.MapGet("/cases/{no:int}/owner", Todo);
        auth.MapPatch("/cases/{no:int}/owner", Todo);
        auth.MapDelete("/cases/{no:int}/owner", Todo);
    }
}
