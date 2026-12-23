using FairPoint.Api.Features.Processing;
using System.Net.Http.Json;
using Anthropic;
using FairPoint.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace FairPoint.Api.Tests;

// One API and one database for all API tests. Hangfire keeps its storage in a static, so two APIs in one process would mix them up.
[CollectionDefinition("api")]
public class ApiCollection : ICollectionFixture<ApiFactory>;

// The real API on a throwaway Postgres container, so Docker must be running. Never touches the dev database.
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").Build();

    public FakeClaude Claude { get; } = new();
    public FakeStt Stt { get; } = new();
    public FakeStripe Stripe { get; } = new();
    public CapturedEmails Emails => (CapturedEmails)Services.GetRequiredService<FairPoint.Api.Features.Notifications.EmailSender>();
    public string MediaPath { get; } = Path.Combine(Path.GetTempPath(), $"fairpoint-tests-{Guid.NewGuid():N}");

    public Task InitializeAsync() => _postgres.StartAsync();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(MediaPath)) Directory.Delete(MediaPath, recursive: true);
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", _postgres.GetConnectionString());
        builder.UseSetting("Email:ConnectionString", ""); // a developer's user secrets must not make tests send mail
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton(Claude.Client()); // nor spend money on Claude
            s.AddSingleton<FairPoint.Api.Features.Notifications.EmailSender, CapturedEmails>(); // nor send email
            s.AddSingleton<global::Stripe.IStripeClient>(new global::Stripe.StripeClient("sk_test_fake",
                httpClient: new global::Stripe.SystemNetHttpClient(new HttpClient(Stripe)))); // nor charge anyone
            s.AddHttpClient<SpeechToTextClient>().ConfigurePrimaryHttpMessageHandler(() => Stt).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        });
        builder.UseSetting("Storage:MediaPath", MediaPath);
        builder.UseSetting("Stripe:WebhookSecret", FakeStripe.WebhookSecret);
        builder.UseSetting("Stripe:PriceId", "price_test");
    }

    // Registers through the API; https because the session cookie is Secure.
    public async Task<(HttpClient Client, string Email)> SignUpAsync(bool verified = true)
    {
        var client = CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        // Each test user comes from its own address, so the per-IP sign-up limit (10 a minute) doesn't trip
        // when all tests share one API. In production nginx overwrites this header.
        client.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
        var email = $"{Guid.NewGuid():N}@example.com";
        var res = await client.PostAsJsonAsync("/api/auth/register",
            new { displayName = "Test", email, password = "long enough password", ageConfirmed = true, termsAccepted = true });
        res.EnsureSuccessStatusCode();
        if (verified)
            await WithDbAsync(db => db.Users.Where(u => u.Email == email)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailVerifiedAt, DateTimeOffset.UtcNow)));
        return (client, email);
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
