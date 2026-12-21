using System.Diagnostics.Metrics;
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
        AiTokens.Add(usage.TokensIn, s, m, new("direction", "in"));
        AiTokens.Add(usage.TokensOut, s, m, new("direction", "out"));
        AiDuration.Record(took.TotalSeconds, s, new("stop_reason", stopReason ?? "none"));
    }

    public static readonly Counter<long> QuotaRejections =
        Meter.CreateCounter<long>("fairpoint.quota.rejections", description: "Arguments refused because the monthly quota was used up.");
}
