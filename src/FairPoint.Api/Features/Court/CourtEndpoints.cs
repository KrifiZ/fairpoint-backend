using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Auth;
using FairPoint.Api.Features.Notifications;
using FairPoint.Api.Features.Processing;
using FairPoint.Api.Hubs;
using Hangfire;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Court;

public record PostCaseRequest(Guid ArgumentId, string? Name, string? Topic, int Days, bool PartnerConsent);
public record CasePosted(int CaseNo);
public record VoteRequest(Side? Choice, string[]? Reasons);
public record ReportRequest(string? Reason);
public record OwnerSettingsRequest(bool? DailySummary, bool? Sharing);

public record Split(int VotesA, int VotesB, int APct);
public record ReasonShare(string Reason, int Pct);
public record VoterStats(int Votes, int AgreedWithCrowd, int AgreedWithAi);
public record DocketRow(int CaseNo, string Name, string Topic, string Source, int? MessageCount, int? DurationMin,
    DateTimeOffset OpenedAt, DateTimeOffset ClosesAt, int Votes, bool CloseCall, Side? YourVote, Split? Split, bool IsOwner);
public record DocketPage(List<DocketRow> Items, int? NextCursor);
public record CaseView(int CaseNo, string Name, string Topic, string Status, string Source, int? MessageCount, int? DurationMin,
    DateTimeOffset OpenedAt, DateTimeOffset ClosesAt, int Votes, JsonDocument Script, JsonDocument Summary, Side? YourVote, Split? Split, bool IsOwner);
public record ResultView(int CaseNo, string Name, string Topic, string Status, Split Crowd, WinRateResult Ai, bool? Agree,
    List<ReasonShare> Reasons, Moment? KeyMoment, Side? YourVote, VoterStats Record, NextCase? Next);
public record NextCase(int CaseNo, string Name);
// Real names only ever leave the API here: to the owner, and to the partner through the share link.
public record OwnerView(int CaseNo, string Name, string Topic, string Status, DateTimeOffset OpenedAt, DateTimeOffset ClosesAt,
    Split Crowd, int LastHour, WinRateResult Ai, bool? Agree, List<int?> Hourly, int HoursPerPoint, List<ReasonShare> Reasons,
    string PartnerAName, string PartnerBName, bool DailySummary, string? ShareToken);

// The court shows an anonymised copy of a verdict. The split is hidden by the API, not just the UI:
// nobody sees it before voting, except the owner and once the case has closed.
// Court responses never carry real names (except OwnerView) or the owner's id.
public static class CourtEndpoints
{
    public static readonly string[] Topics = ["Food", "Chores", "Money", "Family", "Plans", "Home", "Other"];
    public static readonly string[] Reasons = ["onTopic", "listening", "consistency", "respect"];
    public static readonly string[] ReportReasons = ["identifies", "harasses", "mocks", "other"];
    static readonly int[] Milestones = [100, 500, 1000];
    const int PageSize = 20;

    // Each posting costs a Claude call, even when the name is refused, so a user gets six an hour. Form mistakes the
    // API catches before that don't count. ponytail: in memory, per API instance, like the forgot-password limit.
    static readonly System.Threading.RateLimiting.PartitionedRateLimiter<Guid> AnonymiseLimiter =
        System.Threading.RateLimiting.PartitionedRateLimiter.Create<Guid, Guid>(user =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(user, _ =>
                new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromHours(1) }));

    record StoredVerdict(Scores Scores, List<Moment> Moments, WinRateResult WinRate);
    record CaseVerdict(WinRateResult WinRate, Dictionary<string, Dictionary<string, int>> Scores, List<Moment> Moments);

    public static void MapCourtEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/court").WithTags("Court");

        g.MapGet("/cases", async (ClaimsPrincipal p, AppDbContext db, string? sort, string? topic, int? cursor, CancellationToken ct) =>
        {
            var me = Me(p);
            sort ??= "trending";
            if (sort is not ("trending" or "newest" or "close" or "unvoted")) return Problem(400, "Sort by trending, newest, close or unvoted.");
            if (sort == "unvoted" && me is null) return Problem(401, "Log in to see the cases you haven't voted on.");

            var now = DateTimeOffset.UtcNow;
            var since = now.AddHours(-24);
            var rows = await (
                from c in db.CourtCases
                where c.Status == CaseStatus.Open && (topic == null || c.Topic == topic)
                join a in db.Arguments.IgnoreQueryFilters() on c.ArgumentId equals a.Id
                select new Row(c.CaseNo, c.Name, c.Topic, a.Source, a.MessageCount, a.DurationSec, c.OpenedAt, c.ClosesAt,
                    c.VotesA, c.VotesB, c.OwnerId == me,
                    db.Votes.Count(v => v.CaseId == c.Id && v.CreatedAt >= since),
                    db.Votes.Where(v => v.CaseId == c.Id && v.UserId == me).Select(v => (Side?)v.Choice).FirstOrDefault())
            ).ToListAsync(ct);

            // ponytail: scored and sorted in memory over every open case; fine for a few thousand, move into SQL past that.
            // Offset paging: a case can repeat or be skipped when the order shifts between pages.
            IEnumerable<Row> ordered = sort switch
            {
                "newest" => rows.OrderByDescending(r => r.OpenedAt),
                "close" => rows.Where(r => r.CloseCall).OrderBy(r => Math.Abs(r.Split.APct - 50)).ThenByDescending(r => r.OpenedAt),
                "unvoted" => rows.Where(r => r.Mine is null && !r.Own).OrderByDescending(r => r.OpenedAt),
                // Votes in the last day, weighted down as the case gets older.
                _ => rows.OrderByDescending(r => r.Recent / Math.Pow((now - r.OpenedAt).TotalHours + 2, 1.5)).ThenByDescending(r => r.OpenedAt),
            };
            var skip = Math.Max(cursor ?? 0, 0);
            var list = ordered.ToList();
            var page = list.Skip(skip).Take(PageSize).Select(r => new DocketRow(r.CaseNo, r.Name, r.Topic, r.Source.ToString(), r.MessageCount,
                Minutes(r.DurationSec), r.OpenedAt, r.ClosesAt, r.Split.VotesA + r.Split.VotesB, r.CloseCall, r.Mine,
                r.Mine is null && !r.Own ? null : r.Split, r.Own)).ToList();
            return Results.Ok(new DocketPage(page, skip + PageSize < list.Count ? skip + PageSize : null));
        }).Produces<DocketPage>();

        g.MapGet("/cases/{no:int}", async (int no, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var me = Me(p);
            var c = await Visible(db, no, ct);
            if (c is null) return Results.NotFound();
            var a = await db.Arguments.IgnoreQueryFilters().Where(x => x.Id == c.ArgumentId)
                .Select(x => new { x.Source, x.MessageCount, x.DurationSec }).SingleAsync(ct);
            var mine = await MyVote(db, c.Id, me, ct);
            var own = c.OwnerId == me;
            return Results.Ok(new CaseView(c.CaseNo, c.Name, c.Topic, c.Status.ToString(), a.Source.ToString(), a.MessageCount, Minutes(a.DurationSec),
                c.OpenedAt, c.ClosesAt, c.VotesA + c.VotesB, c.Script, c.Summary, mine,
                mine is not null || own || c.Status == CaseStatus.Closed ? SplitOf(c) : null, own));
        }).Produces<CaseView>();

        // The partner's read-only owner view. Anyone with the link sees it, so the token is long and the owner can turn it off.
        g.MapGet("/shared/{token}", async (string token, AppDbContext db, IMemoryCache cache, CancellationToken ct) =>
        {
            var c = await db.CourtCases.SingleOrDefaultAsync(x => x.ShareToken == token && x.Status != CaseStatus.Removed, ct);
            return c is null ? Results.NotFound() : Results.Ok(await OwnerViewAsync(db, cache, c, forOwner: false, ct));
        }).Produces<OwnerView>();

        var auth = g.MapGroup("").RequireAuthorization();

        auth.MapPost("/cases", async (PostCaseRequest req, ClaimsPrincipal p, AppDbContext db, AnalysisService ai, IBackgroundJobClient jobs,
            IConfiguration cfg, CancellationToken ct) =>
        {
            var name = req.Name?.Trim() ?? "";
            if (name.Length is < 3 or > 60) return Problem(400, "Give the case a name of 3 to 60 characters.");
            if (!Topics.Contains(req.Topic)) return Problem(400, "Choose one of the topics.");
            if (req.Days is not (3 or 7 or 14)) return Problem(400, "Voting stays open for 3, 7 or 14 days.");
            if (!req.PartnerConsent) return Problem(400, "Your partner has to agree before the case goes public.");

            var userId = p.UserId();
            var arg = await db.Arguments.Include(a => a.Result).SingleOrDefaultAsync(a => a.Id == req.ArgumentId && a.OwnerId == userId, ct);
            if (arg is null) return Results.NotFound();
            // A flagged argument (threats, abuse) never goes public, and has no verdict to vote on anyway.
            if (arg.Status != ArgumentStatus.Done || arg.Result?.Verdict is null) return Problem(409, "Only an argument with a verdict can go to the court.");
            if (await db.CourtCases.AnyAsync(c => c.ArgumentId == arg.Id, ct)) return Problem(409, "This argument is already in the court.");

            var plan = await db.Users.Where(u => u.Id == userId).Select(u => u.Plan).SingleAsync(ct);
            var freeCases = cfg.GetValue("Court:FreeOpenCases", 2);
            if (plan == Plan.Free && await db.CourtCases.CountAsync(c => c.OwnerId == userId && c.Status == CaseStatus.Open, ct) >= freeCases)
                return Problem(402, $"Free accounts can have {freeCases} cases in the court at once. Go Pro, or wait for one to close.");

            using (var lease = AnonymiseLimiter.AttemptAcquire(userId))
                if (!lease.IsAcquired) return Problem(429, "That's a lot of tries for one hour. Take a break and post again later.");

            var stored = JsonSerializer.Deserialize<StoredVerdict>(arg.Result.Verdict, JsonSerializerOptions.Web)!;
            var copy = new CourtCopy(arg.Result.Script.Deserialize<List<ScriptLine>>(JsonSerializerOptions.Web)!,
                arg.Result.Summary.Deserialize<Summary>(JsonSerializerOptions.Web)!, stored.Moments);
            AnonymisedCase anon;
            try { anon = await ai.AnonymiseAsync(arg, name, copy, ct); }
            catch (AnalysisRefusedException) { return Problem(422, "We couldn't prepare this argument for the court."); }
            arg.Result.TokensIn += anon.Usage.Input;
            arg.Result.TokensOut += anon.Usage.Output;
            arg.Result.CostUsd += anon.Usage.CostUsd;
            if (anon.NameDetails.Length > 0)
            {
                await db.SaveChangesAsync(ct);
                return Results.Problem(statusCode: 422, detail: $"The name could point to you. Take out: {string.Join(", ", anon.NameDetails)}.",
                    extensions: new Dictionary<string, object?> { ["details"] = anon.NameDetails });
            }

            var now = DateTimeOffset.UtcNow;
            var c = new CourtCase
            {
                ArgumentId = arg.Id, OwnerId = userId, Name = name, Topic = req.Topic!, DurationDays = req.Days,
                PartnerConsentAt = now, OpenedAt = now, ClosesAt = now.AddDays(req.Days), Status = CaseStatus.Open, DailySummary = true,
                Script = JsonSerializer.SerializeToDocument(anon.Copy.Script, JsonSerializerOptions.Web),
                Summary = JsonSerializer.SerializeToDocument(anon.Copy.Summary, JsonSerializerOptions.Web),
                // Numbers only from the scores: their written reasons aren't anonymised and the court doesn't show them.
                Verdict = JsonSerializer.SerializeToDocument(new CaseVerdict(stored.WinRate, new()
                {
                    ["a"] = Numbers(stored.Scores.A), ["b"] = Numbers(stored.Scores.B),
                }, anon.Copy.Moments), JsonSerializerOptions.Web),
            };
            db.CourtCases.Add(c);
            await db.SaveChangesAsync(ct);
            jobs.Schedule<CourtJobs>(j => j.CloseCaseAsync(c.Id, CancellationToken.None), c.ClosesAt);
            return Results.Created($"/api/court/cases/{c.CaseNo}", new CasePosted(c.CaseNo));
        }).RequireAuthorization(AuthEndpoints.VerifiedPolicy).RequireRateLimiting("auth").Produces<CasePosted>(StatusCodes.Status201Created);

        auth.MapPost("/cases/{no:int}/vote", async (int no, VoteRequest req, ClaimsPrincipal p, AppDbContext db, IHubContext<LiveHub> live,
            NotificationService notifications, IConfiguration cfg, CancellationToken ct) =>
        {
            if (req.Choice is not { } choice) return Problem(400, "Vote for Partner A or Partner B.");
            var reasons = (req.Reasons ?? []).Distinct().ToArray();
            if (reasons.Any(r => !Reasons.Contains(r))) return Problem(400, "Pick reasons from: on topic, listening, consistency, respect.");

            var userId = p.UserId();
            var c = await Visible(db, no, ct);
            if (c is null) return Results.NotFound();
            if (c.OwnerId == userId) return Problem(403, "You can't vote on your own case.");
            if (c.Status != CaseStatus.Open) return Problem(409, "Voting on this case has closed.");

            // The vote and the counter change together; a second vote from the same account fails on the primary key.
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                db.Votes.Add(new Vote { CaseId = c.Id, UserId = userId, Choice = choice, Reasons = reasons, CreatedAt = DateTimeOffset.UtcNow });
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException) { return Problem(409, "You've already voted on this case. Votes can't be changed."); }
                await db.CourtCases.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s =>
                {
                    if (choice == Side.A) s.SetProperty(x => x.VotesA, x => x.VotesA + 1);
                    else s.SetProperty(x => x.VotesB, x => x.VotesB + 1);
                }, ct);
                await tx.CommitAsync(ct);
            }
            var now = await db.CourtCases.AsNoTracking().Where(x => x.Id == c.Id).Select(x => new { x.VotesA, x.VotesB }).SingleAsync(ct);
            var split = new Split(now.VotesA, now.VotesB, Pct(now.VotesA, now.VotesB));

            await live.Clients.User(c.OwnerId.ToString()).SendAsync("VotesUpdated", new { caseNo = c.CaseNo, split.VotesA, split.VotesB }, ct);
            var total = split.VotesA + split.VotesB;
            if (Milestones.Contains(total))
            {
                var link = $"/court/{c.CaseNo}/owner";
                await notifications.NotifyAsync(c.OwnerId, NotificationType.CourtVotes, $"Your case reached {total:N0} votes", $"#{c.CaseNo:D4} {c.Name}", link, ct);
                await notifications.EmailAsync(c.OwnerId, s => s.CourtVotes,
                    EmailTemplates.CourtVotes(c.CaseNo, total, split.APct, notifications.Url(link), notifications.Url(NotificationService.SettingsPath)), ct);
            }
            return Results.Ok(split);
        }).RequireRateLimiting("vote").RequireAuthorization(AuthEndpoints.VerifiedPolicy).Produces<Split>();

        auth.MapGet("/cases/{no:int}/result", async (int no, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var userId = p.UserId();
            var c = await Visible(db, no, ct);
            if (c is null) return Results.NotFound();
            var mine = await MyVote(db, c.Id, userId, ct);
            if (mine is null && c.OwnerId != userId && c.Status != CaseStatus.Closed)
                return Problem(403, "Vote first: the result unlocks after you vote.");

            var verdict = c.Verdict.Deserialize<CaseVerdict>(JsonSerializerOptions.Web)!;
            var next = await db.CourtCases.Where(x => x.Status == CaseStatus.Open && x.OwnerId != userId && x.Id != c.Id
                    && !db.Votes.Any(v => v.CaseId == x.Id && v.UserId == userId))
                .OrderByDescending(x => x.OpenedAt).Select(x => new NextCase(x.CaseNo, x.Name)).FirstOrDefaultAsync(ct);
            return Results.Ok(new ResultView(c.CaseNo, c.Name, c.Topic, c.Status.ToString(), SplitOf(c), verdict.WinRate, Agree(c, verdict.WinRate),
                await ReasonsAsync(db, c.Id, ct), KeyMoment(verdict), mine, await StatsAsync(db, userId, ct), next));
        }).Produces<ResultView>();

        auth.MapGet("/me/stats", async (ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await StatsAsync(db, p.UserId(), ct))).Produces<VoterStats>();

        // Three reports hide a case until someone reviews it. Reporting twice counts once.
        auth.MapPost("/cases/{no:int}/report", async (int no, ReportRequest req, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            if (!ReportReasons.Contains(req.Reason)) return Problem(400, "Say why: it identifies someone, harasses, mocks, or other.");
            var userId = p.UserId();
            var c = await Visible(db, no, ct);
            if (c is null) return Results.NotFound();
            if (c.OwnerId == userId) return Problem(403, "To take your own case down, remove it from the court.");
            if (await db.Reports.AnyAsync(r => r.CaseId == c.Id && r.UserId == userId, ct)) return Results.NoContent();
            db.Reports.Add(new Report { CaseId = c.Id, UserId = userId, Reason = req.Reason!, CreatedAt = DateTimeOffset.UtcNow });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.NoContent(); } // the same report, sent twice at once
            if (await db.Reports.CountAsync(r => r.CaseId == c.Id, ct) >= 3)
                await db.CourtCases.Where(x => x.Id == c.Id && x.Status == CaseStatus.Open)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, CaseStatus.Hidden), ct);
            return Results.NoContent();
        }).RequireRateLimiting("vote");

        auth.MapGet("/cases/{no:int}/owner", async (int no, ClaimsPrincipal p, AppDbContext db, IMemoryCache cache, CancellationToken ct) =>
            await Owned(db, no, p.UserId(), ct) is { } c ? Results.Ok(await OwnerViewAsync(db, cache, c, forOwner: true, ct)) : Results.NotFound())
            .Produces<OwnerView>();

        auth.MapPatch("/cases/{no:int}/owner", async (int no, OwnerSettingsRequest req, ClaimsPrincipal p, AppDbContext db, IMemoryCache cache, CancellationToken ct) =>
        {
            var c = await Owned(db, no, p.UserId(), ct);
            if (c is null) return Results.NotFound();
            if (req.DailySummary is { } daily) c.DailySummary = daily;
            // Turning sharing off and on again makes a new link, so an old one that went too far stops working.
            if (req.Sharing is { } sharing) c.ShareToken = !sharing ? null : c.ShareToken ?? NewToken();
            await db.SaveChangesAsync(ct);
            return Results.Ok(await OwnerViewAsync(db, cache, c, forOwner: true, ct));
        }).Produces<OwnerView>();

        // Removing takes the case, its votes and its reports out for good. The argument itself stays.
        auth.MapDelete("/cases/{no:int}/owner", async (int no, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var c = await Owned(db, no, p.UserId(), ct);
            if (c is null) return Results.NotFound();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Votes.Where(v => v.CaseId == c.Id).ExecuteDeleteAsync(ct);
            await db.Reports.Where(r => r.CaseId == c.Id).ExecuteDeleteAsync(ct);
            await db.CourtCases.Where(x => x.Id == c.Id).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }

    record Row(int CaseNo, string Name, string Topic, ArgumentSource Source, int? MessageCount, int? DurationSec,
        DateTimeOffset OpenedAt, DateTimeOffset ClosesAt, int VotesA, int VotesB, bool Own, int Recent, Side? Mine)
    {
        public Split Split => new(VotesA, VotesB, Pct(VotesA, VotesB));
        // A near tie with enough votes to mean something.
        public bool CloseCall => VotesA + VotesB >= 100 && Split.APct is >= 45 and <= 55;
    }

    static Guid? Me(ClaimsPrincipal p) => p.Identity?.IsAuthenticated == true ? p.UserId() : null;

    static int? Minutes(int? seconds) => seconds is { } s ? Math.Max(1, (int)Math.Round(s / 60.0)) : null;

    static int Pct(int a, int b) => a + b == 0 ? 0 : (int)Math.Round(100.0 * a / (a + b));

    static Split SplitOf(CourtCase c) => new(c.VotesA, c.VotesB, Pct(c.VotesA, c.VotesB));

    static Dictionary<string, int> Numbers(PersonScores s) => new()
    {
        ["onTopic"] = s.OnTopic.Score, ["listening"] = s.Listening.Score, ["consistency"] = s.Consistency.Score, ["respect"] = s.Respect.Score,
    };

    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');

    // Open and closed cases are public. Hidden (reported) and removed ones answer 404, the same as one that doesn't exist.
    static Task<CourtCase?> Visible(AppDbContext db, int no, CancellationToken ct) =>
        db.CourtCases.SingleOrDefaultAsync(c => c.CaseNo == no && (c.Status == CaseStatus.Open || c.Status == CaseStatus.Closed), ct);

    static Task<CourtCase?> Owned(AppDbContext db, int no, Guid userId, CancellationToken ct) =>
        db.CourtCases.SingleOrDefaultAsync(c => c.CaseNo == no && c.OwnerId == userId && c.Status != CaseStatus.Removed, ct);

    static Task<Side?> MyVote(AppDbContext db, Guid caseId, Guid? me, CancellationToken ct) =>
        db.Votes.Where(v => v.CaseId == caseId && v.UserId == me).Select(v => (Side?)v.Choice).FirstOrDefaultAsync(ct);

    static Side? CrowdSide(int a, int b) => a == b ? null : a > b ? Side.A : Side.B;
    static Side? AiSide(WinRateResult w) => w.Draw ? null : w.A > w.B ? Side.A : Side.B;

    // A draw from the AI agrees with a crowd that is close to half and half; no votes yet means nothing to compare.
    static bool? Agree(CourtCase c, WinRateResult ai) =>
        c.VotesA + c.VotesB == 0 ? null : AiSide(ai) is { } side ? CrowdSide(c.VotesA, c.VotesB) == side : Pct(c.VotesA, c.VotesB) is >= 45 and <= 55;

    // The moment that hurt the losing side most is the one that decided it; the first one when it was a draw.
    static Moment? KeyMoment(CaseVerdict v) =>
        AiSide(v.WinRate) is { } winner && v.Moments.FirstOrDefault(m => m.Speaker != winner.ToString()) is { } m ? m : v.Moments.FirstOrDefault();

    // Share of voters who picked each reason; they could pick several, so the shares add up to more than 100.
    static async Task<List<ReasonShare>> ReasonsAsync(AppDbContext db, Guid caseId, CancellationToken ct)
    {
        var picked = await db.Votes.Where(v => v.CaseId == caseId).Select(v => v.Reasons).ToListAsync(ct);
        return [.. Reasons.Select(r => new ReasonShare(r, picked.Count == 0 ? 0 : (int)Math.Round(100.0 * picked.Count(x => x.Contains(r)) / picked.Count)))
            .OrderByDescending(r => r.Pct)];
    }

    // Agreement with the crowd as it stands now (the final split once closed) and with the AI, over every vote cast.
    static async Task<VoterStats> StatsAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var votes = await db.Votes.Where(v => v.UserId == userId)
            .Join(db.CourtCases, v => v.CaseId, c => c.Id, (v, c) => new { v.Choice, c.VotesA, c.VotesB, c.Verdict }).ToListAsync(ct);
        return new VoterStats(votes.Count,
            votes.Count(v => CrowdSide(v.VotesA, v.VotesB) == v.Choice),
            votes.Count(v => AiSide(v.Verdict.Deserialize<CaseVerdict>(JsonSerializerOptions.Web)!.WinRate) == v.Choice));
    }

    static async Task<OwnerView> OwnerViewAsync(AppDbContext db, IMemoryCache cache, CourtCase c, bool forOwner, CancellationToken ct)
    {
        var verdict = c.Verdict.Deserialize<CaseVerdict>(JsonSerializerOptions.Web)!;
        var names = await db.Arguments.IgnoreQueryFilters().Where(a => a.Id == c.ArgumentId).Select(a => new { a.SpeakerAName, a.SpeakerBName }).SingleAsync(ct);
        var hourAgo = DateTimeOffset.UtcNow.AddHours(-1);
        var lastHour = await db.Votes.CountAsync(v => v.CaseId == c.Id && v.CreatedAt >= hourAgo, ct);
        var (hourly, step) = await cache.GetOrCreateAsync(("hourly", c.Id), e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return HourlyAsync(db, c, ct);
        });
        return new OwnerView(c.CaseNo, c.Name, c.Topic, c.Status.ToString(), c.OpenedAt, c.ClosesAt, SplitOf(c), lastHour, verdict.WinRate,
            Agree(c, verdict.WinRate), hourly, step, await ReasonsAsync(db, c.Id, ct), names.SpeakerAName, names.SpeakerBName,
            c.DailySummary, forOwner ? c.ShareToken : null);
    }

    // Partner A's share of all votes so far, at the end of each hour since posting (null before the first vote).
    // A long case is drawn in bigger steps, so the chart never has more than 48 points.
    static async Task<(List<int?>, int)> HourlyAsync(AppDbContext db, CourtCase c, CancellationToken ct)
    {
        var votes = await db.Votes.Where(v => v.CaseId == c.Id).OrderBy(v => v.CreatedAt).Select(v => new { v.CreatedAt, v.Choice }).ToListAsync(ct);
        var until = DateTimeOffset.UtcNow < c.ClosesAt ? DateTimeOffset.UtcNow : c.ClosesAt;
        var hours = Math.Max(1, (int)Math.Ceiling((until - c.OpenedAt).TotalHours));
        var step = (int)Math.Ceiling(hours / 48.0);
        var points = new List<int?>();
        for (var end = step; end < hours + step; end += step)
        {
            var upTo = votes.TakeWhile(v => v.CreatedAt <= c.OpenedAt.AddHours(end)).ToList();
            points.Add(upTo.Count == 0 ? null : Pct(upTo.Count(v => v.Choice == Side.A), upTo.Count(v => v.Choice == Side.B)));
        }
        return (points, step);
    }
}
