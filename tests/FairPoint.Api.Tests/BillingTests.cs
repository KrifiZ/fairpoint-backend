using System.Net;
using System.Net.Http.Json;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Billing;
using FairPoint.Api.Features.Me;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Tests;

[Collection("api")]
public class BillingTests(ApiFactory api)
{
    async Task<(HttpClient Client, string Email, Guid Id, string Customer)> CustomerAsync()
    {
        var (client, email) = await api.SignUpAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/billing/checkout", null)).StatusCode);
        var (id, customer) = await api.WithDbAsync(async db =>
        {
            var u = await db.Users.SingleAsync(x => x.Email == email);
            return (u.Id, (await db.Subscriptions.SingleAsync(s => s.UserId == u.Id)).StripeCustomerId);
        });
        return (client, email, id, customer);
    }

    Task<HttpResponseMessage> Send(HttpRequestMessage webhook) => api.CreateClient().SendAsync(webhook);
    Task<Plan> PlanAsync(Guid id) => api.WithDbAsync(db => db.Users.Where(u => u.Id == id).Select(u => u.Plan).SingleAsync());

    [Fact]
    public async Task CheckoutMakesOneStripeCustomerAndSendsTheUserToStripe()
    {
        var (unverified, _) = await api.SignUpAsync(verified: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await unverified.PostAsync("/api/billing/checkout", null)).StatusCode);

        var (client, _, id, customer) = await CustomerAsync();
        var second = await (await client.PostAsync("/api/billing/checkout", null)).Content.ReadFromJsonAsync<RedirectUrl>();
        Assert.Equal("https://checkout.stripe.test/cs_1", second!.Url);
        Assert.Equal(1, await api.WithDbAsync(db => db.Subscriptions.CountAsync(s => s.UserId == id))); // same customer again
        var checkout = api.Stripe.Requests.Last(r => r.Path == "/v1/checkout/sessions").Body;
        Assert.Contains("price_test", checkout);
        Assert.Contains($"client_reference_id={id}", checkout);
        Assert.Contains($"customer={customer}", checkout);
        Assert.Equal("https://billing.stripe.test/bps_1", (await (await client.PostAsync("/api/billing/portal", null)).Content.ReadFromJsonAsync<RedirectUrl>())!.Url);
    }

    [Fact]
    public async Task WebhooksTurnProOnKeepItUntilTheEndAndTurnItOff()
    {
        var (client, email, id, customer) = await CustomerAsync();
        var sub = $"sub_{Guid.NewGuid():N}";
        var periodEnd = DateTimeOffset.UtcNow.AddDays(30);
        api.Stripe.Subscriptions[sub] = (customer, "active", false, periodEnd);

        // Paid: Pro, 100 arguments, a notification and an email. The same event again changes nothing.
        var paid = FakeStripe.Event("checkout.session.completed", new { id = "cs_1", @object = "checkout.session", customer, subscription = sub, client_reference_id = id.ToString() }, id: $"evt_{sub}");
        Assert.Equal(HttpStatusCode.OK, (await Send(paid)).StatusCode);
        Assert.Equal(Plan.Pro, await PlanAsync(id));
        Assert.Equal(MeEndpoints.ProArgumentsPerMonth, (await client.GetFromJsonAsync<UsageResponse>("/api/me/usage"))!.Limit);
        await api.Emails.WaitForAsync(email, "You're Pro now");
        Assert.Equal(HttpStatusCode.OK, (await Send(FakeStripe.Event("checkout.session.completed", new { id = "cs_1", @object = "checkout.session", customer, subscription = sub }, id: $"evt_{sub}"))).StatusCode);
        Assert.Equal(1, await api.WithDbAsync(db => db.Notifications.CountAsync(n => n.UserId == id && n.Type == NotificationType.ProActive)));

        // Cancelled: Stripe keeps it active until the period ends, and so does Pro.
        api.Stripe.Subscriptions[sub] = (customer, "active", true, periodEnd);
        await Send(FakeStripe.Event("customer.subscription.updated", new { id = sub, @object = "subscription", customer, status = "active" }));
        Assert.Equal(Plan.Pro, await PlanAsync(id));
        Assert.True(await api.WithDbAsync(db => db.Subscriptions.Where(s => s.UserId == id).Select(s => s.CancelAtPeriodEnd).SingleAsync()));

        // A failed renewal warns; the period's end turns Pro off.
        await Send(FakeStripe.Event("invoice.payment_failed", new { id = "in_1", @object = "invoice", customer }));
        await api.Emails.WaitForAsync(email, "Your Pro payment didn't go through");
        api.Stripe.Subscriptions[sub] = (customer, "canceled", false, periodEnd);
        await Send(FakeStripe.Event("customer.subscription.deleted", new { id = sub, @object = "subscription", customer, status = "canceled" }));
        Assert.Equal(Plan.Free, await PlanAsync(id));
        Assert.Equal(MeEndpoints.FreeArgumentsPerMonth, (await client.GetFromJsonAsync<UsageResponse>("/api/me/usage"))!.Limit);
    }

    [Fact]
    public async Task AWebhookWithoutStripesSignatureIsRefused()
    {
        var (_, _, id, customer) = await CustomerAsync();
        var sub = $"sub_{Guid.NewGuid():N}";
        api.Stripe.Subscriptions[sub] = (customer, "active", false, DateTimeOffset.UtcNow.AddDays(30));
        var forged = FakeStripe.Event("checkout.session.completed", new { id = "cs_1", @object = "checkout.session", customer, subscription = sub }, secret: "whsec_guessed");
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(forged)).StatusCode);
        forged = FakeStripe.Event("checkout.session.completed", new { id = "cs_1", @object = "checkout.session", customer, subscription = sub });
        forged.Headers.Remove("Stripe-Signature");
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(forged)).StatusCode);
        Assert.Equal(Plan.Free, await PlanAsync(id));
    }
}
