using System.Text;

namespace Harbor;

public sealed record SavedBackup(string Folder, string DeviceName, string SystemVersion, DateTime Date, long Size);

/// Backups Harbor made itself, kept until the user deletes them.
public static class BackupLibrary
{
    // Not under %LocalAppData%\Harbor: the installer owns that folder and clears it on uninstall.
    private static readonly string Base = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Harbor Data");

    public static string Root { get; } = Path.Combine(Base, "Backups");
    /// A running backup writes here, so a failed one never replaces a good one.
    public static string Incoming { get; } = Path.Combine(Base, "Incoming");

    public static List<SavedBackup> Saved()
    {
        if (!Directory.Exists(Root)) return [];
        return Directory.GetDirectories(Root).Where(BackupArchive.IsBackup).Select(folder =>
        {
            Dictionary<string, object> info = [];
            try { info = Plist.ReadDictionary(Path.Combine(folder, "Info.plist")); }
            catch (Exception e) when (e is IOException or HarborException) { }
            return new SavedBackup(folder, info.Get<string>("Device Name") ?? "iPhone", info.Get<string>("Product Version") ?? "",
                info.GetValueOrDefault("Last Backup Date") is DateTime date ? date.ToLocalTime() : Directory.GetLastWriteTime(folder),
                new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
        }).OrderByDescending(b => b.Date).ToList();
    }

    public static void Delete(SavedBackup backup) => Directory.Delete(backup.Folder, true);

    public static void PrepareIncoming()
    {
        DiscardIncoming();
        Directory.CreateDirectory(Incoming);
        Directory.CreateDirectory(Root);
    }

    public static void DiscardIncoming()
    {
        if (Directory.Exists(Incoming)) Directory.Delete(Incoming, true);
    }

    /// Replaces the device's previous backup with the finished one.
    public static string KeepIncoming(string udid)
    {
        string source = Path.Combine(Incoming, udid), target = Path.Combine(Root, udid);
        if (!BackupArchive.IsBackup(source)) throw new HarborException(HarborError.IncompleteBackup);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(source, target);
        DiscardIncoming();
        return target;
    }
}

/// Writes backup chats as Harbor's usual folder: WhatsApp.html plus Media.
public static class ChatExporter
{
    public static string Export(BackupChat chat, WhatsAppStore store, string ownerName, string ownerPhone, string destination,
        CancellationToken cancel = default)
    {
        var loaded = store.Load(chat);
        var folder = FreeFolder(destination, FolderName(chat));
        var mediaDir = Path.Combine(folder, "Media");
        var name = ownerName.Length == 0 ? WhatsAppStore.Me : ownerName;
        Directory.CreateDirectory(loaded.Media.Count == 0 ? folder : mediaDir);
        try
        {
            store.WriteMedia(loaded, mediaDir, cancel);
            var html = HTMLGenerator.Generate(loaded.Chat, WhatsAppStore.Me, name, ownerPhone, chat.Title, chat.Phone,
                store.Kind == WhatsAppKind.Business,
                loaded.Participants.Select(p => p.SenderRaw == WhatsAppStore.Me ? (p.SenderRaw, name, ownerPhone) : p),
                mediaDir: mediaDir);
            File.WriteAllText(Path.Combine(folder, "WhatsApp.html"), html, Encoding.UTF8);
        }
        catch { Directory.Delete(folder, true); throw; }
        return folder;
    }

    private static string FolderName(BackupChat chat)
    {
        static string Digits(string s) => string.Concat(s.Where(char.IsDigit));
        var title = FileName.Safe(chat.Title, 80);
        return chat.Phone.Length == 0 || Digits(title) == Digits(chat.Phone) ? title : $"{title} ({chat.Phone})";
    }

    private static string FreeFolder(string parent, string name)
    {
        var folder = Path.Combine(parent, name);
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++) folder = Path.Combine(parent, $"{name} {n}");
        return folder;
    }
}
