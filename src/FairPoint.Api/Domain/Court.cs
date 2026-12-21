using System.Text.Json;

namespace FairPoint.Api.Domain;

public enum CaseStatus { Open, Closed, Removed, Hidden }

public enum Side { A, B }

public class CourtCase
{
    public Guid Id { get; set; }
    public int CaseNo { get; set; }
    public Guid ArgumentId { get; set; }
    public Guid OwnerId { get; set; }
    public string Name { get; set; } = "";
    public string Topic { get; set; } = "";
    public int DurationDays { get; set; }
    public DateTimeOffset PartnerConsentAt { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset ClosesAt { get; set; }
    public CaseStatus Status { get; set; }
    public int VotesA { get; set; }
    public int VotesB { get; set; }
    public decimal? FinalAPct { get; set; }
    // Set while the owner shares the page with their partner; null when sharing is off.
    public string? ShareToken { get; set; }
    public bool DailySummary { get; set; }

    // Anonymised copy made once at posting, so later renames don't leak.
    public JsonDocument Script { get; set; } = null!;
    public JsonDocument Summary { get; set; } = null!;
    // Scores, win rate and the AI's key moments, with the quotes anonymised the same way.
    public JsonDocument Verdict { get; set; } = null!;
}

public class Vote
{
    public Guid CaseId { get; set; }
    public Guid UserId { get; set; }
    public Side Choice { get; set; }
    public string[] Reasons { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public class Report
{
    public Guid CaseId { get; set; }
    public Guid UserId { get; set; }
    public string Reason { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
