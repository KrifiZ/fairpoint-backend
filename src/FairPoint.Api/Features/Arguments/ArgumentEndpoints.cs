using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Features.Auth;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public static class ArgumentEndpoints
{
    public static void MapArgumentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/arguments").WithTags("Arguments").RequireAuthorization();

        g.MapPost("/", Todo).RequireAuthorization(AuthEndpoints.VerifiedPolicy); // checks consent + quota, then queues the job
        g.MapPut("/{id:guid}/upload", Todo).RequireRateLimiting("upload"); // resumable, in parts
        g.MapPost("/{id:guid}/chunks/{seq:int}", Todo);             // one 30-second live chunk
        g.MapPost("/{id:guid}/stop", Todo);                         // end live recording, start final pass

        g.MapGet("/", async (ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            return await db.Arguments.Where(a => a.OwnerId == userId)
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new { a.Id, a.Title, Source = a.Source.ToString(), Status = a.Status.ToString(), a.CreatedAt, a.DoneAt })
                .ToListAsync();
        });

        g.MapGet("/{id:guid}", Todo);                               // status, script, summary, verdict
        g.MapPut("/{id:guid}/speakers", Todo);                      // rename people
        g.MapGet("/{id:guid}/script.pdf", Todo);                    // Pro
        g.MapGet("/{id:guid}/script.txt", Todo);                    // Pro
        g.MapDelete("/{id:guid}", Todo);                            // also deletes its court case
    }
}
