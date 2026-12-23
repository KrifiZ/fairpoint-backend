using System.Security.Claims;
using System.Text.Json;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Me;
using FairPoint.Api.Features.Notifications;
using FairPoint.Api.Features.Processing;
using Hangfire;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public record CreateArgumentRequest(ArgumentSource? Source, string? Title, string? Language, bool Consent, bool EmailWhenDone, bool PostAfterVerdict,
    List<ChatMessage>? Messages = null); // text arguments only: the list from /parse-chat, with a sender on every message
public record ArgumentCreated(Guid Id, string Status);
public record SpeakersRequest(string? SpeakerAName, string? SpeakerBName);

// Script, summary and verdict are the JSON stored in results. Verdict is null until scored and for flagged
// arguments, which show support resources instead. Tokens and cost stay internal.
public record ArgumentDetails(
    Guid Id, string? Title, string Source, string Status, string Language, string SpeakerAName, string SpeakerBName,
    int? MessageCount, int? DurationSec, bool EmailWhenDone, bool PostAfterVerdict, string? Error,
    DateTimeOffset CreatedAt, DateTimeOffset? DoneAt, DateTimeOffset? MediaDeletedAt,
    JsonDocument? Script, JsonDocument? Summary, JsonDocument? Verdict, bool SafetyFlag,
    bool CanRetry, int? ExpectedSec, int? CourtCaseNo,
    int ChunksReceived, int ChunksDone); // live recordings: pieces in, and pieces already turned into text // ExpectedSec: how long the last finished arguments of this source took, while it is still working

public static class ArgumentEndpoints
{
    const int MaxTitleLength = 100;
    const int MaxNameLength = 100;
    public static readonly string[] Languages = ["auto", "en", "pl", "de", "es"];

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

        g.MapPost("/", async (CreateArgumentRequest req, ClaimsPrincipal p, AppDbContext db, IBackgroundJobClient jobs, NotificationService notifications,
            CancellationToken ct) =>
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
            // That was the last free one this month: say so now, not when the next one is refused. Always emailed.
            if (usage.Limit is { } limit && usage.Used + 1 == limit)
            {
                await notifications.NotifyAsync(userId, NotificationType.Quota, "That was your last free argument this month",
                    "They come back on the 1st.", "/pricing", ct);
                await notifications.EmailAsync(userId, null, EmailTemplates.QuotaReached(limit, notifications.Url("/pricing")), ct);
            }
            return Results.Created($"/api/arguments/{arg.Id}", new ArgumentCreated(arg.Id, arg.Status.ToString()));
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy).Produces<ArgumentCreated>(StatusCodes.Status201Created);
        g.MapUploadEndpoints();
        g.MapRecordingEndpoints();

        g.MapGet("/", async (ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            return await db.Arguments.Where(a => a.OwnerId == userId)
                .OrderByDescending(a => a.CreatedAt)
                // Names stand in for a title, which is optional.
                .Select(a => new { a.Id, a.Title, a.SpeakerAName, a.SpeakerBName, Source = a.Source.ToString(), Status = a.Status.ToString(), a.CreatedAt, a.DoneAt })
                .ToListAsync();
        });

        // Owner only. Someone else's argument answers 404, the same as one that doesn't exist.
        g.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var userId = p.UserId();
            if (await db.Arguments.Where(a => a.Id == id && a.OwnerId == userId)
                .Select(a => new ArgumentDetails(a.Id, a.Title, a.Source.ToString(), a.Status.ToString(), a.Language, a.SpeakerAName, a.SpeakerBName,
                    a.MessageCount, a.DurationSec, a.EmailWhenDone, a.PostAfterVerdict, a.Error, a.CreatedAt, a.DoneAt, a.MediaDeletedAt,
                    a.Result!.Script, a.Result.Summary, a.Result.Verdict, a.Result != null && a.Result.SafetyFlag,
                    a.Status == ArgumentStatus.Failed && a.Transcript != null, null,
                    db.CourtCases.Where(c => c.ArgumentId == a.Id && c.Status != CaseStatus.Removed).Select(c => (int?)c.CaseNo).FirstOrDefault(),
                    db.RecordingChunks.Count(c => c.ArgumentId == a.Id), db.RecordingChunks.Count(c => c.ArgumentId == a.Id && c.Status == "done")))
                .SingleOrDefaultAsync(ct) is not { } details) return Results.NotFound();
            if (details.Status is nameof(ArgumentStatus.Done) or nameof(ArgumentStatus.Failed) or nameof(ArgumentStatus.Flagged)) return Results.Ok(details);

            // ponytail: average of the last 20 finished, from the database; per-step averages from metrics if one total is too rough.
            var source = Enum.Parse<ArgumentSource>(details.Source);
            var took = await db.Arguments.IgnoreQueryFilters()
                .Where(a => a.Source == source && a.Status == ArgumentStatus.Done && a.DoneAt != null)
                .OrderByDescending(a => a.DoneAt).Take(20)
                .Select(a => new { a.CreatedAt, DoneAt = a.DoneAt!.Value }).ToListAsync(ct);
            return Results.Ok(details with { ExpectedSec = took.Count == 0 ? null : (int)took.Average(t => (t.DoneAt - t.CreatedAt).TotalSeconds) });
        }).Produces<ArgumentDetails>();

        // Only a failed argument whose transcript survived: audio is deleted on failure, so a failed transcription needs a new upload.
        // The script is kept if it was written, so a retry pays only for what failed.
        g.MapPost("/{id:guid}/retry", async (Guid id, ClaimsPrincipal p, AppDbContext db, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            var userId = p.UserId();
            var mine = db.Arguments.Where(a => a.Id == id && a.OwnerId == userId);
            // The status check is in the update, so two clicks can't queue two paid runs.
            var queued = await mine.Where(a => a.Status == ArgumentStatus.Failed && a.Transcript != null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ArgumentStatus.Queued).SetProperty(a => a.Error, (string?)null), ct);
            if (queued == 1)
            {
                jobs.Enqueue<ProcessingJobs>(j => j.AnalyseAsync(id, CancellationToken.None));
                return Results.Accepted($"/api/arguments/{id}");
            }
            return await mine.Select(a => new { a.Status }).SingleOrDefaultAsync(ct) switch
            {
                null => Results.NotFound(),
                { Status: ArgumentStatus.Failed } => Problem(409, "The recording was deleted after the failure. Upload it again as a new argument."),
                _ => Problem(409, "Only an argument that failed can be tried again."),
            };
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy);

        // The court keeps its own anonymised copy, so a rename never reaches a public case.
        g.MapPut("/{id:guid}/speakers", async (Guid id, SpeakersRequest req, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var (a, b) = (req.SpeakerAName?.Trim() ?? "", req.SpeakerBName?.Trim() ?? "");
            if (a.Length is 0 or > MaxNameLength || b.Length is 0 or > MaxNameLength)
                return Problem(400, $"Give each person a name, up to {MaxNameLength} characters.");
            var userId = p.UserId();
            var updated = await db.Arguments.Where(x => x.Id == id && x.OwnerId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SpeakerAName, a).SetProperty(x => x.SpeakerBName, b), ct);
            return updated == 0 ? Results.NotFound() : Results.NoContent();
        });

        g.MapGet("/{id:guid}/script.pdf", Todo);                    // Pro
        g.MapGet("/{id:guid}/script.txt", Todo);                    // Pro
        // Removes everything the couple said or got back, including the court case and its votes, at once.
        g.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal p, AppDbContext db, MediaService media, CancellationToken ct) =>
        {
            var userId = p.UserId();
            if (!await db.Arguments.AnyAsync(a => a.Id == id && a.OwnerId == userId, ct)) return Results.NotFound();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var cases = db.CourtCases.Where(c => c.ArgumentId == id).Select(c => c.Id);
            await db.Votes.Where(v => cases.Contains(v.CaseId)).ExecuteDeleteAsync(ct);
            await db.Reports.Where(r => cases.Contains(r.CaseId)).ExecuteDeleteAsync(ct);
            await db.CourtCases.Where(c => c.ArgumentId == id).ExecuteDeleteAsync(ct);
            await db.Results.Where(r => r.ArgumentId == id).ExecuteDeleteAsync(ct);
            await db.Transcripts.Where(t => t.ArgumentId == id).ExecuteDeleteAsync(ct);
            await db.RecordingChunks.Where(c => c.ArgumentId == id).ExecuteDeleteAsync(ct);
            await db.Arguments.Where(a => a.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.DeletedAt, DateTimeOffset.UtcNow)
                .SetProperty(a => a.Title, (string?)null).SetProperty(a => a.Error, (string?)null)
                .SetProperty(a => a.SpeakerAName, "").SetProperty(a => a.SpeakerBName, ""), ct);
            await tx.CommitAsync(ct);

            media.DeleteAll(id);
            return Results.NoContent();
        });
    }
}
