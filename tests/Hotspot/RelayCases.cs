using System.Net;
using System.Net.Sockets;
using ESNetauthPro.Gui.Services;

internal static class RelayCases
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static TcpListener Listen()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        socket.Start();
        return socket;
    }

    private static int Port(TcpListener socket) => ((IPEndPoint)socket.LocalEndpoint).Port;

    private static async Task CheckEof(NetworkStream peer, CancellationToken token, bool allowReset = false)
    {
        try
        {
            int count = await peer.ReadAsync(new byte[1], token);
            Check(count == 0, "Expected a closed stream");
        }
        catch (IOException) when (allowReset) { }
    }

    public static async Task RunAsync()
    {
        var host = IPAddress.Parse("192.168.5.129");
        bool Accept(string address, int prefix = 25) =>
            HotspotRelay.AllowsPeer(host, prefix, IPAddress.Parse(address));
        Check(Accept("192.168.5.130") && Accept("192.168.5.254"), "Valid peers rejected");
        Check(!Accept("192.168.5.128") && !Accept("192.168.5.129") && !Accept("192.168.5.255"),
            "Accepted subnet, self or broadcast");
        Check(!Accept("192.168.5.127") && !Accept("192.168.6.130") && !Accept("::1"),
            "Accepted an address outside the subnet");
        Check(Accept("192.168.6.130", 16) && Accept("192.168.5.130", 30) &&
            !Accept("192.168.5.130", 15) && !Accept("192.168.5.130", 31), "Prefix bounds");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var source = IPAddress.Parse("127.0.0.2");
        var network = new HotspotNetwork("offline", "127.0.0.1", 24, "loopback");
        using var stub = Listen();
        using var occupied = Listen();
        int corePort = Port(stub);
        int owned = 1;
        var relay = new HotspotRelay(Port(occupied), corePort,
            port => port == corePort && Volatile.Read(ref owned) != 0, loopbackTest: true);
        try
        {
            int port = relay.Start(network);
            Check(port > 0 && port != Port(occupied) && relay.Listening, "Exclusive port fallback");
            Check(relay.Start(network) == port, "Listener unnecessarily restarted");
            using (var client = new TcpClient(new IPEndPoint(source, 0)))
            {
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                using var kernel = await stub.AcceptTcpClientAsync(token);
                Check(((IPEndPoint)kernel.Client.RemoteEndPoint!).Address.Equals(source),
                    "Core cannot distinguish the hotspot relay");
                byte[] request = "CONNECT example.test:443 HTTP/1.1\r\n\r\n"u8.ToArray();
                var stream = client.GetStream();
                await stream.WriteAsync(request, token);
                client.Client.Shutdown(SocketShutdown.Send);
                var received = new byte[request.Length];
                await kernel.GetStream().ReadExactlyAsync(received, token);
                Check(request.SequenceEqual(received), "Corrupted upstream bytes");
                await CheckEof(kernel.GetStream(), token);
                byte[] reply = [5, 0, 255, 42, 0];
                await kernel.GetStream().WriteAsync(reply, token);
                kernel.Client.Shutdown(SocketShutdown.Send);
                received = new byte[reply.Length];
                await stream.ReadExactlyAsync(received, token);
                Check(reply.SequenceEqual(received), "Half-close lost return data");
                await CheckEof(stream, token);
            }

            Check(relay.Start(network, false) == port, "Routing toggle changed the alternate port");
            using (var client = new TcpClient(new IPEndPoint(source, 0)))
            {
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                using var kernel = await stub.AcceptTcpClientAsync(token);
                Check(((IPEndPoint)kernel.Client.RemoteEndPoint!).Address.Equals(IPAddress.Parse("127.0.0.3")),
                    "Proxy bypass did not reach the protected direct policy");
                await client.GetStream().WriteAsync("direct"u8.ToArray(), token);
                byte[] bytes = new byte[6];
                await kernel.GetStream().ReadExactlyAsync(bytes, token);
                Check(bytes.SequenceEqual("direct"u8.ToArray()), "Bypass relay corrupted traffic");
            }
            Check(relay.Start(network, true) == port, "Restoring normal policy changed the port");
            Volatile.Write(ref owned, 0);
            using (var client = new TcpClient(new IPEndPoint(source, 0)))
            {
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                using var kernel = await stub.AcceptTcpClientAsync(token);
                await CheckEof(kernel.GetStream(), token);
                await CheckEof(client.GetStream(), token, allowReset: true);
            }
            Volatile.Write(ref owned, 1);
            using (var client = new TcpClient(new IPEndPoint(source, 0)))
            {
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                using var kernel = await stub.AcceptTcpClientAsync(token);
                await client.GetStream().WriteAsync(new byte[] { 5, 1, 0 }, token);
                await kernel.GetStream().ReadExactlyAsync(new byte[3], token);
                Check(relay.ClientCount > 0, "Missing active client");
                relay.Stop();
                Check(!relay.Listening && relay.ClientCount == 0, "Stop did not drain");
                await CheckEof(client.GetStream(), token, allowReset: true);
                await CheckEof(kernel.GetStream(), token, allowReset: true);
            }
            Check(relay.Start(network) == port, "Temporary outage changed the endpoint");
            relay.Stop();
            int preferred = Port(occupied);
            occupied.Stop();
            Check(relay.Start(network with { Id = "new-hotspot" }) == preferred, "New hotspot did not try the free preferred port");
        }
        finally { relay.Stop(); }
    }
}
