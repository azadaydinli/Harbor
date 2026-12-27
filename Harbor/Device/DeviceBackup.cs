using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Harbor;

/// Runs Apple's mobilebackup2 protocol as the host. iOS always sends a full backup;
/// only WhatsApp's own files and the backup index are written to disk.
public sealed class DeviceBackup(ConnectedDevice device, string root, Action<double, long> onProgress)
{
    private const byte BlockSuccess = 0x00, BlockLocalError = 0x06, BlockData = 0x0C;

    private readonly object _lock = new();
    private readonly DiscardedFiles _discarded = new();
    private readonly List<string> _fileErrors = [];
    private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
    private readonly byte[] _buffer = new byte[1 << 18];
    private DeviceStream? _service;
    private bool _cancelled;
    private double _fraction;
    private long _received;

    public void Cancel()
    {
        lock (_lock) { _cancelled = true; _service?.Abort(); }
    }

    public void Run()
    {
        KeepAwake(true);
        try { BackUp(); }
        catch (Exception e)
        {
            lock (_lock) if (_cancelled) throw new HarborException(HarborError.Cancelled);
            // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
            if (e is IOException && (e.HResult & 0xFFFF) is 0x27 or 0x70) throw new HarborException(HarborError.DiskFull);
            throw;
        }
        finally
        {
            _service?.Dispose();
            KeepAwake(false);
        }
    }

    /// A sleeping computer would cut off a long transfer. Applies to the calling thread.
    private static void KeepAwake(bool on)
    {
        const uint continuous = 0x80000000, systemRequired = 0x00000001;
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(on ? continuous | systemRequired : continuous);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint state);

    private void BackUp()
    {
        var folder = Path.Combine(root, device.Udid);
        Directory.CreateDirectory(folder);
        using var lockdown = new Lockdown(device);
        WriteInfo(lockdown, folder);

        var stream = lockdown.StartService("com.apple.mobilebackup2", whileLocked: true);
        lock (_lock)
        {
            _service = stream;
            if (_cancelled) throw new HarborException(HarborError.Cancelled);
        }
        // Until the user enters the passcode and iOS finishes preparing, nothing arrives.
        stream.Timeout = 0;
        Handshake(stream);
        stream.SendPlist(new object[] { "DLMessageProcessMessage", new Dictionary<string, object>
        {
            ["MessageName"] = "Backup", ["TargetIdentifier"] = device.Udid,
            ["Options"] = new Dictionary<string, object> { ["ForceFullBackup"] = true }
        } }, binary: true);
        Serve(stream);
    }

    private void Handshake(DeviceStream stream)
    {
        var version = Receive(stream);
        if (version[0] as string != "DLMessageVersionExchange") throw new HarborException(HarborError.Protocol, "version");
        stream.SendPlist(new[] { "DLMessageVersionExchange", "DLVersionsOk", version[1] }, binary: true);
        if (Receive(stream)[0] as string != "DLMessageDeviceReady") throw new HarborException(HarborError.Protocol, "ready");
        stream.SendPlist(new object[] { "DLMessageProcessMessage", new Dictionary<string, object>
        {
            ["MessageName"] = "Hello", ["SupportedProtocolVersions"] = new object[] { 2.0, 2.1 }
        } }, binary: true);
        Check(Receive(stream).ElementAtOrDefault(1) as Dictionary<string, object>);
    }

    private static object[] Receive(DeviceStream stream) =>
        stream.ReceivePlist() is object[] { Length: > 0 } message ? message : throw new HarborException(HarborError.Protocol, "message");

    private void Check(Dictionary<string, object>? result)
    {
        var code = result?.Int("ErrorCode") ?? 0;
        if (code == 0) return;
        var message = result!.Get<string>("ErrorDescription") ?? "";
        throw code switch
        {
            105 => new HarborException(HarborError.DiskFull),
            208 => new HarborException(HarborError.DeviceLocked),
            // Protected files became unreadable because the phone is locked.
            102 or 104 when message.Contains("Operation not permitted") => new HarborException(HarborError.DeviceLocked),
            _ => new HarborException(HarborError.BackupFailed, string.Join("\n", _fileErrors.Take(3).Prepend($"{message} (kod {code})"))),
        };
    }

    // MARK: - Device requests

    private void Serve(DeviceStream stream)
    {
        while (true)
        {
            var message = Receive(stream);
            var argument = message.ElementAtOrDefault(1);
            var paths = (argument as object[] ?? []).OfType<string>();
            switch (message[0] as string)
            {
                case "DLMessageDownloadFiles":
                    UpdateFraction(message, 3);
                    SendFiles(paths, stream);
                    break;
                case "DLMessageUploadFiles":
                    UpdateFraction(message, 2);
                    ReceiveFiles(stream);
                    break;
                case "DLMessageGetFreeDiskSpace":
                    // iOS refuses to start when the reported space is below the size of everything
                    // on the phone, although most of it is discarded here. Real shortage is caught on write.
                    Respond(stream, value: 4L << 40);
                    break;
                case "DLMessagePurgeDiskSpace":
                    Respond(stream, -1, "Operation not supported");
                    break;
                case "DLContentsOfDirectory":
                    Respond(stream, value: Contents(argument as string ?? ""));
                    break;
                case "DLMessageCreateDirectory":
                    Directory.CreateDirectory(Local(argument as string ?? ""));
                    Respond(stream);
                    break;
                case "DLMessageMoveFiles" or "DLMessageMoveItems":
                    UpdateFraction(message, 3);
                    foreach (var (from, to) in argument as Dictionary<string, object> ?? [])
                        if (to is string target) Move(from, target);
                    Respond(stream);
                    break;
                case "DLMessageRemoveFiles" or "DLMessageRemoveItems":
                    UpdateFraction(message, 3);
                    foreach (var path in paths) Remove(path);
                    Respond(stream);
                    break;
                case "DLMessageCopyItem":
                    if (argument is string source && message.ElementAtOrDefault(2) is string copy && File.Exists(Local(source)))
                        File.Copy(Local(source), Local(copy), overwrite: true);
                    Respond(stream);
                    break;
                case "DLMessageProcessMessage":
                    Check(argument as Dictionary<string, object>);
                    Report(force: true);
                    try { stream.SendPlist(new object[] { "DLMessageDisconnect", "___EmptyParameterString___" }, binary: true); }
                    catch (HarborException) { }
                    return;
                case "DLMessageDisconnect":
                    throw new HarborException(HarborError.Disconnected);
                case var unknown:
                    throw new HarborException(HarborError.Protocol, unknown ?? "?");
            }
        }
    }

    private static void Respond(DeviceStream stream, int code = 0, string message = "___EmptyParameterString___", object? value = null) =>
        stream.SendPlist(new[] { "DLMessageStatusResponse", code, message, value ?? new Dictionary<string, object>() }, binary: true);

    private void SendFiles(IEnumerable<string> paths, DeviceStream stream)
    {
        void Block(byte code, ReadOnlySpan<byte> payload)
        {
            stream.WriteInt32(payload.Length + 1);
            stream.Write([code]);
            if (payload.Length > 0) stream.Write(payload);
        }
        var errors = new Dictionary<string, object>();
        foreach (var path in paths)
        {
            var name = Encoding.UTF8.GetBytes(path);
            stream.WriteInt32(name.Length);
            stream.Write(name);
            if (File.Exists(Local(path)))
            {
                using var file = File.OpenRead(Local(path));
                int n;
                while ((n = file.Read(_buffer)) > 0) Block(BlockData, _buffer.AsSpan(0, n));
                Block(BlockSuccess, []);
            }
            else
            {
                Block(BlockLocalError, "No such file or directory"u8);
                errors[path] = new Dictionary<string, object> { ["DLFileErrorCode"] = -6, ["DLFileErrorString"] = "No such file or directory" };
            }
        }
        stream.WriteInt32(0);
        if (errors.Count == 0) Respond(stream); else Respond(stream, -13, "Multi status", errors);
    }

    private void ReceiveFiles(DeviceStream stream)
    {
        while (true)
        {
            var length = stream.ReadInt32();
            if (length <= 0) break;
            var devicePath = Encoding.UTF8.GetString(stream.Read(length));
            length = stream.ReadInt32();
            if (length <= 0) break;
            var name = Encoding.UTF8.GetString(stream.Read(length));

            var target = Local(name);
            FileStream? file = null;
            if (BackupFilter.ShouldKeep(devicePath, name))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                file = File.Create(target);
            }
            long size = 0;
            string? failure = null;
            using (file)
            {
                while ((length = stream.ReadInt32()) > 0)
                {
                    var code = stream.Read(1)[0];
                    if (code != BlockData)
                    {
                        var note = length > 1 ? Encoding.UTF8.GetString(stream.Read(length - 1)) : "";
                        if (code != BlockSuccess) failure = note;
                        break;
                    }
                    size += length - 1;
                    for (var left = length - 1; left > 0;)
                    {
                        var chunk = _buffer.AsSpan(0, Math.Min(left, _buffer.Length));
                        stream.ReadExactly(chunk);
                        file?.Write(chunk);
                        left -= chunk.Length;
                        _received += chunk.Length;
                        Report();
                    }
                }
            }
            if (failure is not null)
            {
                if (file is not null) File.Delete(target);
                _fileErrors.Add($"{devicePath.Split('/')[^1]}: {failure}");
            }
            else if (file is null) _discarded.Add(name, size);
        }
        Respond(stream);
    }

    // MARK: - Local files

    private string Local(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is ".." or "." || p.Contains('\\') || p.Contains(':'))) throw new HarborException(HarborError.Protocol, "path");
        return Path.Combine([root, .. parts]);
    }

    private void Move(string from, string to)
    {
        string source = Local(from), target = Local(to);
        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target, overwrite: true);
            return;
        }
        if (Directory.Exists(source))
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(source, target);
        }
        _discarded.Move(from, to);
    }

    private void Remove(string path)
    {
        var local = Local(path);
        if (File.Exists(local)) File.Delete(local);
        else if (Directory.Exists(local)) Directory.Delete(local, true);
        _discarded.Remove(path);
    }

    /// Before finishing, iOS lists the backup and compares it with its manifest,
    /// so files dropped on arrival must still show up with their real size.
    private Dictionary<string, object> Contents(string path)
    {
        static Dictionary<string, object> Item(bool directory, long size, DateTime date) => new()
        {
            ["DLFileType"] = directory ? "DLFileTypeDirectory" : "DLFileTypeRegular",
            ["DLFileSize"] = size, ["DLFileModificationDate"] = date
        };
        var result = _discarded.Contents(path).ToDictionary(e => e.Key, e => (object)Item(e.Value is null, e.Value ?? 0, DateTime.UtcNow));
        var folder = new DirectoryInfo(Local(path));
        if (folder.Exists)
            foreach (var entry in folder.EnumerateFileSystemInfos())
                result[entry.Name] = Item(entry is DirectoryInfo, (entry as FileInfo)?.Length ?? 0, entry.LastWriteTimeUtc);
        return result;
    }

    private void WriteInfo(Lockdown lockdown, string folder)
    {
        var info = new Dictionary<string, object>
        {
            ["Last Backup Date"] = DateTime.UtcNow, ["Target Type"] = "Device", ["Target Identifier"] = device.Udid,
            ["Unique Identifier"] = device.Udid.ToUpperInvariant(), ["GUID"] = Guid.NewGuid().ToString("N").ToUpperInvariant()
        };
        foreach (var (key, name) in new[] { ("DeviceName", "Device Name"), ("DeviceName", "Display Name"), ("ProductType", "Product Type"),
                     ("ProductVersion", "Product Version"), ("BuildVersion", "Build Version"), ("SerialNumber", "Serial Number") })
            if (lockdown.Value(key) is string value) info[name] = value;
        File.WriteAllBytes(Path.Combine(folder, "Info.plist"), Plist.Xml(info));
    }

    // MARK: - Progress

    private void UpdateFraction(object[] message, int index)
    {
        if (message.ElementAtOrDefault(index) is double percent and > 0) _fraction = Math.Min(1, percent / 100);
        Report();
    }

    private void Report(bool force = false)
    {
        if (!force && _sinceReport.ElapsedMilliseconds < 200) return;
        _sinceReport.Restart();
        onProgress(_fraction, _received);
    }
}
