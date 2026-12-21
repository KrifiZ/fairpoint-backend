using FairPoint.Api.Common;
using FairPoint.Api.Data;
using System.Text.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Notifications;
using FairPoint.Api.Hubs;
using Hangfire;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Processing;

// Every pipeline step is a Hangfire job; the browser only watches progress on /hubs/progress.
// Upload and live recording share one path once the audio is on the server; text skips to Analyse.
public class ProcessingJobs(
    AppDbContext db,
    MediaService media,
    SpeechToTextClient stt,
    AnalysisService analysis,
    IHubContext<ProgressHub> progress,
    IBackgroundJobClient jobs,
    NotificationService notifications,
    IConfiguration config,
    ILogger<ProcessingJobs> log)
{
    const int Steps = 6;

    // Upload path, steps 3-5. Queue "stt" runs with 1 worker: a busy server means waiting, not crashing.
    [Queue("stt"), AutomaticRetry(Attempts = 1)]
    public async Task TranscribeUploadAsync(Guid argumentId, string sourcePath, CancellationToken ct)
    {
        var arg = await db.Arguments.FindAsync([argumentId], ct) ?? throw new InvalidOperationException("argument gone");
        await SetStatus(arg, ArgumentStatus.Transcribing, step: 2, ct);
        var wav = await media.ExtractAudioAsync(argumentId, sourcePath, ct);
        // TODO: transcribe + diarize, merge words with speakers by timestamp, save Transcript.
        _ = (wav, stt);
        jobs.Enqueue<ProcessingJobs>(j => j.AnalyseAsync(argumentId, CancellationToken.None));
    }

    // Live recording: each 30-second chunk is transcribed as it arrives.
    [Queue("stt")]
    public Task TranscribeChunkAsync(Guid argumentId, int seq, CancellationToken ct) =>
        throw new NotImplementedException();

    // On stop: join chunks, diarize once over the whole audio, match chunk text to speakers.
    [Queue("stt")]
    public Task FinishRecordingAsync(Guid argumentId, CancellationToken ct) =>
        throw new NotImplementedException();

    // Step 6 for all three sources, then step 7 cleanup. No Hangfire retry: each try is a paid Claude call and the SDK
    // already retries twice, so a failure goes straight to Failed and the user decides with the retry button.
    // A server shutdown cancels ct instead; that is not a failure, and Hangfire runs the job again after the restart.
    [AutomaticRetry(Attempts = 0)]
    public async Task AnalyseAsync(Guid argumentId, CancellationToken ct)
    {
        var arg = await db.Arguments.Include(a => a.Transcript).Include(a => a.Result).SingleOrDefaultAsync(a => a.Id == argumentId, ct);
        if (arg is null) return; // deleted while it waited in the queue
        try { await AnalyseAsync(arg, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Exception messages never carry transcript text: the prompt is not part of them.
            log.LogError(e, "Analysis failed for argument {ArgumentId}", argumentId);
            await FailAsync(arg, e is AnalysisRefusedException ? "We couldn't analyse this conversation." : "Something went wrong on our side.", ct);
        }
    }

    async Task AnalyseAsync(Argument arg, CancellationToken ct)
    {
        var argumentId = arg.Id;
        await SetStatus(arg, ArgumentStatus.Writing, step: 4, ct);

        var transcript = arg.Transcript!.Segments;

        // A retry after a failed verdict keeps the script it already paid for.
        if (arg.Result is null)
        {
            var script = await analysis.WriteScriptAsync(arg, transcript, ct);
            arg.Result = new Result
            {
                Script = JsonSerializer.SerializeToDocument(script.Script, JsonSerializerOptions.Web),
                Summary = JsonSerializer.SerializeToDocument(script.Summary, JsonSerializerOptions.Web),
            };
            AddUsage(arg.Result, script.Usage);
            await db.SaveChangesAsync(ct);
            // ponytail: lines go out together once the script is written; stream them one by one if the wait feels long.
            foreach (var line in script.Script)
                await progress.Clients.Group(ProgressHub.Group(argumentId)).SendAsync("ScriptLine", line, ct);
        }

        // Scored from the transcript, not the script.
        await SetStatus(arg, ArgumentStatus.Scoring, step: 5, ct);
        var verdict = await analysis.JudgeAsync(arg, transcript, ct);
        AddUsage(arg.Result, verdict.Usage);
        arg.Result.SafetyFlag = verdict.Safety.Flagged;
        // A flagged argument keeps no scores: the user sees support resources, and it can never be posted.
        arg.Result.Verdict = verdict.Safety.Flagged ? null
            : JsonSerializer.SerializeToDocument(new { verdict.Scores, verdict.Moments, verdict.WinRate }, JsonSerializerOptions.Web);

        media.DeleteAll(argumentId);
        arg.MediaDeletedAt = DateTimeOffset.UtcNow;
        arg.Status = verdict.Safety.Flagged ? ArgumentStatus.Flagged : ArgumentStatus.Done;
        AppMetrics.RecordFinished(arg.Source, verdict.Safety.Flagged ? "flagged" : "done", arg.Result.CostUsd);
        arg.DoneAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await progress.Clients.Group(ProgressHub.Group(argumentId)).SendAsync("Done", ct);

        var link = $"/arguments/{argumentId}";
        await notifications.NotifyAsync(arg.OwnerId, NotificationType.VerdictReady, "Your verdict is ready", Name(arg), link, ct);
        if (arg.EmailWhenDone) await EmailAsync(arg.OwnerId, "Your verdict is ready",
            $"""<p>FairPoint has finished reading your argument.</p><p><a href="{config["App:BaseUrl"]}{link}">See the verdict</a></p>""", ct);
    }

    // Written with ExecuteUpdate, so whatever the failed step left half-done in the change tracker is not saved with it.
    // The script stays if it was written, so a retry only pays for the verdict.
    async Task FailAsync(Argument arg, string reason, CancellationToken ct)
    {
        media.DeleteAll(arg.Id);
        var now = DateTimeOffset.UtcNow;
        await db.Arguments.Where(a => a.Id == arg.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Status, ArgumentStatus.Failed)
            .SetProperty(a => a.Error, reason)
            .SetProperty(a => a.MediaDeletedAt, now), ct);
        AppMetrics.RecordFinished(arg.Source, "failed");
        await progress.Clients.Group(ProgressHub.Group(arg.Id)).SendAsync("Failed", new { reason }, ct);

        var link = $"/arguments/{arg.Id}";
        await notifications.NotifyAsync(arg.OwnerId, NotificationType.ProcessingFailed, "We couldn't finish your argument", reason, link, ct);
        // Always emailed (unless verdict emails are off): they may have closed the tab expecting a verdict.
        await EmailAsync(arg.OwnerId, "We couldn't finish your argument",
            $"""<p>{reason}</p><p><a href="{config["App:BaseUrl"]}{link}">Try again</a></p>""", ct);
    }

    // Titles and names are the user's own words, never the transcript, so they can go in a notification.
    static string Name(Argument a) => a.Title ?? $"{a.SpeakerAName} vs {a.SpeakerBName}";

    // Never put transcript or script text in an email.
    async Task EmailAsync(Guid userId, string subject, string html, CancellationToken ct)
    {
        var wants = await db.NotificationSettings.Where(n => n.UserId == userId).Select(n => (bool?)n.VerdictReady).SingleOrDefaultAsync(ct) ?? true;
        var to = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).SingleAsync(ct);
        if (wants && to is not null) jobs.Enqueue<EmailSender>(e => e.SendAsync(to, subject, html));
    }

    static void AddUsage(Result r, AiUsage u)
    {
        r.Model = u.Model;
        r.TokensIn += u.Input;
        r.TokensOut += u.Output;
        r.CostUsd += u.CostUsd;
    }

    // Recurring: audio must not outlive processing, including on failure.
    public void CleanupStaleMedia() => media.DeleteOlderThan(TimeSpan.FromHours(24));

    async Task SetStatus(Argument arg, ArgumentStatus status, int step, CancellationToken ct)
    {
        arg.Status = status;
        await db.SaveChangesAsync(ct);
        await progress.Clients.Group(ProgressHub.Group(arg.Id))
            .SendAsync("StepChanged", new { step, of = Steps, percent = step * 100 / Steps }, ct);
    }
}
