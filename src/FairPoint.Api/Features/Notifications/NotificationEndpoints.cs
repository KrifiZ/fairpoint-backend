using System.Security.Claims;
using FairPoint.Api.Common;
using FairPoint.Api.Data;
using Microsoft.EntityFrameworkCore;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Notifications;

public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").WithTags("Notifications").RequireAuthorization();

        // ponytail: filter (unread / verdicts / court / account) and cursor paging are TODO; latest 50 for now.
        g.MapGet("/notifications", async (ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            return await db.Notifications.Where(n => n.UserId == userId)
                .OrderByDescending(n => n.CreatedAt).Take(50).ToListAsync();
        });

        g.MapPost("/notifications/read-all", async (ClaimsPrincipal p, AppDbContext db) =>
        {
            var userId = p.UserId();
            await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTimeOffset.UtcNow));
            return Results.NoContent();
        });

        g.MapPost("/notifications/{id:guid}/read", Todo);
        g.MapGet("/me/notification-settings", Todo);
        g.MapPut("/me/notification-settings", Todo);
    }
}
