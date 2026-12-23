using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FairPoint.Api.Tests;

// Stands in for the Stripe API, so tests never reach Stripe. Subscriptions are whatever a test puts in Subscriptions.
public class FakeStripe : HttpMessageHandler
{
    public const string WebhookSecret = "whsec_test";
    public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();
    public ConcurrentDictionary<string, (string Customer, string Status, bool CancelAtPeriodEnd, DateTimeOffset PeriodEnd)> Subscriptions { get; } = new();
    int _customers;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : Uri.UnescapeDataString(await request.Content.ReadAsStringAsync(ct));
        Requests.Enqueue((path, body));
        object reply = path switch
        {
            "/v1/customers" => new { id = $"cus_{Interlocked.Increment(ref _customers)}_{Guid.NewGuid():N}", @object = "customer" },
            "/v1/checkout/sessions" => new { id = "cs_1", @object = "checkout.session", url = "https://checkout.stripe.test/cs_1" },
            "/v1/billing_portal/sessions" => new { id = "bps_1", @object = "billing_portal.session", url = "https://billing.stripe.test/bps_1" },
            _ when path.StartsWith("/v1/subscriptions/") && Subscriptions.TryGetValue(path[18..], out var s) => new
            {
                id = path[18..], @object = "subscription", customer = s.Customer, status = s.Status,
                cancel_at_period_end = s.CancelAtPeriodEnd, cancel_at = (long?)null,
                items = new { @object = "list", data = new[] { new { id = "si_1", @object = "subscription_item", current_period_end = s.PeriodEnd.ToUnixTimeSeconds() } } },
            },
            _ => new { error = new { message = $"no fake for {path}" } },
        };
        return new(reply.GetType().GetProperty("error") is null ? HttpStatusCode.OK : HttpStatusCode.NotFound)
        {
            Content = new StringContent(JsonSerializer.Serialize(reply), Encoding.UTF8, "application/json"),
        };
    }

    // A webhook as Stripe signs it: header "t=<time>,v1=<HMAC-SHA256 of "<time>.<body>" with the endpoint secret>".
    public static HttpRequestMessage Event(string type, object dataObject, string? id = null, string secret = WebhookSecret)
    {
        var body = JsonSerializer.Serialize(new
        {
            id = id ?? $"evt_{Guid.NewGuid():N}", @object = "event", type, api_version = "2020-08-27", livemode = false,
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), pending_webhooks = 1, data = new { @object = dataObject },
        });
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}")));
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/stripe") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("Stripe-Signature", $"t={t},v1={sig}");
        return req;
    }
}
