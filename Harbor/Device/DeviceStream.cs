using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Harbor;

/// Byte stream to an iPhone service, tunnelled through Apple's USB service.
public sealed class DeviceStream : IDisposable
{
    private readonly Socket _socket;
    private Stream _stream;

    private DeviceStream(Socket socket)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: true);
    }

    /// Apple Devices and iTunes both run the service on this port; macOS has it built in.
    public static DeviceStream Open()
    {
        var windows = OperatingSystem.IsWindows();
        var socket = windows
            ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(windows ? new IPEndPoint(IPAddress.Loopback, 27015) : new UnixDomainSocketEndPoint("/var/run/usbmuxd"));
        }
        catch (SocketException)
        {
            socket.Dispose();
            throw new HarborException(HarborError.AppleServiceMissing);
        }
        return new DeviceStream(socket) { Timeout = 15_000 };
    }

    /// Milliseconds; 0 waits forever.
    public int Timeout { set => _socket.ReceiveTimeout = value; }

    public void StartTls(X509Certificate2 identity)
    {
        // The device presents its own self-signed pairing certificate.
        var tls = new SslStream(_stream, leaveInnerStreamOpen: false, (_, _, _, _) => true, (_, _, _, _, _) => identity);
        try
        {
            tls.AuthenticateAsClient("iPhone", [identity], SslProtocols.Tls12, checkCertificateRevocation: false);
        }
        catch (Exception e) when (e is AuthenticationException or IOException)
        {
            throw new HarborException(HarborError.Protocol, "TLS: " + (e.InnerException ?? e).Message);
        }
        _stream = tls;
    }

    public void ReadExactly(Span<byte> buffer)
    {
        try { _stream.ReadExactly(buffer); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new HarborException(HarborError.Disconnected); }
    }

    public byte[] Read(int count)
    {
        var buffer = new byte[count];
        ReadExactly(buffer);
        return buffer;
    }

    public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(Read(4));

    public void Write(ReadOnlySpan<byte> data)
    {
        try { _stream.Write(data); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new HarborException(HarborError.Disconnected); }
    }

    public void WriteInt32(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        Write(bytes);
    }

    public void SendPlist(object value, bool binary = false)
    {
        var body = binary ? Plist.Binary(value) : Plist.Xml(value);
        var packet = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(packet, body.Length);
        body.CopyTo(packet, 4);
        Write(packet);
    }

    public object ReceivePlist()
    {
        var size = ReadInt32();
        if (size is <= 0 or > 256 << 20) throw new HarborException(HarborError.Protocol, $"plist {size}");
        return Plist.Parse(Read(size));
    }

    public void Dispose() => _stream.Dispose();

    /// Unblocks pending reads and writes; safe to call from another thread.
    public void Abort() => _socket.Dispose();
}
