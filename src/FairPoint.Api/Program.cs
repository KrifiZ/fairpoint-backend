using Microsoft.AspNetCore.RateLimiting;
using Anthropic;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Arguments;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Billing;
using FairPoint.Api.Features.Court;
using FairPoint.Api.Features.Me;
using FairPoint.Api.Features.Notifications;
using FairPoint.Api.Features.Processing;
using FairPoint.Api.Hubs;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;
var connectionString = cfg.GetConnectionString("Default")!;

// Structured logs. Never log transcript text.
builder.Host.UseSerilog((ctx, log) => log.ReadFrom.Configuration(ctx.Configuration).WriteTo.Console());

builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString).UseSnakeCaseNamingConvention());

// Accounts: Identity + HTTP-only cookie.
builder.Services.AddIdentity<User, IdentityRole<Guid>>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 10;
        o.Password.RequireNonAlphanumeric = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromMinutes(30));
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "fp_session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Lax;
    // API returns status codes, the React app handles redirects.
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
});
var auth = builder.Services.AddAuthentication();
if (cfg["Auth:Google:ClientId"] is { Length: > 0 })
    auth.AddGoogle(o => { o.ClientId = cfg["Auth:Google:ClientId"]!; o.ClientSecret = cfg["Auth:Google:ClientSecret"]!; });
if (cfg["Auth:Apple:ClientId"] is { Length: > 0 })
    auth.AddApple(o =>
    {
        o.ClientId = cfg["Auth:Apple:ClientId"]!;
        o.TeamId = cfg["Auth:Apple:TeamId"]!;
        o.KeyId = cfg["Auth:Apple:KeyId"]!;
        o.UsePrivateKey(_ => builder.Environment.ContentRootFileProvider.GetFileInfo(cfg["Auth:Apple:PrivateKeyPath"]!));
    });

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter("auth", l => { l.PermitLimit = 10; l.Window = TimeSpan.FromMinutes(1); });
    o.AddFixedWindowLimiter("upload", l => { l.PermitLimit = 120; l.Window = TimeSpan.FromMinutes(1); });
    o.AddFixedWindowLimiter("vote", l => { l.PermitLimit = 30; l.Window = TimeSpan.FromMinutes(1); });
});

// Queue: Hangfire on PostgreSQL, running inside the API process for now.
builder.Services.AddHangfire(c => c.UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString)));
builder.Services.AddHangfireServer(o => o.Queues = ["default"]);
// Speech-to-text handles 1 job at a time: its own queue with a single worker.
builder.Services.AddHangfireServer(o => { o.ServerName = "stt"; o.Queues = ["stt"]; o.WorkerCount = 1; });

builder.Services.AddSignalR();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("postgres");
builder.Services.AddOpenTelemetry().WithMetrics(m => m
    .AddAspNetCoreInstrumentation()
    .AddRuntimeInstrumentation()
    .AddPrometheusExporter());

// Feature services.
builder.Services.AddSingleton(new AnthropicClient { ApiKey = cfg["Anthropic:ApiKey"] });
builder.Services.AddHttpClient<SpeechToTextClient>(c =>
{
    c.BaseAddress = new Uri(cfg["Stt:BaseUrl"]!);
    c.Timeout = TimeSpan.FromMinutes(30);
});
builder.Services.AddSingleton<MediaService>();
builder.Services.AddScoped<AnalysisService>();
builder.Services.AddScoped<ProcessingJobs>();
builder.Services.AddScoped<CourtJobs>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddSingleton<EmailSender>();
builder.Services.AddScoped<StripeWebhookHandler>();
Stripe.StripeConfiguration.ApiKey = cfg["Stripe:SecretKey"];

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    // Prod runs migrations as a one-off container before the API starts.
    using (var scope = app.Services.CreateScope())
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();

    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks("/health");
app.MapPrometheusScrapingEndpoint();
app.MapHangfireDashboard("/hangfire"); // local requests only by default
app.MapHub<ProgressHub>("/hubs/progress");
app.MapHub<LiveHub>("/hubs/live");

app.MapAuthEndpoints();
app.MapMeEndpoints();
app.MapArgumentEndpoints();
app.MapCourtEndpoints();
app.MapNotificationEndpoints();
app.MapBillingEndpoints();

RecurringJob.AddOrUpdate<ProcessingJobs>("cleanup-stale-media", j => j.CleanupStaleMedia(), Cron.Hourly());

app.Run();

public partial class Program;
