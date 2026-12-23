using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Processing;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

public record UploadProgress(long Received);

// Resumable upload of a recording, in parts: PUT with Content-Range: bytes {from}-{to}/{total}.
// Each part must start where the file on disk ends; after a dropped connection the client asks GET for that point.
// Hand-rolled instead of tus: the client is ours, and this is all of the protocol it needs.
public static class UploadEndpoints
{
    const string PartName = "upload.part";

    public static void MapUploadEndpoints(this RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/upload", async (Guid id, ClaimsPrincipal p, AppDbContext db, MediaService media, CancellationToken ct) =>
            await Uploading(db, id, p.UserId(), ct) is null ? Results.NotFound() : Results.Ok(new UploadProgress(Received(media, id))));

        g.MapPut("/{id:guid}/upload", async (Guid id, HttpRequest req, ClaimsPrincipal p, AppDbContext db, MediaService media,
            IBackgroundJobClient jobs, IConfiguration config, CancellationToken ct) =>
        {
            var arg = await Uploading(db, id, p.UserId(), ct);
            if (arg is null) return Results.NotFound();
            if (!ContentRangeHeaderValue.TryParse(req.Headers.ContentRange, out var range) || range is not { From: { } from, To: { } to, Length: { } total } || to < from || to >= total)
                return Problem(400, "Send each part with a Content-Range header: bytes {from}-{to}/{total}.");
            var maxMb = config.GetValue("Upload:MaxMegabytes", 500);
            if (total > maxMb * 1024L * 1024) return Problem(413, $"Recordings can be up to {maxMb} MB.");

            var path = media.PathFor(id, PartName);
            long received;
            try
            {
                // No sharing: a second request for the same upload fails here instead of writing into the middle.
                await using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
                if (file.Length != from) return Results.Conflict(new UploadProgress(file.Length));
                var size = to - from + 1;
                var buffer = new byte[81920];
                long written = 0;
                int n;
                while (written < size && (n = await req.Body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - written)), ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    written += n;
                }
                if (written != size)
                {
                    file.SetLength(from); // a part arrives whole or not at all
                    return Problem(400, "The part was shorter than its Content-Range.");
                }
                received = file.Length;
            }
            catch (IOException) { return Results.Conflict(new UploadProgress(Received(media, id))); }

            if (received < total) return Results.Ok(new UploadProgress(received));

            // Checked by content, not by name: whatever the extension says, ffmpeg gets only these.
            if (!LooksLikeMedia(path))
            {
                media.DeleteAll(id);
                return Problem(415, "Upload an MP3, M4A, WAV, MP4 or MOV file.");
            }
            var queued = await db.Arguments.Where(a => a.Id == id && a.Status == ArgumentStatus.Uploading)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ArgumentStatus.Queued), ct);
            if (queued == 1) jobs.Enqueue<ProcessingJobs>(j => j.TranscribeUploadAsync(id, path, CancellationToken.None));
            return Results.Accepted($"/api/arguments/{id}", new UploadProgress(received));
        }).RequireRateLimiting("upload").DisableAntiforgery();
    }

    // Owner only, and only while it waits for its file. Anything else answers 404.
    static Task<Argument?> Uploading(AppDbContext db, Guid id, Guid userId, CancellationToken ct) =>
        db.Arguments.SingleOrDefaultAsync(a => a.Id == id && a.OwnerId == userId && a.Status == ArgumentStatus.Uploading
            && a.Source == ArgumentSource.Upload, ct);

    static long Received(MediaService media, Guid id) => File.Exists(media.PathFor(id, PartName)) ? new FileInfo(media.PathFor(id, PartName)).Length : 0;

    // WAV (RIFF....WAVE), MP3 (ID3 tag or an MPEG frame sync), the ISO media family (MP4, M4A, MOV), and what browsers
    // record into: WebM (an EBML header) from Chrome and Firefox, Ogg, and MP4 from Safari.
    public static bool LooksLikeMedia(string path)
    {
        var h = new byte[12];
        using (var f = File.OpenRead(path)) if (f.Read(h) < 12) return false;
        string At(int i, int n) => Encoding.ASCII.GetString(h, i, n);
        return (At(0, 4) == "RIFF" && At(8, 4) == "WAVE")
            || At(0, 3) == "ID3" || (h[0] == 0xFF && (h[1] & 0xE0) == 0xE0)
            || At(4, 4) is "ftyp" or "moov" or "mdat" or "wide" or "free"
            || (h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3) || At(0, 4) == "OggS";
    }
}
