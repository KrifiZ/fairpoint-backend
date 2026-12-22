using System.Security.Claims;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Processing;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public record ChunkReceived(int Received);
public record StopRequest(int Chunks);
public record MissingChunks(int[] Missing);

// Live recording. The browser records the microphone in pieces of about 30 seconds, each a complete audio file
// (it restarts the recorder for every piece, because only the first piece of one long recording has the file's header),
// and sends them numbered from 0. Stop says how many there were; the final pass runs once all of them are in.
public static class RecordingEndpoints
{
    const int MaxChunkBytes = 20 * 1024 * 1024; // 30 seconds of browser Opus is well under 1 MB
    const int MaxChunks = 240;                  // 60 minutes at 30 seconds, with room for short pieces around pauses

    public static void MapRecordingEndpoints(this RouteGroupBuilder g)
    {
        // Sending a piece twice is fine: the second copy is ignored, so the browser can retry without worrying.
        g.MapPost("/{id:guid}/chunks/{seq:int}", async (Guid id, int seq, HttpRequest req, ClaimsPrincipal p, AppDbContext db,
            MediaService media, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            if (await Recording(db, id, p.UserId(), ct) is null) return Results.NotFound();
            if (seq is < 0 or >= MaxChunks) return Problem(400, "Recordings can be up to 60 minutes long.");
            if (await db.RecordingChunks.AnyAsync(c => c.ArgumentId == id && c.Seq == seq, ct))
                return Results.Ok(new ChunkReceived(await Count(db, id, ct)));

            var part = media.PathFor(id, $"chunk-{seq:D4}.part");
            await using (var file = File.Create(part))
            {
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
                {
                    if ((total += n) > MaxChunkBytes) { file.Close(); File.Delete(part); return Problem(413, "That piece of the recording is too big."); }
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            if (!UploadEndpoints.LooksLikeMedia(part))
            {
                File.Delete(part);
                return Problem(415, "That piece isn't audio this browser can record.");
            }
            File.Move(part, media.PathFor(id, ProcessingJobs.ChunkFile(seq)), overwrite: true);

            db.RecordingChunks.Add(new RecordingChunk { ArgumentId = id, Seq = seq, ReceivedAt = DateTimeOffset.UtcNow, Status = "queued" });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Ok(new ChunkReceived(await Count(db, id, ct))); } // the same piece, twice at once
            jobs.Enqueue<ProcessingJobs>(j => j.TranscribeChunkAsync(id, seq, CancellationToken.None));
            return Results.Accepted($"/api/arguments/{id}", new ChunkReceived(await Count(db, id, ct)));
        }).RequireRateLimiting("upload").DisableAntiforgery().Produces<ChunkReceived>();

        // Stop: the browser says how many pieces it sent. Any not here yet come back as missing, to be sent again.
        g.MapPost("/{id:guid}/stop", async (Guid id, StopRequest req, ClaimsPrincipal p, AppDbContext db, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            if (await Recording(db, id, p.UserId(), ct) is null) return Results.NotFound();
            if (req.Chunks is < 1 or > MaxChunks) return Problem(400, "Nothing was recorded.");
            var have = await db.RecordingChunks.Where(c => c.ArgumentId == id).Select(c => c.Seq).ToListAsync(ct);
            var missing = Enumerable.Range(0, req.Chunks).Except(have).ToArray();
            if (missing.Length > 0) return Results.Conflict(new MissingChunks(missing));

            var queued = await db.Arguments.Where(a => a.Id == id && a.Status == ArgumentStatus.Uploading)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ArgumentStatus.Queued), ct);
            if (queued == 1) jobs.Enqueue<ProcessingJobs>(j => j.FinishRecordingAsync(id, CancellationToken.None));
            return Results.Accepted($"/api/arguments/{id}");
        });
    }

    // Owner only, a recording, still being recorded. Anything else answers 404.
    static Task<Argument?> Recording(AppDbContext db, Guid id, Guid userId, CancellationToken ct) =>
        db.Arguments.SingleOrDefaultAsync(a => a.Id == id && a.OwnerId == userId && a.Source == ArgumentSource.Record
            && a.Status == ArgumentStatus.Uploading, ct);

    static Task<int> Count(AppDbContext db, Guid id, CancellationToken ct) => db.RecordingChunks.CountAsync(c => c.ArgumentId == id, ct);
}
