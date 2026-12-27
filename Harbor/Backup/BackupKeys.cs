using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Claunia.PropertyList;

namespace Harbor;

/// Unlocks an encrypted backup: password → key bag → per-file keys.
public sealed class BackupKeys
{
    public sealed record FileKey(byte[] Key, long? Size);

    private readonly Dictionary<uint, byte[]> _classKeys = [];

    public BackupKeys(byte[] keyBag, string password)
    {
        var header = new Dictionary<string, byte[]>();
        var classes = new List<Dictionary<string, byte[]>>();
        for (var offset = 0; offset + 8 <= keyBag.Length;)
        {
            var tag = Encoding.ASCII.GetString(keyBag, offset, 4);
            var length = BinaryPrimitives.ReadInt32BigEndian(keyBag.AsSpan(offset + 4));
            if (length < 0 || offset + 8 + length > keyBag.Length) break;
            var value = keyBag[(offset + 8)..(offset + 8 + length)];
            offset += 8 + length;
            // The first UUID belongs to the bag; each later one starts a class key.
            if (tag == "UUID" && header.ContainsKey("UUID")) classes.Add([]);
            (classes.Count == 0 ? header : classes[^1])[tag] = value;
        }
        if (!header.TryGetValue("SALT", out var salt) || !header.TryGetValue("ITER", out var rounds))
            throw new HarborException(HarborError.NotABackup);

        var secret = Encoding.UTF8.GetBytes(password);
        if (header.TryGetValue("DPSL", out var outerSalt) && header.TryGetValue("DPIC", out var outerRounds))      // iOS 10.2 and later
            secret = Rfc2898DeriveBytes.Pbkdf2(secret, outerSalt, (int)UInt32(outerRounds), HashAlgorithmName.SHA256, 32);
        var key = Rfc2898DeriveBytes.Pbkdf2(secret, salt, (int)UInt32(rounds), HashAlgorithmName.SHA1, 32);

        foreach (var entry in classes)
        {
            if (!entry.TryGetValue("WPKY", out var wrapped) || !entry.TryGetValue("CLAS", out var id)
                || !entry.TryGetValue("WRAP", out var wrap) || (UInt32(wrap) & 2) == 0) continue;      // 2: wrapped with the password
            _classKeys[UInt32(id)] = Unwrap(wrapped, key) ?? throw new HarborException(HarborError.WrongPassword);
        }
        if (_classKeys.Count == 0) throw new HarborException(HarborError.WrongPassword);
    }

    /// A wrapped key is prefixed with its little-endian protection class.
    public FileKey Unwrap(byte[] wrappedKey, long? size)
    {
        var id = BinaryPrimitives.ReadUInt32LittleEndian(wrappedKey);
        if (!_classKeys.TryGetValue(id, out var classKey) || Unwrap(wrappedKey.AsSpan(4), classKey) is not { } key)
            throw new HarborException(HarborError.WrongPassword);
        return new FileKey(key, size);
    }

    /// `archived` is the Manifest's keyed-archived MBFile record.
    public FileKey? ForFile(byte[] archived)
    {
        var archive = (NSDictionary)PropertyListParser.Parse(archived);
        var objects = (NSArray)archive["$objects"];
        NSObject Resolve(NSObject value) => value is UID uid ? objects[(int)uid.ToUInt64()] : value;

        if (Resolve(((NSDictionary)archive["$top"])["root"]) is not NSDictionary record
            || !record.TryGetValue("EncryptionKey", out var reference)) return null;
        var data = Resolve(reference) switch
        {
            NSData plain => plain.Bytes,
            NSDictionary wrapper when wrapper.TryGetValue("NS.data", out var inner) && inner is NSData nested => nested.Bytes,
            _ => null
        };
        if (data is null) return null;
        long? size = record.TryGetValue("Size", out var length) && length is NSNumber number ? number.ToLong() : null;
        return Unwrap(data, size);
    }

    public static void Decrypt(string source, string destination, FileKey file)
    {
        using var aes = Aes.Create();
        aes.Key = file.Key;
        aes.IV = new byte[16];
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var output = File.Create(destination);
        using (var decryptor = aes.CreateDecryptor())
        using (var input = new CryptoStream(File.OpenRead(source), decryptor, CryptoStreamMode.Read))
            input.CopyTo(output, 1 << 20);
        // Drop the block padding.
        if (file.Size is { } size && output.Length > size) output.SetLength(size);
    }

    private static uint UInt32(byte[] bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);

    /// RFC 3394 key unwrap; null when the integrity check fails.
    private static byte[]? Unwrap(ReadOnlySpan<byte> wrapped, byte[] key)
    {
        var n = wrapped.Length / 8 - 1;
        if (n < 1 || wrapped.Length % 8 != 0) return null;
        using var aes = Aes.Create();
        aes.Key = key;
        var a = BinaryPrimitives.ReadUInt64BigEndian(wrapped);
        var r = wrapped[8..].ToArray();
        var block = new byte[16];
        for (var j = 5; j >= 0; j--)
            for (var i = n; i >= 1; i--)
            {
                BinaryPrimitives.WriteUInt64BigEndian(block, a ^ (ulong)(n * j + i));
                r.AsSpan((i - 1) * 8, 8).CopyTo(block.AsSpan(8));
                var plain = aes.DecryptEcb(block, PaddingMode.None);
                a = BinaryPrimitives.ReadUInt64BigEndian(plain);
                plain.AsSpan(8).CopyTo(r.AsSpan((i - 1) * 8));
            }
        return a == 0xA6A6A6A6A6A6A6A6 ? r : null;
    }
}
