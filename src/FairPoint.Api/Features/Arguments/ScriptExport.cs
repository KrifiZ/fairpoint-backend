using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FairPoint.Api.Data;
using FairPoint.Api.Domain;
using FairPoint.Api.Features.Processing;
using Microsoft.EntityFrameworkCore;
using static FairPoint.Api.Common.EndpointHelpers;

namespace FairPoint.Api.Features.Arguments;

// Pro: the script as a text file. A PDF is the frontend's print page, saved as PDF by the browser: no PDF library
// (QuestPDF is free only under a revenue cap, and needs Skia and fonts on the server) and Polish letters just work.
public static class ScriptExport
{
    public static void MapScriptExport(this RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/script.txt", async (Guid id, ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var userId = p.UserId();
            var arg = await db.Arguments.Include(a => a.Result).SingleOrDefaultAsync(a => a.Id == id && a.OwnerId == userId, ct);
            if (arg is null) return Results.NotFound();
            if (await db.Users.Where(u => u.Id == userId).Select(u => u.Plan).SingleAsync(ct) != Plan.Pro)
                return Problem(403, "Script downloads are part of Pro.");
            // A flagged argument shows support resources instead of its script, so there's nothing to download.
            if (arg.Status != ArgumentStatus.Done || arg.Result?.Verdict is null) return Problem(409, "There's no script to download for this argument.");

            var name = arg.Title ?? $"{arg.SpeakerAName} vs {arg.SpeakerBName}";
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Text(arg, name))).ToArray(),
                "text/plain; charset=utf-8", $"fairpoint-{Slug(name)}.txt");
        });
    }

    public static string Text(Argument arg, string name)
    {
        string Who(string speaker) => speaker == "A" ? arg.SpeakerAName : arg.SpeakerBName;
        var summary = arg.Result!.Summary.Deserialize<Summary>(JsonSerializerOptions.Web)!;
        var script = arg.Result.Script.Deserialize<List<ScriptLine>>(JsonSerializerOptions.Web)!;
        var win = arg.Result.Verdict!.RootElement.GetProperty("winRate");
        var (a, b, draw) = (win.GetProperty("a").GetInt32(), win.GetProperty("b").GetInt32(), win.GetProperty("draw").GetBoolean());

        var s = new StringBuilder();
        s.AppendLine(name).AppendLine($"{arg.CreatedAt.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)} · FairPoint").AppendLine();
        s.AppendLine("SUMMARY").AppendLine($"Topic: {summary.Topic}")
            .AppendLine($"{arg.SpeakerAName}: {summary.PositionA}").AppendLine($"{arg.SpeakerBName}: {summary.PositionB}")
            .AppendLine($"Outcome: {summary.Outcome}").AppendLine();
        s.AppendLine("SCRIPT");
        foreach (var line in script) s.AppendLine($"{Who(line.Speaker)}: {line.Text}");
        s.AppendLine().AppendLine("VERDICT")
            .AppendLine(draw ? $"A draw: {arg.SpeakerAName} {a}%, {arg.SpeakerBName} {b}%." : $"{(a > b ? arg.SpeakerAName : arg.SpeakerBName)} argued fairer: {arg.SpeakerAName} {a}%, {arg.SpeakerBName} {b}%.");
        return s.ToString();
    }

    // Letters and digits for the file name, so it works on every system.
    static string Slug(string name)
    {
        var slug = new string([.. name.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        slug = slug.Trim('-');
        return slug.Length == 0 ? "script" : slug[..Math.Min(slug.Length, 50)].Trim('-');
    }
}
