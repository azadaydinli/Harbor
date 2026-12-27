using System.Text;
using Microsoft.Data.Sqlite;

namespace Harbor;

public sealed record WhatsAppKind(string Title, string BundleId)
{
    public static readonly WhatsAppKind Personal = new("WhatsApp", "net.whatsapp.WhatsApp");
    public static readonly WhatsAppKind Business = new("WhatsApp Business", "net.whatsapp.WhatsAppSMB");
    public static readonly WhatsAppKind[] All = [Personal, Business];

    public string Domain => $"AppDomainGroup-group.{BundleId}.shared";
}

/// Minimal read-only SQLite access.
public sealed class SqliteFile : IDisposable
{
    private readonly SqliteConnection _connection;

    public SqliteFile(string path)
    {
        // immutable: never touch the backup with a journal or lock file
        var mode = File.Exists(path + "-wal") ? "" : "?immutable=1";
        var uri = (OperatingSystem.IsWindows() ? "file:///" : "file://")
            + string.Join('/', path.Replace('\\', '/').Split('/').Select(p => Uri.EscapeDataString(p).Replace("%3A", ":"))) + mode;
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = uri, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try { _connection.Open(); }
        catch (SqliteException e) { _connection.Dispose(); throw new HarborException(HarborError.Database, e.Message); }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object Value)[] arguments)
    {
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in arguments) command.Parameters.AddWithValue(name, value);
            using var reader = command.ExecuteReader();
            var result = new List<T>();
            while (reader.Read()) result.Add(row(reader));
            return result;
        }
        catch (SqliteException e) { throw new HarborException(HarborError.Database, e.Message); }
    }

    public HashSet<string> Columns(string table) => Query($"PRAGMA table_info({table})", r => r.GetString(1)).ToHashSet();

    public void Dispose() => _connection.Dispose();
}

public static class SqliteReaderExtensions
{
    public static string? Text(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static int Int(this SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : (int)r.GetInt64(i);
    public static double? Real(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    public static byte[]? Blob(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<byte[]>(i);
}

/// Reads an iPhone backup folder (iOS 10 and later), encrypted or not.
/// The backup itself is never modified; decrypted copies go to a private workspace.
public sealed class BackupArchive : IDisposable
{
    public sealed record Entry(string Id, BackupKeys.FileKey? Encryption);

    private readonly string _folder;
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"Harbor_{Guid.NewGuid():N}");
    private readonly BackupKeys? _keys;
    private readonly SqliteFile _manifest;
    private readonly List<SqliteFile> _databases = [];

    public static bool IsBackup(string folder) =>
        File.Exists(Path.Combine(folder, "Manifest.db")) && File.Exists(Path.Combine(folder, "Manifest.plist"));

    public BackupArchive(string folder, string? password)
    {
        if (!IsBackup(folder)) throw new HarborException(HarborError.NotABackup);
        _folder = folder;
        var status = Path.Combine(folder, "Status.plist");
        if (File.Exists(status) && Plist.ReadDictionary(status).Get<string>("SnapshotState") is { } state && state != "finished")
            throw new HarborException(HarborError.IncompleteBackup);

        var info = Plist.ReadDictionary(Path.Combine(folder, "Manifest.plist"));
        var manifest = Path.Combine(folder, "Manifest.db");
        Directory.CreateDirectory(_workspace);
        try
        {
            if (info.Get<bool>("IsEncrypted"))
            {
                if (string.IsNullOrEmpty(password)) throw new HarborException(HarborError.PasswordRequired);
                if (info.Get<byte[]>("BackupKeyBag") is not { } bag || info.Get<byte[]>("ManifestKey") is not { } key)
                    throw new HarborException(HarborError.NotABackup);
                _keys = new BackupKeys(bag, password);
                var decrypted = Path.Combine(_workspace, "Manifest.db");
                BackupKeys.Decrypt(manifest, decrypted, _keys.Unwrap(key, null));
                manifest = decrypted;
            }
            _manifest = new SqliteFile(manifest);
        }
        catch { Directory.Delete(_workspace, true); throw; }
    }

    public Entry? Find(string path, WhatsAppKind kind)
    {
        var row = _manifest.Query("SELECT fileID, file FROM Files WHERE domain = $d AND relativePath = $p AND flags = 1",
            r => (Id: r.GetString(0), File: r.Blob(1)), ("$d", kind.Domain), ("$p", path)).FirstOrDefault();
        if (row.Id is not { Length: 40 } || !File.Exists(Location(row.Id))) return null;
        return new Entry(row.Id, row.File is { } archived ? _keys?.ForFile(archived) : null);
    }

    /// Every file with this name in the app's container, whatever its folder.
    public List<string> Paths(string name, WhatsAppKind kind) =>
        _manifest.Query("SELECT relativePath FROM Files WHERE domain = $d AND flags = 1 AND (relativePath = $n OR relativePath LIKE $l)",
            r => r.GetString(0), ("$d", kind.Domain), ("$n", name), ("$l", "%/" + name)).OrderBy(p => p.Length).ToList();

    public void Extract(Entry entry, string destination)
    {
        if (entry.Encryption is { } key) BackupKeys.Decrypt(Location(entry.Id), destination, key);
        else File.Copy(Location(entry.Id), destination);
    }

    public SqliteFile? Database(string path, WhatsAppKind kind)
    {
        if (Find(path, kind) is not { } main) return null;
        var copy = Path.Combine(_workspace, $"{kind.BundleId}-{path.Replace('/', '_')}");
        if (!File.Exists(copy))
        {
            Extract(main, copy);
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (Find(path + suffix, kind) is { } side) Extract(side, copy + suffix);
        }
        var database = new SqliteFile(copy);
        _databases.Add(database);
        return database;
    }

    private string Location(string id) => Path.Combine(_folder, id[..2], id);

    public void Dispose()
    {
        foreach (var database in _databases) database.Dispose();
        _manifest.Dispose();
        try { Directory.Delete(_workspace, true); } catch (IOException) { }
    }
}
