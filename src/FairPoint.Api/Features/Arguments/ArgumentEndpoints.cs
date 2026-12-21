using System.Security.Claims;
using System.Text.Json;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Me;
using FairPoint.Api.Features.Processing;
using Hangfire;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public record CreateArgumentRequest(ArgumentSource? Source, string? Title, string? Language, bool Consent, bool EmailWhenDone, bool PostAfterVerdict,
    List<ChatMessage>? Messages = null); // text arguments only: the list from /parse-chat, with a sender on every message
public record ArgumentCreated(Guid Id, string Status);

public static class ArgumentEndpoints
{
    const int MaxTitleLength = 100;
    static readonly string[] Languages = ["auto", "en", "pl", "de", "es"];

    public static void MapArgumentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/arguments").WithTags("Arguments").RequireAuthorization();

        // Reads a chat export or pasted text and returns its messages for the user to check. Saves nothing.
        // No antiforgery token needed: the session cookie is SameSite=Lax and this changes nothing.
        // ponytail: files stop at Kestrel's 30 MB default, enough for an export without media.
        g.MapPost("/parse-chat", async (IFormFile? file, [FromForm] string? text, CancellationToken ct) =>
        {
            try
            {
                var chat = ChatParser.Parse(file is null ? text ?? "" : await ChatParser.ReadFileAsync(file, ct));
                AppMetrics.ChatsParsed.Add(1, new KeyValuePair<string, object?>("result", chat.Format));
                return Results.Ok(chat);
            }
            catch (ChatException e)
            {
                AppMetrics.ChatsParsed.Add(1, new KeyValuePair<string, object?>("result", "rejected"));
                return Problem(400, e.Message);
            }
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy).RequireRateLimiting("upload").DisableAntiforgery().Produces<ParsedChat>();

        g.MapPost("/", async (CreateArgumentRequest req, ClaimsPrincipal p, AppDbContext db, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            if (req.Source is not { } source) return Problem(400, "Choose how to add the argument: record, upload or text.");
            if (!req.Consent) return Problem(400, "Confirm that you both agree to this.");
            var title = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title.Trim();
            if (title?.Length > MaxTitleLength) return Problem(400, $"Keep the title under {MaxTitleLength} characters.");
            var language = req.Language ?? "auto";
            if (!Languages.Contains(language)) return Problem(400, "Choose one of the listed languages, or auto-detect.");

            var messages = source == ArgumentSource.Text ? req.Messages ?? [] : null;
            if (messages is not null)
                try { ChatParser.Check(messages); }
                catch (ChatException e) { return Problem(400, e.Message); }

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
            if (messages is not null)
            {
                var senders = ChatParser.Senders(messages);
                (arg.SpeakerAName, arg.SpeakerBName, arg.MessageCount) = (senders[0], senders[1], messages.Count);
                arg.Transcript = new Transcript
                {
                    Segments = JsonSerializer.SerializeToDocument(
                        messages.Select(m => new { speaker = m.Sender == senders[0] ? "A" : "B", text = m.Text, at = m.At })),
                };
            }
            db.Arguments.Add(arg);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            // Text has nothing to transcribe, so it goes straight to the analysis.
            if (messages is not null) jobs.Enqueue<ProcessingJobs>(j => j.AnalyseAsync(arg.Id, CancellationToken.None));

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
