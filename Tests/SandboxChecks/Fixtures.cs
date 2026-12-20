using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NPP.SandboxChecks;

internal static class Wire
{
    internal static async Task<byte[]> ReadAsync(Stream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    internal static async Task<string> ReadMessageAsync(Stream stream, CancellationToken token)
    {
        var size = BinaryPrimitives.ReadInt32BigEndian(await ReadAsync(stream, 4, token));
        if (size is < 0 or > 1_048_576) throw new InvalidDataException("Invalid fixture frame length.");
        return Encoding.UTF8.GetString(await ReadAsync(stream, size, token));
    }

    internal static async Task WriteMessageAsync(Stream stream, string message, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
        await stream.WriteAsync(size, token);
        await stream.WriteAsync(bytes, token);
    }

    internal static byte[] DnsReply(byte[] query, byte lastOctet)
    {
        var response = new byte[query.Length + 16];
        query.CopyTo(response, 0);
        response[2] = 0x81;
        response[3] = 0x80;
        response[6] = 0;
        response[7] = 1;
        new byte[] { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 192, 0, 2, lastOctet }
            .CopyTo(response, query.Length);
        return response;
    }

    internal static async Task ServeMessageAsync(Stream stream, string prefix, CancellationToken token)
    {
        string message;
        do
        {
            message = await ReadMessageAsync(stream, token);
            if (message.StartsWith("half|", StringComparison.Ordinal))
            {
                var end = new byte[1];
                if (await stream.ReadAsync(end, token) != 0) throw new InvalidDataException("Expected FIN.");
            }
            await WriteMessageAsync(stream, prefix + "|" + message, token);
        } while (message.StartsWith("keep|", StringComparison.Ordinal));
    }
}

internal sealed class DirectFixture : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TcpListener _tcp = new(IPAddress.Any, 0);
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Any, 0));
    private readonly UdpClient _dns = new(new IPEndPoint(IPAddress.Any, 53));
    private readonly ConcurrentBag<Task> _tasks = [];
    internal int TcpPort => ((IPEndPoint)_tcp.LocalEndpoint).Port;
    internal int UdpPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    internal DirectFixture()
    {
        _tcp.Start();
        _tasks.Add(AcceptAsync());
        _tasks.Add(ReceiveAsync(_udp, false));
        _tasks.Add(ReceiveAsync(_dns, true));
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _tcp.AcceptTcpClientAsync(_stop.Token);
                _tasks.Add(ServeAsync(client));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
            try { await Wire.ServeMessageAsync(client.GetStream(), "DIRECT", _stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ReceiveAsync(UdpClient socket, bool dns)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var packet = await socket.ReceiveAsync(_stop.Token);
                var response = dns ? Wire.DnsReply(packet.Buffer, 10)
                    : Encoding.UTF8.GetBytes("DIRECT|" + Encoding.UTF8.GetString(packet.Buffer));
                await socket.SendAsync(response, packet.RemoteEndPoint, _stop.Token);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _tcp.Stop();
        _udp.Dispose();
        _dns.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _stop.Dispose();
    }
}

internal sealed record ProxyObservation(string Protocol, string Host, int Port);

internal sealed class SocksFixture : IAsyncDisposable
{
    internal const string ObservationTarget = "203.0.113.55";
    internal const int ObservationHttpPort = 18080;
    internal const int ObservationTlsPort = 18443;
    internal const int ObservationResponseBytes = 65536;
    private static readonly Lazy<X509Certificate2> ObservationCertificate = new(() =>
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=traffic-tls.example.test", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
    });
    private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _tasks = [];
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private int _accepted;
    internal ConcurrentQueue<ProxyObservation> Observations { get; } = new();
    internal int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;
    internal int Accepted => Volatile.Read(ref _accepted);
    internal bool StallHandshakes { get; set; }

    internal SocksFixture()
    {
        _tcp.Start();
        _tasks.Add(AcceptAsync());
        _tasks.Add(ReceiveUdpAsync());
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _tcp.AcceptTcpClientAsync(_stop.Token);
                _clients.Add(client);
                Interlocked.Increment(ref _accepted);
                _tasks.Add(ServeAsync(client));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            if (StallHandshakes)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
                return;
            }
            var greeting = await Wire.ReadAsync(stream, 2, _stop.Token);
            await Wire.ReadAsync(stream, greeting[1], _stop.Token);
            await stream.WriteAsync(new byte[] { 5, 0 }, _stop.Token);
            var header = await Wire.ReadAsync(stream, 4, _stop.Token);
            var addressBytes = header[3] switch
            {
                1 => await Wire.ReadAsync(stream, 4, _stop.Token),
                4 => await Wire.ReadAsync(stream, 16, _stop.Token),
                _ => throw new InvalidDataException("Only literal IP requests belong in transparent-routing checks.")
            };
            var portBytes = await Wire.ReadAsync(stream, 2, _stop.Token);
            var host = new IPAddress(addressBytes).ToString();
            var port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
            if (header[1] == 1)
            {
                Observations.Enqueue(new("TCP", host, port));
                await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, _stop.Token);
                if (host == ObservationTarget && port is ObservationHttpPort or ObservationTlsPort)
                {
                    try { await ServeObservationAsync(stream, port, _stop.Token); }
                    catch (Exception exception) when (!_stop.IsCancellationRequested) { Console.Error.WriteLine(exception); }
                }
                else
                    await Wire.ServeMessageAsync(stream, "PROXIED", _stop.Token);
            }
            else if (header[1] == 3)
            {
                var reply = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 };
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)((IPEndPoint)_udp.Client.LocalEndPoint!).Port);
                await stream.WriteAsync(reply, _stop.Token);
                var buffer = new byte[1];
                while (await stream.ReadAsync(buffer, _stop.Token) > 0) { }
            }
            else throw new InvalidDataException("Unexpected SOCKS command.");
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task ServeObservationAsync(Stream stream, int port, CancellationToken token)
    {
        if (port == ObservationHttpPort)
        {
            await SendHttpResponseAsync(stream, token);
            return;
        }
        using var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = ObservationCertificate.Value
        }, token);
        await SendHttpResponseAsync(tls, token);
    }

    private static async Task SendHttpResponseAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {ObservationResponseBytes}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(new byte[ObservationResponseBytes], token);
    }

    private async Task ReceiveUdpAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var packet = await _udp.ReceiveAsync(_stop.Token);
                var bytes = packet.Buffer;
                var addressLength = bytes[3] == 1 ? 4 : 16;
                var headerLength = 4 + addressLength + 2;
                var host = new IPAddress(bytes.AsSpan(4, addressLength)).ToString();
                var port = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4 + addressLength));
                Observations.Enqueue(new("UDP", host, port));
                var payload = bytes[headerLength..];
                var response = port == 53 ? Wire.DnsReply(payload, 20)
                    : Encoding.UTF8.GetBytes("PROXIED|" + Encoding.UTF8.GetString(payload));
                var reply = new byte[headerLength + response.Length];
                bytes.AsSpan(0, headerLength).CopyTo(reply);
                response.CopyTo(reply, headerLength);
                await _udp.SendAsync(reply, packet.RemoteEndPoint, _stop.Token);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _tcp.Stop();
        _udp.Dispose();
        foreach (var client in _clients) client.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _stop.Dispose();
    }
}
