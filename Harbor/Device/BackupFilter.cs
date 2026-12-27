using System.Security.Cryptography;
using System.Text;

namespace Harbor;

/// Decides, while a file is still arriving, whether it belongs to WhatsApp.
public static class BackupFilter
{
    /// iOS names a backed-up file SHA-1("domain-relative/path"). The device path ends with that
    /// relative path, so hashing its suffixes under WhatsApp's domains identifies the file.
    public static bool ShouldKeep(string devicePath, string backupPath)
    {
        var fileId = backupPath[(backupPath.LastIndexOf('/') + 1)..];
        if (fileId.Length != 40 || !fileId.All(char.IsAsciiHexDigit)) return true;      // Manifest, Status, Info
        var parts = devicePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var start = 0; start < parts.Length; start++)
        {
            var relative = string.Join('/', parts[start..]);
            foreach (var kind in WhatsAppKind.All)
                if (Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{kind.Domain}-{relative}")))
                    .Equals(fileId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// Names and sizes of files that were received but not stored.
public sealed class DiscardedFiles
{
    private readonly Dictionary<string, Dictionary<string, long>> _folders = [];

    private static string Clean(string path) => string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));

    private static (string Folder, string Name) Split(string path)
    {
        path = Clean(path);
        var slash = path.LastIndexOf('/');
        return slash < 0 ? ("", path) : (path[..slash], path[(slash + 1)..]);
    }

    private static bool IsInside(string path, string folder) => path.StartsWith(folder + "/", StringComparison.Ordinal);

    public void Add(string path, long size)
    {
        var (folder, name) = Split(path);
        if (!_folders.TryGetValue(folder, out var files)) _folders[folder] = files = [];
        files[name] = size;
    }

    public void Move(string from, string to)
    {
        var (folder, name) = Split(from);
        if (_folders.TryGetValue(folder, out var files) && files.Remove(name, out var size)) { Add(to, size); return; }
        string source = Clean(from), target = Clean(to);
        foreach (var key in _folders.Keys.Where(k => k == source || IsInside(k, source)).ToList())
        {
            _folders.Remove(key, out var moved);
            foreach (var (file, length) in moved!) Add($"{target}{key[source.Length..]}/{file}", length);
        }
    }

    public void Remove(string path)
    {
        var (folder, name) = Split(path);
        if (_folders.TryGetValue(folder, out var files) && files.Remove(name)) return;
        var prefix = Clean(path);
        foreach (var key in _folders.Keys.Where(k => k == prefix || IsInside(k, prefix)).ToList()) _folders.Remove(key);
    }

    /// Size of each file in a folder; null marks a subfolder.
    public Dictionary<string, long?> Contents(string path)
    {
        var folder = Clean(path);
        var result = _folders.GetValueOrDefault(folder)?.ToDictionary(f => f.Key, f => (long?)f.Value) ?? [];
        foreach (var (key, files) in _folders)
            if (files.Count > 0 && IsInside(key, folder)) result[key[(folder.Length + 1)..].Split('/')[0]] = null;
        return result;
    }
}
