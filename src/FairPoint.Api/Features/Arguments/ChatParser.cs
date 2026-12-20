using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FairPoint.Api.Features.Arguments;

// Sender is null when the text has no names and the user has to say who wrote each line.
// At is the time as the export shows it: WhatsApp gives no time zone, Messenger gives UTC.
public record ChatMessage(string? Sender, string Text, DateTime? At = null);

public record ParsedChat(string Format, string[] Senders, List<ChatMessage> Messages);

// The message is safe to show to the user and never contains chat text.
public class ChatException(string message) : Exception(message);

// Nothing here is stored or logged: the raw text is gone when the request ends.
public static partial class ChatParser
{
    public const int MaxCharacters = 50_000;
    // Dates and names make a file much longer than its messages. Also stops a zip that unpacks to gigabytes.
    const int MaxFileCharacters = 2_000_000;

    const string Date = @"\d{1,4}[./-] ?\d{1,2}(?:[./-] ?\d{2,4})?\.?";
    const string Time = @"\d{1,2}[:.]\d{2}(?:[:.]\d{2})?(?: ?[ap]\.? ?m\.?)?";

    // Android: "31.12.2023, 21:41 - Ana: hi". iPhone: "[31.12.2023, 21:41:05] Ana: hi". Copied from WhatsApp Web: "[21:41, 31.12.2023] Ana: hi".
    [GeneratedRegex($@"^\u200E?(?:\[(?:(?<d>{Date}),? (?<t>{Time})|(?<t>{Time}),? (?<d>{Date}))\]:? |(?<d>{Date}),? (?<t>{Time}) - )(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    [GeneratedRegex(@"^(?<name>[^:]{1,100}):(?: (?<text>.*))?$")]
    private static partial Regex NameAndText();

    // "Ana: hi" with no date. Needs the space, so links don't count as names.
    [GeneratedRegex(@"^(?<name>[^:\d][^:]{0,39}): (?<text>.+)$")]
    private static partial Regex NamedLine();

    // "<Media omitted>" in any language, maybe with a caption after it, "IMG-1.jpg (file attached)",
    // and WhatsApp's own notes, which start with an invisible U+200E.
    [GeneratedRegex(@"^(?:\u200E.*$|\S+\.\w{2,4} \([^()]+\)$|<[^<>]+>(?: |$))")]
    private static partial Regex NotText();

    [GeneratedRegex(@"(?:\u200E<[^<>]*>|<This message was edited>)$")]
    private static partial Regex EditedMark();

    public static async Task<string> ReadFileAsync(IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return await ReadTextAsync(stream, ct);
        try
        {
            // Only the chat text is unpacked, in memory. Photos and voice notes in the zip are never opened.
            using var zip = new ZipArchive(stream);
            var texts = zip.Entries.Where(e => !e.FullName.StartsWith("__MACOSX") && Path.GetExtension(e.Name).ToLowerInvariant() is ".txt" or ".json").ToList();
            var chats = texts.Where(e => e.Name == "_chat.txt" || e.Name.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase)).ToList();
            if (chats.Count == 0) chats = texts;
            if (chats.Count == 0) throw new ChatException("There is no chat in this zip. Export the chat again, without media.");
            if (chats.Count > 1) throw new ChatException("This zip has more than one chat. Unpack it and upload only the file with your argument.");
            await using var entry = chats[0].Open();
            return await ReadTextAsync(entry, ct);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or NotSupportedException) // a tiny file fails on seeking
        {
            throw new ChatException("We couldn't open this zip. Export the chat again, or paste the text.");
        }
    }

    static async Task<string> ReadTextAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var buffer = new char[16_384];
        for (int n; (n = await reader.ReadAsync(buffer, ct)) > 0;)
        {
            text.Append(buffer, 0, n);
            if (text.Length > MaxFileCharacters) throw new ChatException("This chat is too long. Paste only the argument itself.");
        }
        return text.ToString();
    }

    public static ParsedChat Parse(string text)
    {
        // Phones put non-breaking spaces and invisible direction marks around times and names.
        var clean = InvisibleMarks().Replace(text, "").Replace('\u202F', ' ').Replace('\u00A0', ' ');
        var chat = clean.TrimStart().StartsWith('{') ? ParseMessenger(text) : ParseLines(clean.Split('\n').Select(l => l.TrimEnd()).ToList());
        Check(chat.Messages, named: chat.Senders.Length > 0);
        return chat;
    }

    [GeneratedRegex(@"[\uFEFF\u202A-\u202E\u2066-\u2069]")]
    private static partial Regex InvisibleMarks();

    // Also run on the list the browser sends back, which the user may have edited.
    public static void Check(List<ChatMessage> messages, bool named = true)
    {
        if (messages.Count == 0) throw new ChatException("We couldn't find any messages in this chat.");
        if (messages.Any(m => string.IsNullOrWhiteSpace(m.Text))) throw new ChatException("A message can't be empty.");
        var length = messages.Sum(m => (long)m.Text.Length);
        if (length > MaxCharacters)
            throw new ChatException(string.Create(CultureInfo.InvariantCulture, $"This chat has {length:N0} characters and the limit is {MaxCharacters:N0}. Keep only the argument itself."));
        if (!named) return;

        if (messages.Any(m => string.IsNullOrWhiteSpace(m.Sender) || m.Sender.Length > 100)) throw new ChatException("Mark who wrote each message.");
        var senders = Senders(messages);
        if (senders.Length > 2) throw new ChatException($"This is a group chat with {senders.Length} people. FairPoint works with exactly two.");
        if (senders.Length < 2) throw new ChatException("Only one person writes in this chat. FairPoint needs messages from both of you.");
    }

    // In order of first message.
    public static string[] Senders(List<ChatMessage> messages) => messages.Select(m => m.Sender).OfType<string>().Distinct().ToArray();

    // A message still being read. Its lines are joined once at the end: gluing them on one by one copies the whole
    // message every time, and a file of empty lines would keep the server busy for hours.
    sealed record Draft(string Sender, DateTime? At, List<string> Lines)
    {
        public string Text => string.Join('\n', Lines);
    }

    static ParsedChat ParseLines(List<string> lines)
    {
        var headers = lines.Select(l => Header().Match(l)).ToList();
        var first = lines.FindIndex(l => l.Length > 0);
        // One stray date in the middle of plain text is not an export.
        if (first >= 0 && (headers[first].Success || headers.Count(h => h.Success) > 1)) return ParseWhatsApp(lines, headers);

        var named = new List<Draft>();
        foreach (var line in lines.Where(l => l.Length > 0))
            if (NamedLine().Match(line) is { Success: true } m) named.Add(new(m.Groups["name"].Value.Trim(), null, [m.Groups["text"].Value.Trim()]));
            else if (named.Count > 0) named[^1].Lines.Add(line);
            else break;
        // With any other number of "names" it's more likely that colons in the text fooled us, so the user assigns the lines.
        var messages = named.Select(d => new ChatMessage(d.Sender, d.Text)).ToList();
        if (Senders(messages) is { Length: 2 } senders) return new("names", senders, messages);

        return new("lines", [], lines.Where(l => l.Length > 0).Select(l => new ChatMessage(null, l.Trim())).ToList());
    }

    static ParsedChat ParseWhatsApp(List<string> lines, List<Match> headers)
    {
        var stamps = headers.Where(h => h.Success).Select(h => (Date: h.Groups["d"].Value, Time: h.Groups["t"].Value)).ToList();
        // 03/04 is March or April depending on the phone. Take the reading with the fewest impossible dates and jumps back in time;
        // on a tie, AM/PM suggests the American order.
        bool[] orders = stamps.Any(s => s.Time.Contains('m', StringComparison.OrdinalIgnoreCase)) ? [false, true] : [true, false];
        var dayFirst = orders.MinBy(o =>
        {
            var times = stamps.Select(s => Stamp(s.Date, s.Time, o)).ToList();
            return times.Where((t, i) => t is null || i > 0 && t < times[i - 1]).Count();
        });

        var drafts = new List<Draft>();
        var open = false; // false after a system note, so its extra lines aren't added to someone's message
        for (var i = 0; i < lines.Count; i++)
        {
            if (headers[i].Success)
            {
                var m = NameAndText().Match(headers[i].Groups["rest"].Value);
                // "~ Ana" is how an iPhone shows someone who isn't in the contacts.
                if (open = m.Success)
                    drafts.Add(new(m.Groups["name"].Value.Trim(' ', '~', '\u200E'), Stamp(headers[i].Groups["d"].Value, headers[i].Groups["t"].Value, dayFirst), [m.Groups["text"].Value]));
            }
            else if (open) drafts[^1].Lines.Add(lines[i]);
        }

        var messages = drafts.Select(d => new ChatMessage(d.Sender, CleanText(d.Text), d.At)).Where(m => m.Text.Length > 0 && m.Sender!.Length > 0).ToList();
        return new("whatsapp", Senders(messages), messages);
    }

    // A photo's caption can follow on the same line or the next ones, so only the marker goes.
    static string CleanText(string text)
    {
        var parts = text.Split('\n', 2);
        parts[0] = NotText().Replace(parts[0], "");
        return EditedMark().Replace(string.Join('\n', parts), "").Replace("\u200E", "").Trim();
    }

    static DateTime? Stamp(string date, string time, bool dayFirst)
    {
        var d = Numbers(date);
        var t = Numbers(time);
        if (d.Length != 3) return null; // copied messages may have no year
        var (year, month, day) = d[0] > 999 ? (d[0], d[1], d[2]) : dayFirst ? (d[2], d[1], d[0]) : (d[2], d[0], d[1]);
        if (year < 100) year += 2000;
        var hour = t[0];
        if (time.Contains('p', StringComparison.OrdinalIgnoreCase) && hour < 12) hour += 12;
        if (time.Contains('a', StringComparison.OrdinalIgnoreCase) && hour == 12) hour = 0;
        return DateTime.TryParseExact($"{year:0000}-{month:00}-{day:00} {hour:00}:{t[1]:00}:{t.ElementAtOrDefault(2):00}", "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
    }

    static int[] Numbers(string s) => s.Split(['.', '/', '-', ':', ' '], StringSplitOptions.RemoveEmptyEntries)
        .Where(p => p.All(char.IsAsciiDigit)).Select(int.Parse).ToArray();

    // Facebook's "Download your information" (sender_name, content, timestamp_ms, broken encoding) and the download for
    // encrypted chats (senderName, text, timestamp), which is undocumented and was checked on a real export in December 2026.
    static ParsedChat ParseMessenger(string json)
    {
        var messages = new List<ChatMessage>();
        try
        {
            using var doc = JsonDocument.Parse(json.Trim('\uFEFF', ' ', '\r', '\n', '\t'));
            foreach (var m in doc.RootElement.GetProperty("messages").EnumerateArray())
            {
                var old = Text(m, "sender_name") is not null;
                if (Text(m, old ? "sender_name" : "senderName") is not { } sender) continue;
                if (Text(m, old ? "content" : "text") is not { } text || string.IsNullOrWhiteSpace(text)) continue; // photo, sticker, unsent
                if (old) (sender, text) = (FixEncoding(sender), FixEncoding(text));
                DateTime? at = m.TryGetProperty("timestamp_ms", out var ms) || m.TryGetProperty("timestamp", out ms)
                    ? DateTime.SpecifyKind(DateTime.UnixEpoch.AddMilliseconds(ms.GetInt64()), DateTimeKind.Unspecified) : null;
                messages.Add(new(sender.Trim(), text.Trim(), at));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            throw new ChatException("We couldn't read this file. Upload a WhatsApp or Messenger export, or paste the text.");
        }
        messages = messages.OrderBy(m => m.At).ToList(); // Facebook puts the newest first
        return new("messenger", Senders(messages), messages);
    }

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    // Facebook writes every UTF-8 byte as its own character, so "ż" arrives as "Å¼". Text that isn't broken that way is left alone.
    static string FixEncoding(string s)
    {
        if (s.Any(c => c > 0xFF)) return s;
        try { return StrictUtf8.GetString(Encoding.Latin1.GetBytes(s)); }
        catch (DecoderFallbackException) { return s; }
    }
}
