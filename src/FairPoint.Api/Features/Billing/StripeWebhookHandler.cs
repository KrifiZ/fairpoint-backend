using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Stripe;

namespace FairPoint.Api.Features.Billing;

// Webhooks are the only thing that changes a user's plan. Signature checked, each event id processed once.
public class StripeWebhookHandler(AppDbContext db, IConfiguration config, ILogger<StripeWebhookHandler> log)
{
    public async Task<IResult> HandleAsync(HttpRequest request, CancellationToken ct)
    {
        var json = await new StreamReader(request.Body).ReadToEndAsync(ct);
        Event evt;
        try
        {
            evt = EventUtility.ConstructEvent(json, request.Headers["Stripe-Signature"], config["Stripe:WebhookSecret"]);
        }
        catch (StripeException)
        {
            return Results.BadRequest();
        }

        if (await db.ProcessedStripeEvents.FindAsync([evt.Id], ct) is not null) return Results.Ok();

        switch (evt.Type)
        {
            case EventTypes.CheckoutSessionCompleted:
            case EventTypes.CustomerSubscriptionUpdated:
            case EventTypes.CustomerSubscriptionDeleted:
            case EventTypes.InvoicePaymentFailed:
                // TODO: update Subscription + User.Plan, send "You're Pro" / payment-failed notification.
                log.LogInformation("Stripe event {Type} {Id} received", evt.Type, evt.Id);
                break;
        }

        db.ProcessedStripeEvents.Add(new ProcessedStripeEvent { Id = evt.Id, ProcessedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }
}
