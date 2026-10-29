using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Billing;

public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/billing").WithTags("Billing").RequireAuthorization();
        g.MapPost("/checkout", Todo); // Stripe Checkout for Pro
        g.MapPost("/portal", Todo);   // Stripe customer portal: manage, cancel, receipts

        app.MapPost("/api/webhooks/stripe", (HttpRequest req, StripeWebhookHandler h, CancellationToken ct) => h.HandleAsync(req, ct))
            .WithTags("Billing");
    }
}
