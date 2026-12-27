using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Harbor;

public sealed record BackupChat(int Id, string Jid, string Title, string Phone, bool IsGroup, int MessageCount, int MediaCount, DateTime LastDate);

public abstract record MediaSource
{
    public sealed record Backup(BackupArchive.Entry Entry) : MediaSource;
    public sealed record Data(byte[] Bytes) : MediaSource;
}

/// Media maps each exported file name to where the file comes from.
public sealed record LoadedChat(ParsedChat Chat, List<(string SenderRaw, string DisplayName, string Phone)> Participants,
    Dictionary<string, MediaSource> Media);

/// WhatsApp's or WhatsApp Business's message database inside a backup.
public sealed class WhatsAppStore
{
    public const string Me = "Mən";

    public WhatsAppKind Kind { get; }
    private readonly BackupArchive _archive;
    private readonly SqliteFile _db;
    private readonly string _sort;
    private readonly Dictionary<string, string> _phones = [];       // LID → digits
    private readonly Dictionary<string, string> _contacts = [];     // JID → address-book name
    private readonly Dictionary<string, string> _pushNames = [];    // JID → name the person chose

    /// Group events, encryption and business notices: written by WhatsApp, not by a person.
    private const string Notices = "6, 10, 28";

    private static readonly Dictionary<int, string> MediaLabels = new()
    {
        [1] = "Şəkil", [2] = "Video", [3] = "Səs mesajı", [8] = "Sənəd", [11] = "GIF", [15] = "Stiker",
        [38] = "Bir dəfəlik şəkil", [39] = "Bir dəfəlik video", [53] = "Bir dəfəlik səs mesajı", [54] = "Video mesaj"
    };

    public static WhatsAppStore? Open(BackupArchive archive, WhatsAppKind kind) =>
        archive.Database("ChatStorage.sqlite", kind) is { } db ? new WhatsAppStore(archive, kind, db) : null;

    private WhatsAppStore(BackupArchive archive, WhatsAppKind kind, SqliteFile db)
    {
        (_archive, Kind, _db) = (archive, kind, db);
        var columns = db.Columns("ZWAMESSAGE");
        if (columns.Count == 0) throw new HarborException(HarborError.Database, "ZWAMESSAGE");
        _sort = columns.Contains("ZSORT") ? "m.ZSORT" : "m.Z_PK";
        LoadNames();
    }

    // MARK: - Names (every source is optional: tables differ between WhatsApp versions)

    private void LoadNames()
    {
        static void Try(Action action) { try { action(); } catch (HarborException) { } }
        static string? Text(SqliteDataReader r, int i) => r.Text(i) is { Length: > 0 } s ? s : null;

        Try(() =>
        {
            foreach (var (jid, name) in _db.Query("SELECT ZJID, ZPUSHNAME FROM ZWAPROFILEPUSHNAME", r => (Text(r, 0), Text(r, 1))))
                if (jid is not null && name is not null) _pushNames[jid] = Clean(name);
        });
        if (_archive.Database("LID.sqlite", Kind) is { } lids)
            foreach (var sql in new[] { "SELECT ZLID, ZPHONENUMBER FROM ZWAPHONENUMBERLIDPAIR", "SELECT ZIDENTIFIER, ZPHONENUMBER FROM ZWAZACCOUNT" })
                Try(() =>
                {
                    foreach (var (id, phone) in lids.Query(sql, r => (Text(r, 0), Text(r, 1))))
                        if (id is not null && phone is not null && Digits(phone.Split('@')[0]) is { Length: > 0 } digits)
                            _phones[id.Contains('@') ? id : id + "@lid"] = digits;
                });
        // Newer versions keep one address book per account under data/<account>/.
        foreach (var path in _archive.Paths("ContactsV2.sqlite", Kind))
            Try(() =>
            {
                if (_archive.Database(path, Kind) is not { } book) return;
                var columns = book.Columns("ZWAADDRESSBOOKCONTACT");
                if (columns.Count == 0) return;
                var fields = string.Join(", ", new[] { "ZFULLNAME", "ZGIVENNAME", "ZBUSINESSNAME", "ZWHATSAPPID", "ZLID", "ZPHONENUMBER" }
                    .Select(c => columns.Contains(c) ? c : "NULL"));
                foreach (var c in book.Query($"SELECT {fields} FROM ZWAADDRESSBOOKCONTACT",
                             r => Enumerable.Range(0, 6).Select(i => Text(r, i)).ToArray()))
                {
                    if (c[4] is { } lid && c[5] is { } phone) _phones.TryAdd(lid, Digits(phone));
                    if ((c[0] ?? c[1] ?? c[2]) is not { } name) continue;
                    foreach (var jid in new[] { c[3], c[4] }) if (jid is not null) _contacts[jid] = Clean(name);
                }
            });
    }

    /// WhatsApp wraps names and numbers in invisible direction marks and non-breaking spaces.
    private static string Clean(string name) => string.Concat(name
        .Where(c => c is not ('\u200E' or '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
        .Select(c => c is '\u00A0' or '\u202F' ? ' ' : c)).Trim();

    private static string Digits(string s) => string.Concat(s.Where(char.IsDigit));

    private string Phone(string jid) =>
        jid.EndsWith("@s.whatsapp.net") ? jid.Split('@')[0] is { Length: > 5 } number ? "+" + number : ""      // WhatsApp's own account is "0"
        : _phones.TryGetValue(jid, out var digits) && digits.Length > 0 ? "+" + digits : "";

    private string? Name(string jid)
    {
        var phone = Phone(jid);
        string[] aliases = phone.Length == 0 ? [jid] : [jid, phone[1..] + "@s.whatsapp.net"];
        return aliases.Select(a => _contacts.GetValueOrDefault(a)).FirstOrDefault(n => n is not null)
            ?? aliases.Where(_pushNames.ContainsKey).Select(a => "~" + _pushNames[a]).FirstOrDefault();
    }

    private string DisplayName(string jid) => Name(jid) ?? (Phone(jid) is { Length: > 0 } phone ? phone : jid.Split('@')[0]);

    // MARK: - Chats

    private static DateTime Date(double appleSeconds) =>
        new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(appleSeconds).ToLocalTime();

    public List<BackupChat> Chats() => _db.Query($"""
        SELECT s.Z_PK, s.ZCONTACTJID, s.ZPARTNERNAME, COUNT(m.Z_PK), MAX(m.ZMESSAGEDATE),
               SUM(i.ZMEDIALOCALPATH IS NOT NULL AND i.ZMEDIALOCALPATH <> '')
        FROM ZWACHATSESSION s
        JOIN ZWAMESSAGE m ON m.ZCHATSESSION = s.Z_PK
        LEFT JOIN ZWAMEDIAITEM i ON i.Z_PK = m.ZMEDIAITEM
        WHERE s.ZSESSIONTYPE <> 3 AND s.ZCONTACTJID IS NOT NULL AND m.ZMESSAGETYPE NOT IN ({Notices})
        GROUP BY s.Z_PK ORDER BY 5 DESC
        """, r =>
    {
        string jid = r.GetString(1), partner = Clean(r.Text(2) ?? "");
        var isGroup = jid.EndsWith("@g.us");
        // WhatsApp stores a bare number as the name of an unsaved contact.
        var title = partner.Any(char.IsLetter) ? partner : Name(jid) ?? (partner.Length == 0 ? DisplayName(jid) : partner);
        return new BackupChat(r.Int(0), jid, title, isGroup ? "" : Phone(jid), isGroup, r.Int(3), r.Int(5), Date(r.Real(4) ?? 0));
    });

    // MARK: - Messages

    public LoadedChat Load(BackupChat chat)
    {
        var messages = new List<ChatMessage>();
        var people = new Dictionary<string, (string Name, string Phone)>();
        var order = new List<string>();
        // Windows and macOS file names ignore case.
        var media = new Dictionary<string, MediaSource>(StringComparer.OrdinalIgnoreCase);
        var other = chat.Title == Me ? chat.Jid : chat.Title;

        string Unique(string name)
        {
            var candidate = name;
            for (var n = 2; media.ContainsKey(candidate); n++)
                candidate = $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
            return candidate;
        }

        _db.Query($"""
            SELECT m.ZMESSAGEDATE, m.ZISFROMME, m.ZMESSAGETYPE, m.ZTEXT, g.ZMEMBERJID, g.ZCONTACTNAME,
                   i.ZMEDIALOCALPATH, i.ZVCARDNAME, i.ZVCARDSTRING, i.ZLATITUDE, i.ZLONGITUDE, i.ZMETADATA, i.ZTITLE
            FROM ZWAMESSAGE m
            LEFT JOIN ZWAMEDIAITEM i ON i.Z_PK = m.ZMEDIAITEM
            LEFT JOIN ZWAGROUPMEMBER g ON g.Z_PK = m.ZGROUPMEMBER
            WHERE m.ZCHATSESSION = $chat AND m.ZMESSAGEDATE IS NOT NULL AND m.ZMESSAGETYPE NOT IN ({Notices})
            ORDER BY m.ZMESSAGEDATE, {_sort}
            """, row =>
        {
            var date = Date(row.Real(0) ?? 0);
            var type = row.Int(2);
            var text = row.Text(3) ?? "";

            string sender;
            if (row.Int(1) == 1) sender = Me;
            else if (!chat.IsGroup) sender = other;
            else
            {
                sender = row.Text(4) ?? "?";
                if (!people.ContainsKey(sender))
                {
                    var saved = Clean(row.Text(5) ?? "");
                    people[sender] = sender == "?" ? ("Naməlum", "")
                        : (Name(sender) ?? (saved.Length == 0 ? DisplayName(sender) : saved), Phone(sender));
                    order.Add(sender);
                }
            }
            void Emit(MessageContent content) => messages.Add(new ChatMessage(date, sender, content));

            switch (type)
            {
                case 0 or 7:
                    Emit(new MessageContent.Text(text));
                    break;
                case 14:
                    Emit(new MessageContent.Note("Bu mesaj silinib"));
                    break;
                case 59:
                    Emit(CallMetadata.Read(row.Blob(11)));
                    break;
                case 5:
                    double lat = row.Real(9) ?? 0, lon = row.Real(10) ?? 0;
                    Emit(lat == 0 && lon == 0 ? new MessageContent.Note("Məkan")
                        : new MessageContent.Text(string.Create(CultureInfo.InvariantCulture, $"Məkan: https://maps.google.com/?q={lat},{lon}")));
                    break;
                case 4 when row.Text(8) is { Length: > 0 } vcard:
                    var card = Unique(FileName.Safe(row.Text(7) ?? "Kontakt", 60) + ".vcf");
                    media[card] = new MediaSource.Data(Encoding.UTF8.GetBytes(vcard));
                    Emit(new MessageContent.Media(card, MediaType.Document));
                    break;
                case 46:
                    Emit(new MessageContent.Text(text.Length == 0 ? "Sorğu" : $"Sorğu: {text}"));
                    break;
                default:
                    var path = row.Text(6) ?? "";
                    if (path.Length > 0 && _archive.Find("Message/" + path, Kind) is { } entry)
                    {
                        var file = path.Split('/')[^1];
                        var title = type != 8 ? "" : text.Length > 0 ? text : row.Text(12) ?? "";
                        if (title.Length > 0)
                        {
                            var extension = Path.GetExtension(file);
                            var stem = extension.Length > 0 && title.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                                ? title[..^extension.Length] : title;
                            file = FileName.Safe(stem, 80) + extension;
                        }
                        file = Unique(file);
                        media[file] = new MediaSource.Backup(entry);
                        Emit(new MessageContent.Media(file, ChatParser.GetMediaType(file)));
                        if (text.Length > 0 && type != 8) Emit(new MessageContent.Text(text));
                    }
                    else if (MediaLabels.TryGetValue(type, out var label))
                    {
                        Emit(new MessageContent.Note($"{label}: fayl telefonda yoxdur"));
                        if (text.Length > 0) Emit(new MessageContent.Text(text));
                    }
                    else if (text.Length > 0) Emit(new MessageContent.Text(text));
                    else if (row.Text(12) is { Length: > 0 } fallback) Emit(new MessageContent.Text(fallback));
                    // Keep a trace: silently dropping a row would misrepresent the conversation.
                    else Emit(new MessageContent.Note($"Dəstəklənməyən mesaj növü ({type})"));
                    break;
            }
            return 0;
        }, ("$chat", chat.Id));

        List<(string, string, string)> participants = !chat.IsGroup ? []
            : [(Me, Me, ""), .. order.Select(id => (id, people[id].Name, people[id].Phone))];
        List<string> senders = chat.IsGroup ? [Me, .. order] : [Me, other];
        return new LoadedChat(new ParsedChat(messages, senders, chat.Title, chat.IsGroup), participants, media);
    }

    public void WriteMedia(LoadedChat loaded, string folder, CancellationToken cancel = default)
    {
        foreach (var (name, source) in loaded.Media)
        {
            cancel.ThrowIfCancellationRequested();
            var target = Path.Combine(folder, name);
            switch (source)
            {
                case MediaSource.Data data: File.WriteAllBytes(target, data.Bytes); break;
                case MediaSource.Backup backup: _archive.Extract(backup.Entry, target); break;
            }
        }
    }
}

public static class FileName
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// A name every Windows folder accepts.
    public static string Safe(string name, int limit)
    {
        var cleaned = string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '-' : c)).Trim(' ', '.');
        var text = new StringInfo(cleaned);      // never cut an emoji in half
        if (text.LengthInTextElements > limit) cleaned = text.SubstringByTextElements(0, limit);
        cleaned = cleaned.TrimEnd(' ', '.');
        return cleaned.Length == 0 ? "Adsız" : Reserved.Contains(cleaned.Split('.')[0]) ? "_" + cleaned : cleaned;
    }
}

/// Call details are a protobuf: field 87 → field 1 → { 1: video, 2: outcome, 3: seconds }.
internal static class CallMetadata
{
    public static MessageContent.Call Read(byte[]? metadata)
    {
        var call = Message(1, Message(87, metadata));
        var seconds = (int)(Number(3, call) ?? 0);
        return new MessageContent.Call(Number(1, call) == 1, call is null || (Number(2, call) ?? 0) != 0 || seconds == 0, seconds);
    }

    private static byte[]? Message(int field, byte[]? data) => Scan(data).FirstOrDefault(f => f.Field == field && f.Bytes is not null).Bytes;

    private static ulong? Number(int field, byte[]? data) => Scan(data).LastOrDefault(f => f.Field == field && f.Value is not null).Value;

    private static List<(int Field, ulong? Value, byte[]? Bytes)> Scan(byte[]? data)
    {
        var result = new List<(int, ulong?, byte[]?)>();
        if (data is null) return result;
        var i = 0;
        bool Varint(out ulong value)
        {
            value = 0;
            for (var shift = 0; i < data.Length && shift < 64; shift += 7)
            {
                var b = data[i++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return true;
            }
            return false;
        }
        while (i < data.Length && Varint(out var key))
        {
            var field = (int)(key >> 3);
            switch (key & 7)
            {
                case 0 when Varint(out var value): result.Add((field, value, null)); break;
                case 1: i += 8; break;
                case 2 when Varint(out var length) && length <= (ulong)(data.Length - i):
                    result.Add((field, null, data[i..(i + (int)length)]));
                    i += (int)length;
                    break;
                case 5: i += 4; break;
                default: return result;
            }
        }
        return result;
    }
}
