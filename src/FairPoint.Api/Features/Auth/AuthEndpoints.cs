using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Me;
using FairPoint.Api.Features.Notifications;
using Hangfire;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using FairPoint.Api.Common;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Auth;

public record RegisterRequest(string DisplayName, string Email, string Password, bool AgeConfirmed, bool TermsAccepted, bool ProductUpdates);
public record LoginRequest(string Email, string Password, bool RememberMe);
public record CodeRequest(string Code);
public record EmailRequest(string Email);
public record ResetPasswordRequest(string Email, string Token, string Password);
public record LoginLinkRequest(string? Email, string? ReturnTo);
public record LoginLinkConfirm(Guid Id, string? Secret);

public static class AuthEndpoints
{
    // Unverified accounts can sign in but not start an argument or vote.
    public const string VerifiedPolicy = "verified";
    public const string TermsVersion = "2026-10-29";
    public const string EmailVerifiedClaim = "email_verified";
    const string ExternalFailed = "/login?error=external";

    static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(45);
    const int MaxAttempts = 5;

    // ponytail: in-memory, so the 3-an-hour cap is per API instance; move to Redis if we scale out.
    static readonly PartitionedRateLimiter<string> ForgotLimiter = PerEmailLimiter();
    static readonly PartitionedRateLimiter<string> LinkLimiter = PerEmailLimiter();

    static PartitionedRateLimiter<string> PerEmailLimiter() => PartitionedRateLimiter.Create<string, string>(email =>
        RateLimitPartition.GetFixedWindowLimiter(email, _ => new FixedWindowRateLimiterOptions { PermitLimit = 3, Window = TimeSpan.FromHours(1) }));

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth").RequireRateLimiting("auth");

        g.MapPost("/register", async (RegisterRequest req, UserManager<User> users, SignInManager<User> signIn, AppDbContext db, IBackgroundJobClient jobs, IDataProtectionProvider dp, IConfiguration cfg) =>
        {
            if (!req.AgeConfirmed || !req.TermsAccepted) return Problem(400, "Confirm you're 18 or older and accept the Terms.");
            var name = req.DisplayName?.Trim() ?? "";
            if (name.Length is 0 or > 50) return Problem(400, "Tell us what to call you, up to 50 characters.");

            var now = DateTimeOffset.UtcNow;
            var user = new User
            {
                UserName = req.Email, Email = req.Email, DisplayName = name,
                AgeConfirmedAt = now, TermsAcceptedAt = now, TermsVersion = TermsVersion, ProductUpdatesOptIn = req.ProductUpdates,
            };
            var result = await users.CreateAsync(user, req.Password ?? "");
            if (!result.Succeeded) return IdentityProblem(result);
            AppMetrics.SignUps.Add(1, new KeyValuePair<string, object?>("method", "password"));

            await SendCodeAsync(user, db, jobs, dp, cfg);
            await signIn.SignInAsync(user, isPersistent: true);
            return Results.Created("/api/me", MeResponse.From(user));
        }).Produces<MeResponse>(StatusCodes.Status201Created);

        g.MapPost("/verify-email", async (CodeRequest req, ClaimsPrincipal p, UserManager<User> users, AppDbContext db) =>
        {
            var user = (await users.GetUserAsync(p))!;
            if (user.EmailVerifiedAt is not null) return Results.Ok(MeResponse.From(user));

            var now = DateTimeOffset.UtcNow;
            var code = await LatestCodeAsync(db, user.Id);
            if (code is null || code.UsedAt is not null || code.ExpiresAt < now) return Problem(400, "That code has expired. Send a new one.");
            if (code.Attempts >= MaxAttempts) return Problem(400, "Too many tries. Send a new code.");

            if (code.CodeHash != Hash(req.Code ?? ""))
            {
                code.Attempts++;
                await db.SaveChangesAsync();
                var left = MaxAttempts - code.Attempts;
                return Problem(400, left > 0 ? $"That code doesn't match. {left} {(left == 1 ? "try" : "tries")} left." : "Too many tries. Send a new code.");
            }

            code.UsedAt = now;
            MarkVerified(user, now);
            await db.SaveChangesAsync();
            return Results.Ok(MeResponse.From(user));
        }).RequireAuthorization().Produces<MeResponse>();

        // The email's "Verify my email" button. Works without a session, then lands on the verify page.
        g.MapGet("/verify-email", async (string token, AppDbContext db, IDataProtectionProvider dp) =>
        {
            Guid codeId;
            try { codeId = Guid.Parse(LinkProtector(dp).Unprotect(token)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { return Results.Redirect("/verify"); }

            var now = DateTimeOffset.UtcNow;
            if (await db.OneTimeCodes.FirstOrDefaultAsync(c => c.Id == codeId && c.UsedAt == null && c.ExpiresAt > now) is { } code)
            {
                code.UsedAt = now;
                var user = await db.Users.SingleAsync(u => u.Id == code.UserId);
                if (user.EmailVerifiedAt is null) MarkVerified(user, now);
                await db.SaveChangesAsync();
            }
            return Results.Redirect("/verify");
        });

        g.MapPost("/verify-email/resend", async (ClaimsPrincipal p, UserManager<User> users, AppDbContext db, IBackgroundJobClient jobs, IDataProtectionProvider dp, IConfiguration cfg) =>
        {
            var user = (await users.GetUserAsync(p))!;
            if (user.EmailVerifiedAt is not null) return Results.NoContent();

            var last = await LatestCodeAsync(db, user.Id);
            if (last is not null && last.ExpiresAt - CodeLifetime > DateTimeOffset.UtcNow - ResendAfter)
                return Problem(429, "Wait a few seconds before asking for a new code.");

            await SendCodeAsync(user, db, jobs, dp, cfg);
            return Results.NoContent();
        }).RequireAuthorization();

        // "Wrong email? Change it", only before verification. Sends a fresh code to the new address.
        g.MapPut("/email", async (EmailRequest req, ClaimsPrincipal p, UserManager<User> users, AppDbContext db, IBackgroundJobClient jobs, IDataProtectionProvider dp, IConfiguration cfg) =>
        {
            var user = (await users.GetUserAsync(p))!;
            if (user.EmailVerifiedAt is not null) return Problem(400, "Your email is already verified.");

            // Plain update, not SetEmailAsync: that rotates the security stamp and would log this session out.
            user.Email = req.Email;
            user.UserName = req.Email;
            var result = await users.UpdateAsync(user);
            if (!result.Succeeded) return IdentityProblem(result);

            await SendCodeAsync(user, db, jobs, dp, cfg);
            return Results.Ok(MeResponse.From(user));
        }).RequireAuthorization().Produces<MeResponse>();

        g.MapPost("/login", async (LoginRequest req, UserManager<User> users, SignInManager<User> signIn) =>
        {
            var user = await users.FindByEmailAsync(req.Email ?? "");
            if (user is null || user.ClosingAt is not null) return Problem(401, "That email and password don't match.");

            var result = await signIn.PasswordSignInAsync(user, req.Password ?? "", req.RememberMe, lockoutOnFailure: true);
            if (result.IsLockedOut) return Problem(423, "Too many tries. Your account is locked for 15 minutes.");
            return result.Succeeded ? Results.Ok(MeResponse.From(user)) : Problem(401, "That email and password don't match.");
        }).Produces<MeResponse>();

        g.MapPost("/logout", async (SignInManager<User> signIn) =>
        {
            await signIn.SignOutAsync();
            return Results.NoContent();
        });

        // google: a full-page redirect to the provider, which returns via /signin-{provider} to /external/callback.
        g.MapGet("/external/{provider}", async (string provider, SignInManager<User> signIn) =>
        {
            var scheme = (await signIn.GetExternalAuthenticationSchemesAsync())
                .FirstOrDefault(s => s.Name.Equals(provider, StringComparison.OrdinalIgnoreCase));
            if (scheme is null) return Results.Redirect(ExternalFailed);
            return Results.Challenge(signIn.ConfigureExternalAuthenticationProperties(scheme.Name, "/api/auth/external/callback"), [scheme.Name]);
        });

        g.MapGet("/external/callback", async (HttpContext http, SignInManager<User> signIn, UserManager<User> users) =>
        {
            var info = await signIn.GetExternalLoginInfoAsync();
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            if (info is null) return Results.Redirect(ExternalFailed);

            var user = await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
            if (user is null)
            {
                // Link or create only on an email Google says is verified.
                var email = info.Principal.FindFirstValue(ClaimTypes.Email);
                var verified = string.Equals(info.Principal.FindFirstValue(EmailVerifiedClaim), "true", StringComparison.OrdinalIgnoreCase);
                if (email is null || !verified) return Results.Redirect(ExternalFailed);

                var now = DateTimeOffset.UtcNow;
                user = await users.FindByEmailAsync(email);
                if (user is null)
                {
                    // Continuing with Google counts as the 18+ and terms ticks; the buttons say so.
                    user = new User
                    {
                        UserName = email, Email = email, DisplayName = DisplayName(info.Principal, email),
                        AgeConfirmedAt = now, TermsAcceptedAt = now, TermsVersion = TermsVersion,
                    };
                    MarkVerified(user, now);
                    if (!(await users.CreateAsync(user)).Succeeded) return Results.Redirect(ExternalFailed);
                    AppMetrics.SignUps.Add(1, new KeyValuePair<string, object?>("method", "google"));
                }
                else if (user.EmailVerifiedAt is null)
                {
                    // Anyone could have registered this address without owning it, so their password goes before we link.
                    await users.RemovePasswordAsync(user);
                    MarkVerified(user, now);
                    await users.UpdateAsync(user);
                }
                if (!(await users.AddLoginAsync(user, info)).Succeeded) return Results.Redirect(ExternalFailed);
            }

            if (user.ClosingAt is not null || await users.IsLockedOutAsync(user)) return Results.Redirect(ExternalFailed);
            await signIn.SignInAsync(user, isPersistent: true);
            return Results.Redirect("/arguments");
        });

        // The court's "Log in to vote": a one-time link by email that also creates the account. The same answer whatever
        // happens, so it can't be used to find out who has an account.
        g.MapPost("/login-link", async (LoginLinkRequest req, UserManager<User> users, AppDbContext db, IBackgroundJobClient jobs, IConfiguration cfg) =>
        {
            var email = req.Email?.Trim() ?? "";
            if (!System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email) return Problem(400, "Enter a valid email address.");
            using var lease = LinkLimiter.AttemptAcquire(email.ToUpperInvariant());
            if (!lease.IsAcquired) return Results.NoContent();

            var now = DateTimeOffset.UtcNow;
            var user = await users.FindByEmailAsync(email);
            if (user is null)
            {
                // The form says continuing accepts the terms and confirms 18+, like the Google button.
                var local = email.Split('@')[0];
                user = new User
                {
                    UserName = email, Email = email, DisplayName = local.Length > 50 ? local[..50] : local,
                    AgeConfirmedAt = now, TermsAcceptedAt = now, TermsVersion = TermsVersion,
                };
                if (!(await users.CreateAsync(user)).Succeeded) return Results.NoContent();
                AppMetrics.SignUps.Add(1, new KeyValuePair<string, object?>("method", "link"));
            }
            if (user.ClosingAt is not null) return Results.NoContent();

            // A new link replaces any older one.
            await db.OneTimeCodes.Where(c => c.UserId == user.Id && c.Purpose == CodePurpose.LoginLink && c.UsedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now));
            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var row = new OneTimeCode { Id = Guid.NewGuid(), UserId = user.Id, Purpose = CodePurpose.LoginLink, CodeHash = Hash(secret), ExpiresAt = now + CodeLifetime };
            db.OneTimeCodes.Add(row);
            await db.SaveChangesAsync();

            // The link opens a page with a button rather than logging in on GET: mail scanners open links to check
            // them, and would use up a one-time link before its owner clicks it.
            var link = $"{cfg["App:BaseUrl"]}/login/link?id={row.Id}&secret={secret}&returnTo={Uri.EscapeDataString(SafeReturn(req.ReturnTo))}";
            SendEmail(jobs, email, EmailTemplates.LoginLink(link));
            return Results.NoContent();
        });

        g.MapPost("/login-link/confirm", async (LoginLinkConfirm req, AppDbContext db, UserManager<User> users, SignInManager<User> signIn) =>
        {
            var now = DateTimeOffset.UtcNow;
            var row = await db.OneTimeCodes.SingleOrDefaultAsync(c => c.Id == req.Id && c.Purpose == CodePurpose.LoginLink);
            if (row is null || row.UsedAt is not null || row.ExpiresAt < now
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.CodeHash), Encoding.ASCII.GetBytes(Hash(req.Secret ?? ""))))
                return Problem(400, "This login link has expired or was already used. Ask for a new one.");
            row.UsedAt = now;
            await db.SaveChangesAsync();

            var user = await users.FindByIdAsync(row.UserId.ToString());
            if (user is null || user.ClosingAt is not null || await users.IsLockedOutAsync(user))
                return Problem(400, "This login link has expired or was already used. Ask for a new one.");
            // The link proves the address. If someone else had signed up with it, their password goes first, as with Google.
            if (user.EmailVerifiedAt is null)
            {
                if (await users.HasPasswordAsync(user)) await users.RemovePasswordAsync(user);
                MarkVerified(user, now);
                await users.UpdateAsync(user);
            }
            await signIn.SignInAsync(user, isPersistent: true);
            return Results.Ok(MeResponse.From(user));
        }).Produces<MeResponse>();

        // Same answer whether or not the email exists.
        g.MapPost("/forgot-password", async (EmailRequest req, UserManager<User> users, IBackgroundJobClient jobs, IConfiguration cfg) =>
        {
            var email = req.Email?.Trim() ?? "";
            using var lease = ForgotLimiter.AttemptAcquire(email.ToUpperInvariant());
            if (lease.IsAcquired && await users.FindByEmailAsync(email) is { ClosingAt: null } user)
            {
                if (await users.HasPasswordAsync(user))
                {
                    var token = await users.GeneratePasswordResetTokenAsync(user);
                    var link = $"{cfg["App:BaseUrl"]}/reset-password?email={Uri.EscapeDataString(user.Email!)}&token={Uri.EscapeDataString(token)}";
                    SendEmail(jobs, user.Email!, EmailTemplates.PasswordReset(link));
                }
                else
                {
                    SendEmail(jobs, user.Email!, EmailTemplates.NoPassword($"{cfg["App:BaseUrl"]}/login"));
                }
            }
            return Results.NoContent();
        });

        // Resetting rotates the security stamp, so every existing session is logged out.
        g.MapPost("/reset-password", async (ResetPasswordRequest req, UserManager<User> users, IBackgroundJobClient jobs) =>
        {
            var user = await users.FindByEmailAsync(req.Email ?? "");
            if (user is null || user.ClosingAt is not null) return Problem(400, "This reset link is invalid or has expired.");

            var result = await users.ResetPasswordAsync(user, req.Token ?? "", req.Password ?? "");
            if (!result.Succeeded)
                return result.Errors.Any(e => e.Code == "InvalidToken") ? Problem(400, "This reset link is invalid or has expired.") : IdentityProblem(result);

            await users.SetLockoutEndDateAsync(user, null);
            await users.ResetAccessFailedCountAsync(user);
            // The reset link came by email, so it proves the address as well as a code would.
            if (user.EmailVerifiedAt is null)
            {
                MarkVerified(user, DateTimeOffset.UtcNow);
                await users.UpdateAsync(user);
            }
            SendEmail(jobs, user.Email!, EmailTemplates.PasswordChanged());
            return Results.NoContent();
        });
    }

    // Only a path on this site, so a link can't send someone elsewhere after logging in.
    static string SafeReturn(string? path) =>
        path is { Length: > 1 } && path[0] == '/' && path[1] is not ('/' or '\\') ? path : "/court";

    static string DisplayName(ClaimsPrincipal p, string email)
    {
        var name = p.FindFirstValue(ClaimTypes.Name) ?? p.FindFirstValue(ClaimTypes.GivenName) ?? email.Split('@')[0];
        return name.Length > 50 ? name[..50] : name;
    }

    static IResult IdentityProblem(IdentityResult result) =>
        result.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName")
            ? Problem(409, "That email already has an account.")
            : Results.ValidationProblem(result.Errors.GroupBy(e => e.Code).ToDictionary(e => e.Key, e => e.Select(x => x.Description).ToArray()));

    static void MarkVerified(User user, DateTimeOffset now)
    {
        user.EmailVerifiedAt = now;
        user.EmailConfirmed = true;
    }

    // ponytail: plain SHA-256 of a 6-digit code; the 5 attempts and 15 minutes are what protect it.
    static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    static IDataProtector LinkProtector(IDataProtectionProvider dp) => dp.CreateProtector("verify-email-link");

    static Task<OneTimeCode?> LatestCodeAsync(AppDbContext db, Guid userId) =>
        db.OneTimeCodes.Where(c => c.UserId == userId && c.Purpose == CodePurpose.VerifyEmail)
            .OrderByDescending(c => c.ExpiresAt).FirstOrDefaultAsync();

    // A new code replaces every older one, so a code sent to a mistyped address stops working.
    static async Task SendCodeAsync(User user, AppDbContext db, IBackgroundJobClient jobs, IDataProtectionProvider dp, IConfiguration cfg)
    {
        var now = DateTimeOffset.UtcNow;
        await db.OneTimeCodes.Where(c => c.UserId == user.Id && c.Purpose == CodePurpose.VerifyEmail && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now));

        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        var row = new OneTimeCode { Id = Guid.NewGuid(), UserId = user.Id, Purpose = CodePurpose.VerifyEmail, CodeHash = Hash(code), ExpiresAt = now + CodeLifetime };
        db.OneTimeCodes.Add(row);
        await db.SaveChangesAsync();

        var link = $"{cfg["App:BaseUrl"]}/api/auth/verify-email?token={Uri.EscapeDataString(LinkProtector(dp).Protect(row.Id.ToString()))}";
        SendEmail(jobs, user.Email!, EmailTemplates.VerificationCode(code, link));
    }

    // Account emails: always sent, whatever the user's email switches say.
    static void SendEmail(IBackgroundJobClient jobs, string to, Email email) =>
        jobs.Enqueue<EmailSender>(s => s.SendAsync(to, email.Subject, email.Html));
}
