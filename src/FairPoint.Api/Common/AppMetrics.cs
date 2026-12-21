using System.Diagnostics.Metrics;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Processing;

namespace FairPoint.Api.Common;

// Custom metrics, scraped from /metrics next to the built-in HTTP and runtime ones.
// Tags must have few possible values (source, plan): every combination is its own time series. Never a user id, title or text.
public static class AppMetrics
{
    public const string MeterName = "FairPoint";
    static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> ArgumentsCreated =
        Meter.CreateCounter<long>("fairpoint.arguments.created", description: "Arguments created, by source and plan.");

    // A jump in "rejected" or "lines" usually means WhatsApp or Messenger changed its export format.
    public static readonly Counter<long> ChatsParsed =
        Meter.CreateCounter<long>("fairpoint.chats.parsed", description: "Chats read, by detected format, or rejected.");

    // Claude calls, by step ("script", "verdict"). Cost is our estimate from the token counts.
    static readonly Counter<double> AiCost = Meter.CreateCounter<double>("fairpoint.ai.cost", "USD", "Estimated Claude spend.");
    static readonly Counter<long> AiTokens = Meter.CreateCounter<long>("fairpoint.ai.tokens", description: "Claude tokens, by direction (in or out).");
    static readonly Histogram<double> AiDuration = Meter.CreateHistogram<double>("fairpoint.ai.duration", "s", "How long one Claude call took.");

    public static void RecordAi(string step, AiUsage usage, string? stopReason, TimeSpan took)
    {
        KeyValuePair<string, object?> s = new("step", step), m = new("model", usage.Model);
        AiCost.Add((double)usage.CostUsd, s, m);
        AiTokens.Add(usage.Input, s, m, new("direction", "in"));
        AiTokens.Add(usage.Output, s, m, new("direction", "out"));
        AiDuration.Record(took.TotalSeconds, s, new("stop_reason", stopReason ?? "none"));
    }

    // How long a job sat in the Hangfire queue before a worker took it, by job (method name).
    public static readonly Histogram<double> QueueWait = Meter.CreateHistogram<double>("fairpoint.queue.wait", "s",
        "Time from enqueue to start.", advice: new() { HistogramBucketBoundaries = [1, 5, 15, 30, 60, 120, 300, 600, 1800, 3600] });

    // Every argument ends once: done, flagged or failed. The failure rate alert divides these.
    static readonly Counter<long> ArgumentsFinished =
        Meter.CreateCounter<long>("fairpoint.arguments.finished", description: "Arguments that finished processing, by source and outcome.");
    static readonly Histogram<double> ArgumentCost = Meter.CreateHistogram<double>("fairpoint.argument.cost", "USD",
        "Claude spend for one argument, retries included.", advice: new() { HistogramBucketBoundaries = [0.005, 0.01, 0.02, 0.04, 0.06, 0.1, 0.2, 0.5] });

    public static void RecordFinished(ArgumentSource source, string outcome, decimal? costUsd = null)
    {
        KeyValuePair<string, object?> s = new("source", source.ToString());
        ArgumentsFinished.Add(1, s, new("outcome", outcome));
        if (costUsd is { } cost) ArgumentCost.Record((double)cost, s);
    }

    public static readonly Counter<long> SignUps =
        Meter.CreateCounter<long>("fairpoint.signups", description: "New accounts, by method (password or google).");

    // Speech-to-text on our own CPU, by step ("transcribe", "diarize"). The real-time factor decides how many
    // recordings one server keeps up with: above 1, an hour of audio takes more than an hour.
    static readonly Histogram<double> SttDuration = Meter.CreateHistogram<double>("fairpoint.stt.duration", "s", "How long one speech-to-text step took.");
    static readonly Histogram<double> SttRealtime = Meter.CreateHistogram<double>("fairpoint.stt.realtime_factor",
        description: "Processing time divided by audio length.", advice: new() { HistogramBucketBoundaries = [0.1, 0.2, 0.3, 0.5, 0.75, 1, 1.5, 2, 3] });

    public static void RecordStt(string step, TimeSpan took, double audioSeconds)
    {
        KeyValuePair<string, object?> s = new("step", step);
        SttDuration.Record(took.TotalSeconds, s);
        if (audioSeconds > 0) SttRealtime.Record(took.TotalSeconds / audioSeconds, s);
    }

    public static readonly Counter<long> QuotaRejections =
        Meter.CreateCounter<long>("fairpoint.quota.rejections", description: "Arguments refused because the monthly quota was used up.");
}
