using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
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
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using FairPoint.Api.Common;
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
        o.User.AllowedUserNameCharacters = ""; // UserName is the email, any character an email allows is fine
        // Design: length only (10+), the register page shows a strength bar.
        o.Password.RequiredLength = 10;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromMinutes(30));
// A password reset rotates the security stamp; other sessions drop within this interval.
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(5));
// Cookies and email links are signed with these keys, so they must survive a redeploy.
if (cfg["Storage:KeysPath"] is { Length: > 0 } keysPath)
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath));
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
// Providers call back under /api, the only path nginx and the Vite proxy forward to the API.
if (cfg["Auth:Google:ClientId"] is { Length: > 0 })
    auth.AddGoogle(o =>
    {
        o.ClientId = cfg["Auth:Google:ClientId"]!;
        o.ClientSecret = cfg["Auth:Google:ClientSecret"]!;
        o.CallbackPath = "/api/auth/signin-google";
        o.ClaimActions.MapJsonKey(AuthEndpoints.EmailVerifiedClaim, "email_verified");
    });

builder.Services.AddAuthorizationBuilder().AddPolicy(AuthEndpoints.VerifiedPolicy, p => p.RequireAssertion(async ctx =>
{
    // Checked in the database, not a cookie claim, so verifying on another device counts at once.
    if (ctx.Resource is not HttpContext http || ctx.User.Identity?.IsAuthenticated != true) return false;
    var userId = ctx.User.UserId();
    return await http.RequestServices.GetRequiredService<AppDbContext>().Users.AnyAsync(u => u.Id == userId && u.EmailVerifiedAt != null);
}));

// Each limit counts per signed-in user, or per IP when signed out.
static RateLimitPartition<string> PerCaller(HttpContext ctx, int permits) => RateLimitPartition.GetFixedWindowLimiter(
    ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "",
    _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1) });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", ctx => PerCaller(ctx, 10));
    o.AddPolicy("upload", ctx => PerCaller(ctx, 120));
    o.AddPolicy("vote", ctx => PerCaller(ctx, 30));
});
// The API sits behind nginx and is not published on its own, so the forwarded client IP can be trusted.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// Queue: Hangfire on PostgreSQL, running inside the API process for now.
builder.Services.AddHangfire(c => c.UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString)).UseFilter(new QueueWaitFilter()));
builder.Services.AddHangfireServer(o => o.Queues = ["default"]);
// Speech-to-text handles 1 job at a time: its own queue with a single worker.
builder.Services.AddHangfireServer(o => { o.ServerName = "stt"; o.Queues = ["stt"]; o.WorkerCount = 1; });

// Enums travel as names; numbers are refused, so an undefined value can't get in.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.AddSignalR();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("postgres");
builder.Services.AddOpenTelemetry().WithMetrics(m => m
    .AddAspNetCoreInstrumentation()
    .AddRuntimeInstrumentation()
    .AddMeter(AppMetrics.MeterName)
    .AddPrometheusExporter());

// Feature services.
builder.Services.AddSingleton(new AnthropicClient { ApiKey = cfg["Anthropic:ApiKey"] });
builder.Services.AddHttpClient<SpeechToTextClient>(c =>
{
    c.BaseAddress = new Uri(cfg["Stt:BaseUrl"]!);
    // An hour of audio takes about 25 minutes on the Pi with the base model (docs/benchmarks.md); real audio can be slower.
    c.Timeout = TimeSpan.FromMinutes(90);
});
builder.Services.AddSingleton<MediaService>();
builder.Services.AddScoped<AnalysisService>();
builder.Services.AddScoped<ProcessingJobs>();
builder.Services.AddScoped<CourtJobs>();
builder.Services.AddScoped<NotificationJobs>();
builder.Services.AddScoped<AccountJobs>();
builder.Services.AddMemoryCache(); // the court owner page's hour-by-hour chart
builder.Services.AddScoped<NotificationService>();
builder.Services.AddSingleton<EmailSender>();
builder.Services.AddScoped<StripeWebhookHandler>();
// One client for the app, so tests can swap in a fake Stripe.
builder.Services.AddSingleton<Stripe.IStripeClient>(new Stripe.StripeClient(cfg["Stripe:SecretKey"] is { Length: > 0 } key ? key : "sk_unset"));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    // Prod runs migrations as a one-off container before the API starts.
    using (var scope = app.Services.CreateScope())
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();

    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseForwardedHeaders();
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
RecurringJob.AddOrUpdate<AuthJobs>("delete-unverified-accounts", j => j.DeleteUnverifiedAsync(CancellationToken.None), Cron.Daily());
RecurringJob.AddOrUpdate<AccountJobs>("delete-closed-accounts", j => j.DeleteClosedAsync(CancellationToken.None), Cron.Daily(2));
RecurringJob.AddOrUpdate<NotificationJobs>("delete-old-notifications", j => j.DeleteOldAsync(CancellationToken.None), Cron.Daily(3));
RecurringJob.AddOrUpdate<CourtJobs>("court-daily-summary", j => j.DailySummaryAsync(CancellationToken.None), Cron.Daily(18));

app.Run();

public partial class Program;
