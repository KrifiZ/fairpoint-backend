using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Notifications;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Plan = FairPoint.Api.Domain.Plan;

namespace FairPoint.Api.Features.Billing;

// Webhooks are the only thing that changes a user's plan. Signature checked, each event id processed once.
// The subscription is fetched fresh from Stripe rather than read from the event: events can arrive out of order,
// and their shape follows the account's API version, which needn't match this library's.
public class StripeWebhookHandler(AppDbContext db, IStripeClient stripe, NotificationService notifications,
    IConfiguration config, ILogger<StripeWebhookHandler> log)
{
    // Statuses that keep Pro. past_due: Stripe is still retrying the card. A cancelled subscription stays active
    // until the end of the paid period, so Pro lasts until then without anything special here.
    static readonly string[] ProStatuses = ["active", "trialing", "past_due"];

    public async Task<IResult> HandleAsync(HttpRequest request, CancellationToken ct)
    {
        // The path is open to the internet: no signature (or no secret configured) is a 400, not Stripe.net's null crash.
        var signature = request.Headers["Stripe-Signature"].ToString();
        var secret = config["Stripe:WebhookSecret"];
        if (signature.Length == 0 || string.IsNullOrEmpty(secret)) return Results.BadRequest();
        var json = await new StreamReader(request.Body).ReadToEndAsync(ct);
        Event evt;
        try
        {
            evt = EventUtility.ConstructEvent(json, signature, secret, throwOnApiVersionMismatch: false);
        }
        catch (StripeException)
        {
            return Results.BadRequest();
        }

        if (await db.ProcessedStripeEvents.FindAsync([evt.Id], ct) is not null) return Results.Ok();

        switch (evt.Data.Object)
        {
            case Stripe.Checkout.Session { SubscriptionId: { } subId } s when evt.Type == EventTypes.CheckoutSessionCompleted:
                await ApplyAsync(subId, s.CustomerId, ct);
                break;
            case Stripe.Subscription s when evt.Type is EventTypes.CustomerSubscriptionCreated or EventTypes.CustomerSubscriptionUpdated
                or EventTypes.CustomerSubscriptionDeleted:
                await ApplyAsync(s.Id, s.CustomerId, ct);
                break;
            case Invoice i when evt.Type == EventTypes.InvoicePaymentFailed:
                await PaymentFailedAsync(i.CustomerId, ct);
                break;
        }

        db.ProcessedStripeEvents.Add(new ProcessedStripeEvent { Id = evt.Id, ProcessedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }

    async Task ApplyAsync(string subscriptionId, string customerId, CancellationToken ct)
    {
        var row = await db.Subscriptions.SingleOrDefaultAsync(s => s.StripeCustomerId == customerId, ct);
        if (row is null)
        {
            log.LogWarning("Stripe subscription {SubscriptionId} for an unknown customer {CustomerId}", subscriptionId, customerId);
            return;
        }
        var sub = await new SubscriptionService(stripe).GetAsync(subscriptionId, cancellationToken: ct);
        var user = await db.Users.SingleAsync(u => u.Id == row.UserId, ct);

        row.StripeSubscriptionId = sub.Id;
        row.Status = sub.Status;
        row.CurrentPeriodEnd = sub.Items.Data.Select(i => (DateTimeOffset?)i.CurrentPeriodEnd).Max();
        row.CancelAtPeriodEnd = sub.CancelAtPeriodEnd || sub.CancelAt is not null;

        var wasPro = user.Plan == Plan.Pro;
        user.Plan = ProStatuses.Contains(sub.Status) ? Plan.Pro : Plan.Free;
        await db.SaveChangesAsync(ct);

        if (!wasPro && user.Plan == Plan.Pro)
        {
            var renews = row.CurrentPeriodEnd?.ToString("d MMMM yyyy") ?? "next month";
            await notifications.NotifyAsync(user.Id, NotificationType.ProActive, "You're Pro now", $"Payment received. Renews on {renews}.", "/settings", ct);
            await notifications.EmailAsync(user.Id, null, EmailTemplates.ProActive(renews, notifications.Url("/settings")), ct);
        }
    }

    async Task PaymentFailedAsync(string customerId, CancellationToken ct)
    {
        var row = await db.Subscriptions.SingleOrDefaultAsync(s => s.StripeCustomerId == customerId, ct);
        if (row is null) return;
        await notifications.NotifyAsync(row.UserId, NotificationType.ProActive, "Your Pro payment didn't go through",
            "Stripe will try again. Check your card to keep Pro.", "/settings", ct);
        await notifications.EmailAsync(row.UserId, null, EmailTemplates.PaymentFailed(notifications.Url("/settings")), ct);
    }
}
