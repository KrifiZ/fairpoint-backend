using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Me;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public record CreateArgumentRequest(ArgumentSource? Source, string? Title, string? Language, bool Consent, bool EmailWhenDone, bool PostAfterVerdict);
public record ArgumentCreated(Guid Id, string Status);

public static class ArgumentEndpoints
{
    const int MaxTitleLength = 100;
    static readonly string[] Languages = ["auto", "en", "pl", "de", "es"];

    public static void MapArgumentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/arguments").WithTags("Arguments").RequireAuthorization();

        // TODO #13: take the chat text here and queue the analysis; until then a text argument stays Queued.
        g.MapPost("/", async (CreateArgumentRequest req, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            if (req.Source is not { } source) return Problem(400, "Choose how to add the argument: record, upload or text.");
            if (!req.Consent) return Problem(400, "Confirm that you both agree to this.");
            var title = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title.Trim();
            if (title?.Length > MaxTitleLength) return Problem(400, $"Keep the title under {MaxTitleLength} characters.");
            var language = req.Language ?? "auto";
            if (!Languages.Contains(language)) return Problem(400, "Choose one of the listed languages, or auto-detect.");

            // Locks the user's row until commit, so parallel requests are counted one after another and can't slip past the quota.
            var userId = p.UserId();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "AspNetUsers" WHERE id = {userId} FOR UPDATE""", ct);

            var usage = await MeEndpoints.UsageAsync(db, userId, ct);
            if (usage.Used >= usage.Limit)
            {
                AppMetrics.QuotaRejections.Add(1);
                return Problem(402, $"You've used all {usage.Limit} free arguments this month. Go Pro, or come back on the 1st.");
            }

            var now = DateTimeOffset.UtcNow;
            var arg = new Argument
            {
                OwnerId = userId, Source = source, Title = title, Language = language, ConsentAt = now, CreatedAt = now,
                Status = source == ArgumentSource.Text ? ArgumentStatus.Queued : ArgumentStatus.Uploading,
                EmailWhenDone = req.EmailWhenDone, PostAfterVerdict = req.PostAfterVerdict,
            };
            db.Arguments.Add(arg);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            AppMetrics.ArgumentsCreated.Add(1, new("source", source.ToString()), new("plan", usage.Plan));
            return Results.Created($"/api/arguments/{arg.Id}", new ArgumentCreated(arg.Id, arg.Status.ToString()));
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy).Produces<ArgumentCreated>(StatusCodes.Status201Created);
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
