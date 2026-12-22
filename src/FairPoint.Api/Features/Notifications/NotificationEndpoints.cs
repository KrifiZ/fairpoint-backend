using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Features.Notifications;

public record NotificationItem(Guid Id, string Type, string Title, string Body, string? Link, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
public record NotificationPage(List<NotificationItem> Items, int Unread, DateTimeOffset? NextCursor);
public record NotificationSettingsDto(bool VerdictReady, bool CourtVotes, bool DailySummary, bool ProductNews);

public static class NotificationEndpoints
{
    const int PageSize = 20;

    // The page's filters, as groups of types.
    static readonly Dictionary<string, NotificationType[]> Filters = new()
    {
        ["verdicts"] = [NotificationType.VerdictReady, NotificationType.ProcessingFailed],
        ["court"] = [NotificationType.CourtVotes, NotificationType.CaseClosed],
        ["account"] = [NotificationType.EmailVerified, NotificationType.Quota, NotificationType.ProActive],
    };

    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").WithTags("Notifications").RequireAuthorization();

        // filter: all, unread, verdicts, court or account. Paged by time: pass the last item's createdAt as cursor.
        g.MapGet("/notifications", async (ClaimsPrincipal p, AppDbContext db, string? filter, DateTimeOffset? cursor, CancellationToken ct) =>
        {
            var userId = p.UserId();
            var q = db.Notifications.Where(n => n.UserId == userId);
            if (filter == "unread") q = q.Where(n => n.ReadAt == null);
            else if (filter is not (null or "all"))
            {
                if (!Filters.TryGetValue(filter, out var types)) return EndpointHelpers.Problem(400, "Filter by all, unread, verdicts, court or account.");
                q = q.Where(n => types.Contains(n.Type));
            }
            if (cursor is not null) q = q.Where(n => n.CreatedAt < cursor);
            var items = await q.OrderByDescending(n => n.CreatedAt).Take(PageSize)
                .Select(n => new NotificationItem(n.Id, n.Type.ToString(), n.Title, n.Body, n.Link, n.CreatedAt, n.ReadAt)).ToListAsync(ct);
            var unread = await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);
            return Results.Ok(new NotificationPage(items, unread, items.Count == PageSize ? items[^1].CreatedAt : null));
        }).Produces<NotificationPage>();

        g.MapPost("/notifications/read-all", async (ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTimeOffset.UtcNow));
            return Results.NoContent();
        });

        g.MapPost("/notifications/{id:guid}/read", async (Guid id, ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            var found = await db.Notifications.Where(n => n.Id == id && n.UserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, n => n.ReadAt ?? DateTimeOffset.UtcNow));
            return found == 0 ? Results.NotFound() : Results.NoContent();
        });

        // No row means the defaults; the row is made the first time the user changes something.
        g.MapGet("/me/notification-settings", async (ClaimsPrincipal p, AppDbContext db) =>
            Results.Ok(Dto(await db.NotificationSettings.FindAsync(p.UserId()) ?? new NotificationSettings()))).Produces<NotificationSettingsDto>();

        g.MapPut("/me/notification-settings", async (NotificationSettingsDto req, ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            var s = await db.NotificationSettings.FindAsync(userId);
            if (s is null) db.NotificationSettings.Add(s = new NotificationSettings { UserId = userId });
            (s.VerdictReady, s.CourtVotes, s.DailySummary, s.ProductNews) = (req.VerdictReady, req.CourtVotes, req.DailySummary, req.ProductNews);
            await db.SaveChangesAsync();
            return Results.Ok(Dto(s));
        }).Produces<NotificationSettingsDto>();
    }

    static NotificationSettingsDto Dto(NotificationSettings s) => new(s.VerdictReady, s.CourtVotes, s.DailySummary, s.ProductNews);
}

public class NotificationJobs(AppDbContext db)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(90);

    // Daily. The bell and the page only ever show recent news.
    public Task DeleteOldAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - KeepFor;
        return db.Notifications.Where(n => n.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
