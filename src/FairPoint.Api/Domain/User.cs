using Microsoft.AspNetCore.Identity;

namespace FairPoint.Api.Domain;

public enum Plan { Free, Pro }

// Extends Identity's user; logins, password hash and security stamp live in Identity's own tables.
public class User : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = "";
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    public DateTimeOffset AgeConfirmedAt { get; set; }
    public DateTimeOffset TermsAcceptedAt { get; set; }
    public string TermsVersion { get; set; } = "";
    public bool ProductUpdatesOptIn { get; set; }
    public Plan Plan { get; set; } = Plan.Free;
    public DateTimeOffset? ClosingAt { get; set; }
}

public enum CodePurpose { VerifyEmail, LoginLink }

public class OneTimeCode
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public CodePurpose Purpose { get; set; }
    public string CodeHash { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public int Attempts { get; set; }
}

public class Subscription
{
    public Guid UserId { get; set; }
    public string StripeCustomerId { get; set; } = "";
    public string? StripeSubscriptionId { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset? CurrentPeriodEnd { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
}

// Stripe event ids already handled, so each webhook is processed once.
public class ProcessedStripeEvent
{
    public string Id { get; set; } = "";
    public DateTimeOffset ProcessedAt { get; set; }
}
