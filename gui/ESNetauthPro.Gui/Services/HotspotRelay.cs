using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace ESNetauthPro.Gui.Services;

public interface IHotspotRelay
{
    int Start(HotspotNetwork network, bool useProxy = true);
    void Stop();
    int ClientCount { get; }
    bool Listening { get; }
}

// The controller serializes Start/Stop. Only this listener is exposed on the
// hotspot. The mixed inbound and management endpoints stay on loopback.
public sealed class HotspotRelay : IHotspotRelay
{
    private const int MaxClients = 256;
    private static readonly IPAddress PolicySource = IPAddress.Parse("127.0.0.2");
    private static readonly IPAddress UplinkSource = IPAddress.Parse("127.0.0.3");
    private bool _useProxy;
    private readonly int _preferredPort;
    private readonly int _corePort;
    private readonly Func<int, bool> _ownsProxy;
    private readonly bool _loopbackTest;
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private int _clients;
    private HotspotNetwork? _network;
    private int _port;

    public HotspotRelay(Func<int, bool> ownsProxy) : this(7898, 7899, ownsProxy, false) { }

    internal HotspotRelay(int preferredPort, int corePort, Func<int, bool> ownsProxy, bool loopbackTest)
    {
        _preferredPort = preferredPort;
        _corePort = corePort;
        _ownsProxy = ownsProxy;
        _loopbackTest = loopbackTest;
    }

    public int ClientCount => Volatile.Read(ref _clients);
    public bool Listening => _stop is { IsCancellationRequested: false } && !_worker.IsCompleted;

    public int Start(HotspotNetwork network, bool useProxy = true)
    {
        if (Listening && network == _network && _useProxy == useProxy) return _port;
        // Reuse the device setting after a policy switch or a transient outage.
        int preferred = network == _network && _port > 0 ? _port : _preferredPort;
        Stop();
        var address = IPAddress.Parse(network.Address);
        if (_loopbackTest ? !address.Equals(IPAddress.Loopback) : !HotspotNetwork.IsValidHost(address, network.PrefixLength))
            throw new ArgumentException("热点 IPv4 地址或前缀无效。", nameof(network));

        TcpListener listener;
        try { listener = Listen(address, preferred); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            // An existing exclusive Windows listener can also produce WSAEACCES.
            listener = Listen(address, 0);
        }
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _network = network;
        _useProxy = useProxy;
        var stop = _stop = new CancellationTokenSource();
        _worker = Task.Run(() => AcceptAsync(listener, address, network.PrefixLength, stop));
        return _port;
    }

    private static TcpListener Listen(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        try { listener.Start(64); return listener; }
        catch { listener.Stop(); throw; }
    }

    public void Stop()
    {
        if (_stop is not { } stop) return;
        _stop = null;
        stop.Cancel();
        try { _worker.GetAwaiter().GetResult(); }
        finally { stop.Dispose(); }
    }

    internal static bool AllowsPeer(IPAddress host, int prefix, IPAddress peer)
    {
        if (prefix is < 16 or > 30 || host.AddressFamily != AddressFamily.InterNetwork ||
            peer.AddressFamily != AddressFamily.InterNetwork || peer.Equals(host)) return false;
        uint mask = uint.MaxValue << (32 - prefix);
        uint subnet = BinaryPrimitives.ReadUInt32BigEndian(host.GetAddressBytes()) & mask;
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
        return (ip & mask) == subnet && ip != subnet && ip != (subnet | ~mask);
    }

    private async Task AcceptAsync(TcpListener listener, IPAddress host, int prefix, CancellationTokenSource stop)
    {
        var active = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    active.RemoveAll(static task => task.IsCompleted);
                    if (active.Count >= MaxClients || client.Client.RemoteEndPoint is not IPEndPoint peer ||
                        !AllowsPeer(host, prefix, peer.Address)) continue;
                    active.Add(ForwardAsync(client, stop.Token));
                    client = null; // ForwardAsync now owns this socket.
                }
                catch (SocketException e) when (client != null ||
                    e.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset)
                {
                    // A peer that disconnects during accept must not end other sessions.
                }
                finally { client?.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException) { /* Adapter lost. The next inspection can bind a new listener. */ }
        finally
        {
            listener.Stop();
            stop.Cancel();
            await Task.WhenAll(active).ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(TcpClient client, CancellationToken stopping)
    {
        Interlocked.Increment(ref _clients);
        try
        {
            using var core = new TcpClient(new IPEndPoint(_useProxy ? PolicySource : UplinkSource, 0)) { NoDelay = true };
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            client.NoDelay = true;
            lifetime.CancelAfter(TimeSpan.FromSeconds(5));
            await core.ConnectAsync(IPAddress.Loopback, _corePort, lifetime.Token).ConfigureAwait(false);
            // Never send even the first request to a replacement process.
            if (!_ownsProxy(_corePort)) return;
            lifetime.CancelAfter(TimeSpan.FromSeconds(30));
            // Get both streams before either pump can complete synchronously and
            // half-close its peer. GetStream() can throw after Shutdown(Send).
            var fromDevice = client.GetStream();
            var fromCore = core.GetStream();
            await Task.WhenAll(CopyAsync(fromDevice, fromCore, core.Client, lifetime),
                               CopyAsync(fromCore, fromDevice, client.Client, lifetime))
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or InvalidOperationException) { }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref _clients);
        }
    }

    private static async Task CopyAsync(NetworkStream input, NetworkStream output, Socket destination,
                                        CancellationTokenSource lifetime)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (true)
            {
                int n = await input.ReadAsync(buffer.AsMemory(), lifetime.Token).ConfigureAwait(false);
                if (n == 0) break;
                lifetime.CancelAfter(TimeSpan.FromMinutes(15));
                await output.WriteAsync(buffer.AsMemory(0, n), lifetime.Token).ConfigureAwait(false);
            }
            // TCP half-close must still allow a response in the reverse direction.
            destination.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            lifetime.Cancel();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
