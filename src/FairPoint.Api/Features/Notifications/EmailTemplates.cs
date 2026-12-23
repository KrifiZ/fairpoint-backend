using System.Net;

namespace FairPoint.Api.Features.Notifications;

public record Email(string Subject, string Html);

// Every email FairPoint sends, one method per row of the email table in the design. Plain inline-styled HTML,
// since mail apps drop stylesheets. Anything a user typed is HTML-encoded. Never transcript or script text:
// inboxes are often shared or read on a lock screen.
public static class EmailTemplates
{
    public static Email VerificationCode(string code, string link) => new($"{code} is your FairPoint code",
        Layout(P($"Your code is <b style=\"font-size:22px;letter-spacing:2px\">{code}</b>. It works for 15 minutes.") + Button("Verify my email", link),
            "You get this because someone signed up for FairPoint with this address. If it wasn't you, ignore it."));

    public static Email LoginLink(string link) => new("Your FairPoint login link",
        Layout(P("Here's your link to log in and vote in the public court. It works once, for 15 minutes.") + Button("Log in to FairPoint", link),
            "If you didn't ask for it, ignore this email: nobody can log in without the link."));

    public static Email PasswordReset(string link) => new("Reset your FairPoint password",
        Layout(P("Someone asked to reset your password.") + Button("Choose a new password", link) + P("The link works for 30 minutes."),
            "If it wasn't you, ignore this email. Your password stays the same."));

    public static Email NoPassword(string loginUrl) => new("Logging in to FairPoint",
        Layout(P("Your account has no password: you log in with the Google button you used before.") + Button("Go to login", loginUrl), null));

    public static Email PasswordChanged() => new("Your FairPoint password was changed",
        Layout(P("Your password was just changed and every device was logged out."),
            "If this wasn't you, reset your password again right away."));

    public static Email AccountClosing(DateTimeOffset deleteBy) => new("Your FairPoint account is closing",
        Layout(P($"Your account is closed. Everything in it, your arguments, scripts, verdicts and court cases, is deleted by {deleteBy:d MMMM yyyy}."),
            "If you didn't close it, reply to this email straight away."));

    public static Email QuotaReached(int limit, string pricingUrl) => new("You've used your free arguments this month",
        Layout(P($"That was your last of {limit} free arguments this month. They come back on the 1st.") + Button("See Pro", pricingUrl), null));

    public static Email ProActive(string renews, string accountUrl) => new("You're Pro now",
        Layout(P($"Payment received, thank you. You have 100 arguments a month, script downloads and as many court cases as you like. Pro renews on {Encode(renews)}.")
            + Button("Your account", accountUrl), "Stripe sends the receipt. You can cancel any time from your account page."));

    public static Email PaymentFailed(string accountUrl) => new("Your Pro payment didn't go through",
        Layout(P("We couldn't take this month's Pro payment. Stripe will try again over the next few days; to keep Pro, check the card on your account.")
            + Button("Update the card", accountUrl), null));

    public static Email VerdictReady(string link, string settingsUrl) => new("Your verdict is ready",
        Layout(P("FairPoint has finished reading your argument.") + Button("See the verdict", link), Switch(settingsUrl)));

    public static Email ProcessingFailed(string reason, string link, string settingsUrl) => new("We couldn't finish your argument",
        Layout(P(Encode(reason)) + Button("Open the argument", link), Switch(settingsUrl)));

    public static Email CourtVotes(int caseNo, int total, int aPct, string link, string settingsUrl) => new($"Your court case reached {total:N0} votes",
        Layout(P($"Case #{caseNo:D4} has {total:N0} votes. Partner A has {aPct}% so far.") + Button("See your case", link), Switch(settingsUrl)));

    public static Email DailySummary(int caseNo, string name, int newVotes, int total, int aPct, string link, string settingsUrl) =>
        new($"Your court case: {newVotes:N0} new votes today",
            Layout(P($"#{caseNo:D4} {Encode(name)} got {newVotes:N0} new votes. Partner A has {aPct}% of {total:N0} so far.") + Button("See your case", link),
                Switch(settingsUrl)));

    static string Encode(string text) => WebUtility.HtmlEncode(text);

    static string P(string html) => $"<p style=\"margin:0 0 16px;font-size:16px;line-height:1.5\">{html}</p>";

    static string Button(string text, string url) =>
        $"<p style=\"margin:8px 0 20px\"><a href=\"{Encode(url)}\" style=\"display:inline-block;padding:12px 20px;border-radius:10px;background:#3B2FD9;color:#FFFFFF;font-weight:bold;text-decoration:none\">{text}</a></p>";

    static string Switch(string settingsUrl) => $"You can turn these emails off in <a href=\"{Encode(settingsUrl)}\" style=\"color:#3B2FD9\">your email settings</a>.";

    static string Layout(string body, string? footer) =>
        "<div style=\"max-width:520px;margin:0 auto;padding:28px 24px;font-family:Arial,Helvetica,sans-serif;color:#1B1440\">" +
        "<p style=\"margin:0 0 24px;font-size:22px;font-weight:bold\">fairpoint</p>" + body +
        (footer is null ? "" : $"<p style=\"margin:24px 0 0;font-size:13px;line-height:1.5;color:#4A4475\">{footer}</p>") + "</div>";
}
