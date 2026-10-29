using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Auth;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth").RequireRateLimiting("auth");

        g.MapPost("/register", Todo);              // name, email, password, 18+ and terms ticks; sends 6-digit code
        g.MapPost("/verify-email", Todo);          // check the 6-digit code (15 min, 5 attempts)
        g.MapGet("/verify-email", Todo);           // ?token= from the email's button
        g.MapPost("/verify-email/resend", Todo);   // once every 45 s
        g.MapPut("/email", Todo);                  // "Wrong email? Change it" before verification
        g.MapPost("/login", Todo);                 // cookie session, "Keep me logged in" = persistent cookie
        g.MapPost("/logout", Todo);
        g.MapGet("/external/{provider}", Todo);    // google | apple
        g.MapPost("/login-link", Todo);            // court: one-time link that also creates the account
        g.MapPost("/forgot-password", Todo);       // same answer whether or not the email exists
        g.MapPost("/reset-password", Todo);        // optional: log out all other devices
    }
}
