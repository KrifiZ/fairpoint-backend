using System.Security.Claims;
using FairPoint.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Hubs;

// Server -> client: StepChanged, ChunkProcessed, ScriptLine, Done, Failed.
[Authorize]
public class ProgressHub(AppDbContext db) : Hub
{
    public static string Group(Guid argumentId) => $"argument:{argumentId}";

    public async Task Join(Guid argumentId)
    {
        var userId = Guid.Parse(Context.User!.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (!await db.Arguments.AnyAsync(a => a.Id == argumentId && a.OwnerId == userId))
            throw new HubException("Not found");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(argumentId));
    }
}

// One connection per logged-in tab. Server -> client: NotificationCreated, VotesUpdated.
// Addressed with Clients.User(userId), so no groups needed.
[Authorize]
public class LiveHub : Hub;
