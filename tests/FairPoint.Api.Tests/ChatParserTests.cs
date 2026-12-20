using FairPoint.Api.Features.Arguments;

namespace FairPoint.Api.Tests;

// All chats here are made up, in the layouts WhatsApp and Messenger use.
public class ChatParserTests
{
    static string Show(ParsedChat c) => string.Join(" | ", c.Messages.Select(m => $"{m.At:yyyy-MM-dd HH:mm} {m.Sender}: {m.Text}"));

    [Theory]
    [InlineData("31.12.2023, 21:41 - Ana: Hej\n31.12.2023, 21:42 - Leo: No hej")]                          // Android, Polish
    [InlineData("31.12.23, 21:41 - Ana: Hej\r\n31.12.23, 21:42 - Leo: No hej\r\n")]                        // Android, German, Windows line ends
    [InlineData("12/31/23, 9:41\u202FPM - Ana: Hej\n12/31/23, 9:42\u202FPM - Leo: No hej")]               // Android, American
    [InlineData("31/12/23, 9:41 p.\u00A0m. - Ana: Hej\n31/12/23, 9:42 p.\u00A0m. - Leo: No hej")]         // Android, Spanish
    [InlineData("2023-12-31, 21:41 - Ana: Hej\n2023-12-31, 21:42 - Leo: No hej")]                          // Android, ISO
    [InlineData("\uFEFF[31.12.2023, 21:41:05] Ana: Hej\n[31.12.2023, 21:42:10] ~\u00A0Leo: No hej")]      // iPhone
    [InlineData("[12/31/23, 9:41:05\u202FPM] Ana: Hej\n\u200E[12/31/23, 9:42:10\u202FPM] Leo: No hej")]   // iPhone, American
    [InlineData("[21:41, 31.12.2023] Ana: Hej\n[21:42, 31.12.2023] Leo: No hej")]                          // copied from WhatsApp Web
    public void ReadsEveryWhatsAppLayout(string text)
    {
        var chat = ChatParser.Parse(text);
        Assert.Equal("whatsapp", chat.Format);
        Assert.Equal(["Ana", "Leo"], chat.Senders);
        Assert.Equal("2023-12-31 21:41 Ana: Hej | 2023-12-31 21:42 Leo: No hej", Show(chat));
    }

    [Fact]
    public void DropsMediaAndSystemNotesButKeepsLongMessagesAndCaptions()
    {
        var chat = ChatParser.Parse("""
            31.12.2023, 21:40 - Wiadomości i połączenia są w pełni szyfrowane.
            druga linia komunikatu
            31.12.2023, 21:41 - Ana: Pierwsza linia

            trzecia: z dwukropkiem
            31.12.2023, 21:42 - Leo: <Pominięto multimedia>
            31.12.2023, 21:43 - Leo: IMG-1.jpg (plik dołączony)
            podpis zdjęcia
            31.12.2023, 21:44 - Ana: OK <This message was edited>
            """.Replace("\r", "") + "\n[31.12.2023, 21:45:00] Leo: \u200Eobraz pominięto");
        Assert.Equal("2023-12-31 21:41 Ana: Pierwsza linia\n\ntrzecia: z dwukropkiem | 2023-12-31 21:43 Leo: podpis zdjęcia | 2023-12-31 21:44 Ana: OK", Show(chat));
    }

    [Fact]
    public void KeepsACaptionNextToTheMediaMarkerAndSkipsANoteWithoutADate() =>
        Assert.Equal("2023-12-31 21:41 Ana: ładne | 2023-12-31 21:42 Leo: <3 dzięki", Show(ChatParser.Parse(
            "Wiadomości są szyfrowane.\n[12/31/23, 9:41:05 PM] Ana: <pominięto obraz> ładne\n[12/31/23, 9:42:00 PM] Leo: <3 dzięki\n[12/31/23, 9:43:00 PM] Leo: <pominięto obraz>")));

    [Theory]
    [InlineData("31 grudnia 2023")]
    [InlineData("December 31, 2023")]
    [InlineData("31. Dezember 2023")]
    [InlineData("31 de diciembre de 2023")]
    public void ReadsMarkdownFromWhatsAppForWindows(string day)
    {
        var chat = ChatParser.Parse($"""
            # Czat: Leo
            Data eksportu: 2 stycznia 2024 10:00

            ---

            ## {day}

            [21:41] **Ana:** Hej

            druga linia

            [21:42] **Leo:** [Zdjęcie]

            [21:43] **Leo:** [Zdjęcie] podpis

            ---

            ## 1 stycznia 2024

            [9:05] **Ana:**
            > _Leo: podpis_
            No hej
            """);
        Assert.Equal(("whatsapp", "2023-12-31 21:41 Ana: Hej\n\ndruga linia | 2023-12-31 21:43 Leo: podpis | 2024-01-01 09:05 Ana: No hej"), (chat.Format, Show(chat)));
    }

    [Fact]
    public void AHugeFileOfEmptyLinesIsReadQuickly()
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2, ChatParser.Parse($"1.1.2024, 10:00 - Ana: a{new string('\n', 1_900_000)}1.1.2024, 10:01 - Leo: b").Messages.Count);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"took {time.Elapsed}");
    }

    [Theory]
    [InlineData("03/04/24, 10:00 - Ana: a\n15/04/24, 10:00 - Leo: b", "2024-04-03")] // the 15th can only be a day
    [InlineData("03/04/24, 10:00 - Ana: a\n03/15/24, 10:00 - Leo: b", "2024-03-04")]
    [InlineData("05/04/24, 10:00 - Ana: a\n02/05/24, 10:00 - Leo: b", "2024-04-05")] // the other order would go back in time
    [InlineData("04/05/24, 10:00 - Ana: a\n05/02/24, 10:00 - Leo: b", "2024-04-05")]
    [InlineData("03/04/24, 10:00 AM - Ana: a\n03/04/24, 10:01 AM - Leo: b", "2024-03-04")]
    public void WorksOutWhetherTheDayOrTheMonthComesFirst(string text, string firstDay) =>
        Assert.Equal(firstDay, $"{ChatParser.Parse(text).Messages[0].At:yyyy-MM-dd}");

    [Theory]
    [InlineData("""{"participants":[{"name":"Ana"},{"name":"Micha\u00c5\u0082"}],"messages":[{"sender_name":"Micha\u00c5\u0082","timestamp_ms":1704058920000,"content":"\u00c5\u00bbart?"},{"sender_name":"Ana","timestamp_ms":1704058890000,"photos":[]},{"sender_name":"Ana","timestamp_ms":1704058860000,"content":"Hej"}]}""")]
    [InlineData("""{"participants":["Ana","Michał"],"threadName":"Michał_1","messages":[{"isUnsent":false,"media":[],"messageId":"1","reactions":[],"senderName":"Ana","text":"Hej","timestamp":1704058860000,"type":"text"},{"isUnsent":false,"media":[{"uri":"./media/1.jpg"}],"messageId":"2","reactions":[],"senderName":"Ana","text":"","timestamp":1704058890000,"type":"media"},{"isUnsent":false,"media":[],"messageId":"3","reactions":[{"actor":"Ana","reaction":"x"}],"senderName":"Michał","text":"Żart?","timestamp":1704058920000,"type":"text"}]}""")]
    public void ReadsMessengerOldestFirstAndRepairsPolishLetters(string json)
    {
        var chat = ChatParser.Parse(json);
        Assert.Equal(("messenger", "2023-12-31 21:41 Ana: Hej | 2023-12-31 21:42 Michał: Żart?"), (chat.Format, Show(chat)));
    }

    [Fact]
    public void ReadsNamesWithoutDatesAndLeavesPlainLinesForTheUser()
    {
        var named = ChatParser.Parse("Ana: Hej\nzobacz https://example.com\n\nLeo: No hej");
        Assert.Equal(("names", " Ana: Hej\nzobacz https://example.com |  Leo: No hej"), (named.Format, Show(named)));

        foreach (var text in (string[])["Hej\n\nNo hej", "Ana: Hej\nNo hej", "Ana: a\nLeo: b\nUwaga: c"])
        {
            var plain = ChatParser.Parse(text);
            Assert.Equal("lines", plain.Format);
            Assert.Empty(plain.Senders);
            Assert.All(plain.Messages, m => Assert.Null(m.Sender));
            Assert.Equal(text.Split('\n').Count(l => l != ""), plain.Messages.Count);
        }
    }

    [Theory]
    [InlineData("", "couldn't find any messages")]
    [InlineData("1.1.2024, 10:00 - Ana: a\n1.1.2024, 10:01 - Leo: b\n1.1.2024, 10:02 - Ola: c", "group chat with 3 people")]
    [InlineData("1.1.2024, 10:00 - Ana: a\n1.1.2024, 10:01 - Ana: b", "Only one person")]
    [InlineData("{\"messages\":{\"written\":1000},\"threads\":{\"total\":12}}", "couldn't read this file")] // the report next to Messenger chats
    [InlineData("{ not json", "couldn't read this file")]
    [InlineData("{\"messages\":[{\"sender_name\":\"Ana\",\"content\":\"a\",\"timestamp_ms\":9999999999999999}]}", "couldn't read this file")]
    public void ExplainsWhatIsWrong(string text, string expected) =>
        Assert.Contains(expected, Assert.Throws<ChatException>(() => ChatParser.Parse(text)).Message);

    [Fact]
    public void AllowsFiftyThousandCharactersAndNoMore()
    {
        Assert.Equal(2, ChatParser.Parse($"Ana: {new string('x', 25_000)}\nLeo: {new string('x', 25_000)}").Messages.Count);
        var e = Assert.Throws<ChatException>(() => ChatParser.Parse($"Ana: {new string('x', 25_000)}\nLeo: {new string('x', 25_001)}"));
        Assert.Contains("50,001 characters and the limit is 50,000", e.Message);
    }
}
