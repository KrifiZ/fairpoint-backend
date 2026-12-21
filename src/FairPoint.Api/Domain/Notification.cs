namespace FairPoint.Api.Domain;

public enum NotificationType { VerdictReady, CourtVotes, CaseClosed, ProActive, EmailVerified, Quota, ProcessingFailed }

public class Notification
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public NotificationType Type { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Link { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

// Email switches; account and payment emails ignore them.
public class NotificationSettings
{
    public Guid UserId { get; set; }
    public bool VerdictReady { get; set; } = true;
    public bool CourtVotes { get; set; } = true;
    public bool DailySummary { get; set; } = true;
    public bool ProductNews { get; set; }
}
