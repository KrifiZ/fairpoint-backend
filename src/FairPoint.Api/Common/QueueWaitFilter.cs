using Hangfire.Server;

namespace FairPoint.Api.Common;

// Records how long each job waited for a worker. The "stt" queue has one worker, so this is where a busy server shows first.
public class QueueWaitFilter : IServerFilter
{
    public void OnPerforming(PerformingContext context) =>
        AppMetrics.QueueWait.Record((DateTime.UtcNow - context.BackgroundJob.CreatedAt).TotalSeconds,
            new KeyValuePair<string, object?>("job", context.BackgroundJob.Job.Method.Name));

    public void OnPerformed(PerformedContext context) { }
}
