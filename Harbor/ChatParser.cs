using System.Text.RegularExpressions;

namespace Harbor;

public static class ChatParser
{
    private const char LtrMark = '‎';
    // Groups: a, sep, b, c, hour, min, sec, ampm, sender, msg
    private const string DatePat = @"(?<a>\d{1,4})(?<sep>[./-])(?<b>\d{1,2})[./-](?<c>\d{1,4})";
    private const string TimePat = @"(?<hour>\d{1,2}):(?<min>\d{2})(?::(?<sec>\d{2}))?(?:[ \u202F\u00A0]?(?<ampm>[AaPp])\.?[Mm]\.?)?";

    // iOS: [date[,] time] Sender: message
    private static readonly Regex IosHeader =
        new($@"^\u200E?\[{DatePat},? {TimePat}\] (?<sender>.+?): (?<msg>.*)$");
    // Android: date[,] time - Sender: message   (no "Sender: " → system message)
    private static readonly Regex AndroidHeader =
        new($@"^{DatePat},? {TimePat} - (?<sender>.+?)(?:: (?<msg>.*))?$");

    private static readonly Regex OmittedPlaceholder = new(
        "^(?:<Media omitted>|<Medya dahil edilmedi>|<Без медиафайлов>)$", RegexOptions.IgnoreCase);

    // iOS only, always behind an LTR mark; without it the same words are a normal message
    private static readonly Regex OmittedMedia = new(
        @"^\S+(?: \S+)? (?:omitted|dahil edilmedi|отсутствует|опущен[аоы]?)$", RegexOptions.IgnoreCase);

    private record Header(int A, int B, int C, int ADigits, string Sep,
                          int Hour, int Minute, int Second, char? AmPm,
                          string Sender, string? Message);

    private enum DateOrder { Dmy, Mdy, Ymd }

    private static Header? MatchHeader(string line)
    {
        var m = IosHeader.Match(line);
        if (!m.Success) m = AndroidHeader.Match(line);
        if (!m.Success) return null;

        int Int(string g) => m.Groups[g].Success && int.TryParse(m.Groups[g].Value, out var v) ? v : 0;
        var ampm = m.Groups["ampm"].Success ? char.ToLowerInvariant(m.Groups["ampm"].Value[0]) : (char?)null;
        return new Header(
            Int("a"), Int("b"), Int("c"), m.Groups["a"].Value.Length, m.Groups["sep"].Value,
            Int("hour"), Int("min"), Int("sec"), ampm,
            m.Groups["sender"].Value,
            m.Groups["msg"].Success ? m.Groups["msg"].Value : null);
    }

    // Decide day/month order once per chat: a single unambiguous date settles it.
    private static DateOrder DetectOrder(List<Header> headers)
    {
        if (headers.Any(h => h.ADigits == 4)) return DateOrder.Ymd;
        if (headers.Any(h => h.A > 12)) return DateOrder.Dmy;
        if (headers.Any(h => h.B > 12)) return DateOrder.Mdy;
        return headers.Any(h => h.Sep == "/" && h.AmPm is not null) ? DateOrder.Mdy : DateOrder.Dmy;
    }

    private static DateTime? MakeDate(Header h, DateOrder order)
    {
        var (day, month, year) = order switch
        {
            DateOrder.Dmy => (h.A, h.B, h.C),
            DateOrder.Mdy => (h.B, h.A, h.C),
            _             => (h.C, h.B, h.A),
        };
        if (year < 100) year += 2000;
        var hour = h.Hour;
        if (h.AmPm is { } ap)
        {
            if (hour is < 1 or > 12) return null;
            hour = hour % 12 + (ap == 'p' ? 12 : 0);
        }
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || h.Minute > 59 || h.Second > 59) return null;
        return new DateTime(year, month, day, hour, h.Minute, h.Second);
    }

    public static ParsedChat Parse(string text, string chatName)
    {
        var lines = text.Split('\n')
            .Select(l => l.TrimEnd('\r', '\n'))
            .Where(l => l.Length > 0)
            .Select(l => (Text: l, Header: MatchHeader(l)))
            .ToList();

        var order = DetectOrder(lines.Where(l => l.Header is not null).Select(l => l.Header!).ToList());

        var messages = new List<ChatMessage>();
        var seenSenders = new List<string>();

        DateTime pendingDate = default;
        string pendingSender = "";
        List<string>? pendingLines = null;

        void Flush()
        {
            if (pendingLines is null) return;
            var content = ParseContent(string.Join("\n", pendingLines));
            if (content is not MessageContent.System && !seenSenders.Contains(pendingSender))
                seenSenders.Add(pendingSender);
            messages.Add(new ChatMessage(pendingDate, pendingSender, content));
            pendingLines = null;
        }

        foreach (var (lineText, header) in lines)
        {
            if (header is not null && MakeDate(header, order) is { } date)
            {
                Flush();
                pendingDate   = date;
                pendingSender = header.Message is null ? "" : header.Sender;
                pendingLines  = [header.Message ?? LtrMark + header.Sender];
            }
            else if (pendingLines is not null)
            {
                // Continuation line of a multi-line message
                pendingLines.Add(lineText.TrimStart(LtrMark));
            }
        }
        Flush();

        return new ParsedChat(messages, seenSenders, chatName);
    }

    private static MessageContent ParseContent(string raw)
    {
        foreach (var line in raw.Split('\n'))
            if (ExtractMediaFilename(line) is { } fn)
                return new MessageContent.Media(fn, GetMediaType(fn));

        var stripped = raw.TrimStart(LtrMark);

        // Exported "without media": no file to show, render as an empty message
        var startsWithLtr = raw.StartsWith(LtrMark);
        if (OmittedPlaceholder.IsMatch(stripped) || (startsWithLtr && OmittedMedia.IsMatch(stripped)))
            return new MessageContent.Text("");

        if (startsWithLtr)
        {
            // Shared location: "Konum: https://maps.google.com/?q=…"
            if (stripped.Contains("https://maps.google.com/?q=")) return new MessageContent.Text(stripped);
            return new MessageContent.System(stripped);
        }

        return new MessageContent.Text(raw);
    }

    private static string? ExtractMediaFilename(string line)
    {
        var s = line.TrimStart(LtrMark);

        // Android: "filename.ext (file attached)" in EN / AZ / TR / RU
        foreach (var suf in new[] { " (file attached)", " (fayl əlavə olunub)", " (dosya ekli)", " (файл добавлен)" })
        {
            if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
            {
                var name = s[..^suf.Length];
                if (!string.IsNullOrEmpty(Path.GetExtension(name))) return name;
            }
        }

        var openIdx  = s.LastIndexOf('<');
        var closeIdx = s.LastIndexOf('>');
        if (openIdx < 0 || closeIdx < 0 || openIdx >= closeIdx) return null;

        var inner = s[(openIdx + 1)..closeIdx].Trim();

        string filename;
        var label = Regex.Match(inner, "^[^:.]+: ");
        if (label.Success)
        {
            // iOS, label first in any language: <attached: filename.ext>, <прикреплено: filename.ext>
            filename = inner[label.Length..].Trim();
        }
        else
        {
            // iOS format: <filename.ext omitted>
            var parts = inner.Split(' ');
            if (parts.Length < 2) return null;
            filename = string.Join(" ", parts[..^1]);
        }

        var ext = Path.GetExtension(filename);
        if (string.IsNullOrEmpty(ext) || string.IsNullOrEmpty(filename)) return null;
        return filename;
    }

    private static MediaType GetMediaType(string filename)
    {
        var ext = Path.GetExtension(filename).ToLowerInvariant().TrimStart('.');
        return ext switch
        {
            "jpg" or "jpeg" or "png" or "gif" or "webp" or "heic" or "heif" => MediaType.Image,
            "mp4" or "mov" or "avi" or "m4v" or "3gp"                       => MediaType.Video,
            "mp3" or "m4a" or "aac" or "opus" or "ogg" or "wav" or "flac"   => MediaType.Audio,
            _                                                                  => MediaType.Document,
        };
    }
}
