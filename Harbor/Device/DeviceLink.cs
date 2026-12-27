using System.Buffers.Binary;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Harbor;

public sealed record ConnectedDevice(string Udid, long MuxId);

/// Apple's USB multiplexer: lists iPhones and opens ports on them.
public static class UsbMux
{
    public static List<ConnectedDevice> Devices()
    {
        using var stream = DeviceStream.Open();
        var reply = Request(stream, new() { ["MessageType"] = "ListDevices" });
        return (reply.Get<object[]>("DeviceList") ?? []).OfType<Dictionary<string, object>>()
            .Select(d => (Id: d.Int("DeviceID"), Properties: d.Get<Dictionary<string, object>>("Properties")))
            .Where(d => d.Properties?.Get<string>("ConnectionType") == "USB" && d.Properties.Get<string>("SerialNumber") is not null)
            .Select(d => new ConnectedDevice(d.Properties!.Get<string>("SerialNumber")!, d.Id)).ToList();
    }

    /// The pairing Apple's software created when the user tapped "Trust".
    public static Dictionary<string, object> PairRecord(string udid)
    {
        using var stream = DeviceStream.Open();
        var reply = Request(stream, new() { ["MessageType"] = "ReadPairRecord", ["PairRecordID"] = udid });
        return reply.Get<byte[]>("PairRecordData") is { } data
            ? Plist.ParseDictionary(data) : throw new HarborException(HarborError.NotTrusted);
    }

    public static DeviceStream Connect(ConnectedDevice device, int port)
    {
        var stream = DeviceStream.Open();
        var reply = Request(stream, new()
        {
            ["MessageType"] = "Connect", ["DeviceID"] = device.MuxId,
            ["PortNumber"] = (int)BinaryPrimitives.ReverseEndianness((ushort)port)
        });
        if (reply.Int("Number") == 0) return stream;
        stream.Dispose();
        throw new HarborException(HarborError.Disconnected);
    }

    private static Dictionary<string, object> Request(DeviceStream stream, Dictionary<string, object> message)
    {
        message["ProgName"] = "Harbor";
        message["ClientVersionString"] = "Harbor";
        message["kLibUSBMuxVersion"] = 3;
        var body = Plist.Xml(message);
        var packet = new byte[16 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), 1);      // plist protocol
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), 8);      // plist message
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12), 1);
        body.CopyTo(packet, 16);
        stream.Write(packet);
        var size = BinaryPrimitives.ReadInt32LittleEndian(stream.Read(16)) - 16;
        if (size is <= 0 or > 16 << 20) throw new HarborException(HarborError.Protocol, "usbmuxd");
        return Plist.ParseDictionary(stream.Read(size));
    }
}

/// Authenticated session with the iPhone's lockdown daemon.
public sealed class Lockdown : IDisposable
{
    private readonly ConnectedDevice _device;
    private readonly DeviceStream _stream;
    private readonly X509Certificate2 _identity;
    private readonly byte[]? _escrowBag;

    public Lockdown(ConnectedDevice device)
    {
        _device = device;
        var record = UsbMux.PairRecord(device.Udid);
        if (record.Get<string>("HostID") is not { } hostId || record.Get<string>("SystemBUID") is not { } buid
            || record.Get<byte[]>("HostCertificate") is not { } certificate || record.Get<byte[]>("HostPrivateKey") is not { } key)
            throw new HarborException(HarborError.NotTrusted);
        _escrowBag = record.Get<byte[]>("EscrowBag");
        _identity = Identity(certificate, key);
        _stream = UsbMux.Connect(device, 62078);
        try
        {
            var session = Request(new() { ["Request"] = "StartSession", ["HostID"] = hostId, ["SystemBUID"] = buid });
            if (session.Get<bool>("EnableSessionSSL")) _stream.StartTls(_identity);
        }
        catch { Dispose(); throw; }
    }

    private static X509Certificate2 Identity(byte[] certificate, byte[] key)
    {
        using var pem = X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(certificate), Encoding.ASCII.GetString(key));
        // Windows TLS cannot use an in-memory PEM key until it has been through PKCS#12.
        return new X509Certificate2(pem.Export(X509ContentType.Pkcs12), (string?)null, X509KeyStorageFlags.Exportable);
    }

    public object? Value(string key, string? domain = null)
    {
        var message = new Dictionary<string, object> { ["Request"] = "GetValue", ["Key"] = key };
        if (domain is not null) message["Domain"] = domain;
        try { return Request(message).GetValueOrDefault("Value"); }
        catch (HarborException e) when (e.Error == HarborError.Lockdown) { return null; }
    }

    /// `whileLocked` hands over the escrow key from pairing, so the service can keep
    /// reading protected files after the iPhone locks itself.
    public DeviceStream StartService(string name, bool whileLocked = false)
    {
        var message = new Dictionary<string, object> { ["Request"] = "StartService", ["Service"] = name };
        if (whileLocked && _escrowBag is not null) message["EscrowBag"] = _escrowBag;
        var reply = Request(message);
        var service = UsbMux.Connect(_device, (int)reply.Int("Port"));
        try
        {
            if (reply.Get<bool>("EnableServiceSSL")) service.StartTls(_identity);
            return service;
        }
        catch { service.Dispose(); throw; }
    }

    private Dictionary<string, object> Request(Dictionary<string, object> message)
    {
        message["Label"] = "Harbor";
        _stream.SendPlist(message);
        var reply = _stream.ReceivePlist() as Dictionary<string, object> ?? throw new HarborException(HarborError.Protocol, "lockdown");
        if (reply.Get<string>("Error") is { } error)
            throw error switch
            {
                "InvalidHostID" or "InvalidPairRecord" or "PairingDialogResponsePending" or "UserDeniedPairing"
                    => new HarborException(HarborError.NotTrusted),
                "PasswordProtected" => new HarborException(HarborError.DeviceLocked),
                _ => new HarborException(HarborError.Lockdown, error),
            };
        return reply;
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _identity.Dispose();
    }
}

public sealed record DeviceInfo(string Name, string SystemVersion, IReadOnlyList<WhatsAppKind> Apps)
{
    public static DeviceInfo Read(ConnectedDevice device)
    {
        using var lockdown = new Lockdown(device);
        return new DeviceInfo(
            lockdown.Value("DeviceName") as string ?? "iPhone",
            lockdown.Value("ProductVersion") as string ?? "",
            InstalledApps(lockdown));
    }

    private static List<WhatsAppKind> InstalledApps(Lockdown lockdown)
    {
        using var service = lockdown.StartService("com.apple.mobile.installation_proxy");
        service.SendPlist(new Dictionary<string, object>
        {
            ["Command"] = "Lookup",
            ["ClientOptions"] = new Dictionary<string, object>
            {
                ["BundleIDs"] = WhatsAppKind.All.Select(k => (object)k.BundleId).ToArray(),
                ["ReturnAttributes"] = new object[] { "CFBundleIdentifier" }
            }
        });
        var found = (service.ReceivePlist() as Dictionary<string, object>)?.Get<Dictionary<string, object>>("LookupResult");
        return WhatsAppKind.All.Where(k => found?.ContainsKey(k.BundleId) == true).ToList();
    }
}
