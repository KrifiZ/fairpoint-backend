using System.Security.Claims;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Auth;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Plan = FairPoint.Api.Domain.Plan;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Billing;

public record RedirectUrl(string Url);

// Pro is a Stripe subscription. The browser is only ever sent to Stripe's own pages (Checkout to pay, the customer
// portal to cancel, change the card or see invoices); the plan itself changes only from webhooks.
public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/billing").WithTags("Billing").RequireAuthorization();

        g.MapPost("/checkout", async (ClaimsPrincipal p, AppDbContext db, IStripeClient stripe, IConfiguration cfg, CancellationToken ct) =>
        {
            var userId = p.UserId();
            var user = await db.Users.SingleAsync(u => u.Id == userId, ct);
            if (user.Plan == Plan.Pro) return Problem(409, "You're already Pro. Manage it from your account page.");

            // One Stripe customer per user, made on the first checkout and kept, so the portal shows every invoice.
            var sub = await db.Subscriptions.FindAsync([userId], ct);
            if (sub is null)
            {
                var customer = await new CustomerService(stripe).CreateAsync(new CustomerCreateOptions
                {
                    Email = user.Email, Metadata = new() { ["userId"] = userId.ToString() },
                }, cancellationToken: ct);
                db.Subscriptions.Add(sub = new Domain.Subscription { UserId = userId, StripeCustomerId = customer.Id, Status = "none" });
                await db.SaveChangesAsync(ct);
            }

            var session = await new Stripe.Checkout.SessionService(stripe).CreateAsync(new Stripe.Checkout.SessionCreateOptions
            {
                Mode = "subscription",
                Customer = sub.StripeCustomerId,
                ClientReferenceId = userId.ToString(),
                LineItems = [new() { Price = cfg["Stripe:PriceId"], Quantity = 1 }],
                SuccessUrl = $"{cfg["App:BaseUrl"]}/settings?pro=welcome",
                CancelUrl = $"{cfg["App:BaseUrl"]}/pricing",
            }, cancellationToken: ct);
            return Results.Ok(new RedirectUrl(session.Url));
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy).RequireRateLimiting("auth").Produces<RedirectUrl>();

        g.MapPost("/portal", async (ClaimsPrincipal p, AppDbContext db, IStripeClient stripe, IConfiguration cfg, CancellationToken ct) =>
        {
            var sub = await db.Subscriptions.FindAsync([p.UserId()], ct);
            if (sub is null) return Problem(404, "There's no subscription to manage yet.");
            var session = await new Stripe.BillingPortal.SessionService(stripe).CreateAsync(new Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = sub.StripeCustomerId,
                ReturnUrl = $"{cfg["App:BaseUrl"]}/settings",
            }, cancellationToken: ct);
            return Results.Ok(new RedirectUrl(session.Url));
        }).RequireRateLimiting("auth").Produces<RedirectUrl>();

        app.MapPost("/api/webhooks/stripe", (HttpRequest req, StripeWebhookHandler h, CancellationToken ct) => h.HandleAsync(req, ct))
            .WithTags("Billing");
    }
}
