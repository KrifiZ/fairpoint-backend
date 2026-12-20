using System.Diagnostics.Metrics;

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

    public static readonly Counter<long> QuotaRejections =
        Meter.CreateCounter<long>("fairpoint.quota.rejections", description: "Arguments refused because the monthly quota was used up.");
}
