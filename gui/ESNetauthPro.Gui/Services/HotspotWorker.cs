using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace ESNetauthPro.Gui.Services;

// The DLL owns process-wide Go state. The isolated worker owns its own
// controller, resolver, packet stack and policy, independent of the desktop.
internal sealed class HotspotWorker : IGatewayWorker
{
    private const string Prefix = "ESNetauth.Gateway.";
    private const string GeoSite = "GeoSite.dat", GeoIp = "geoip.metadb";
    private Process? _child;
    private bool _capture;
    private const int DriverReleaseError = 67;
    private string? _home;
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    internal sealed record Command(string Op, GatewayPlan? Plan = null, Guid SessionId = default);
    internal sealed record Reply(GatewayStats? Stats, string Error = "");

    public string TunnelAddress { get; private set; } = GatewayPlan.Address;
    public bool Running => _child is { HasExited:false } && _pipe is { IsConnected:true };
    public void Start(GatewayPlan plan)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath == null ||
            Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动共享需要 Windows 单文件正式版。");
        if (_child != null) throw new InvalidOperationException("热点进程尚未退出。");
        _capture = !plan.Options.Legacy;
        string pipeName = Prefix + Guid.NewGuid().ToString("N");
        try
        {
            _pipe = new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            var start = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=AppContext.BaseDirectory,
                ArgumentList={"--hotspot-worker",pipeName}
            };
            _child = Process.Start(start) ?? throw new InvalidOperationException("无法创建热点服务进程。");
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _pipe.WaitForConnectionAsync(wait.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle,out var pid) || pid != _child.Id)
                throw new InvalidOperationException("热点进程身份校验失败。");
            _reader = new(_pipe, Encoding.UTF8, false, 4096, true);
            _writer = new(_pipe, new UTF8Encoding(false), 4096, true) { AutoFlush=true };
            var sessionId = Guid.NewGuid();
            _home = GatewaySession.HomePath(sessionId);
            var stats = Exchange(new("start",plan,sessionId),25).Stats;
            if (plan.Options.Legacy)
            {
                if (stats == null || !Candidates.Contains(stats.TunnelAddress))
                    throw new InvalidOperationException("未确认热点专用网卡地址。");
                TunnelAddress = stats.TunnelAddress;
            }
            else if (stats?.Ingress == null || stats.TunnelAddress.Length!=0)
                throw new InvalidOperationException("网卡直收未就绪。");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private Reply Exchange(Command cmd, int seconds)
    {
        if (!Running || _reader == null || _writer == null)
            throw new InvalidOperationException("热点转发进程已停止。");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        _writer.WriteLineAsync(JsonSerializer.Serialize(cmd).AsMemory(), deadline.Token).GetAwaiter().GetResult();
        string? line = _reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult();
        if (line == null || JsonSerializer.Deserialize<Reply>(line) is not { } reply)
            throw new InvalidOperationException("热点服务未正常响应。");
        if (reply.Error.Length > 0) throw new InvalidOperationException(reply.Error);
        return reply;
    }

    public void UpdateLinks(GatewayPlan plan) => Exchange(new("update",plan),6);
    public GatewayStats Read() => Exchange(new("stats"),6).Stats ??
        throw new InvalidOperationException("未收到热点状态。");

    public void Stop()
    {
        // Closing the channel also stops the worker on unexpected parent exit.
        _pipe?.Dispose();
        _pipe=null;
        _writer=null;
        _reader=null;
        if (_child == null) return;
        if (!_child.HasExited && !_child.WaitForExit(4500))
        {
            _child.Kill();
            if (!_child.WaitForExit(2500)) throw new InvalidOperationException("热点进程尚未退出。");
        }
        bool driverUncertain=_capture && _child.ExitCode is not (0 or 1 or 2);
        _child.Dispose();
        _child=null;
        // The MMDB can remain memory-mapped by the DLL until process exit.
        if (_home!=null) CleanupHome(_home);
        _home=null;
        if (driverUncertain) throw new IngressCleanupException();
    }

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out uint pid);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);

    internal static int RunChild(string name)
    {
        if (!OperatingSystem.IsWindows() || !name.StartsWith(Prefix,StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..],"N",out _)) return 2;
        try
        {
            using var channel = new NamedPipeClientStream(".",name,PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            channel.Connect(8000);
            if (!GetNamedPipeServerProcessId(channel.SafePipeHandle,out uint pid) || pid==Environment.ProcessId) return 2;
            using var parent=Process.GetProcessById((int)pid);
            if (!string.Equals(parent.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))
                return 2;
            using var reader = new StreamReader(channel,Encoding.UTF8,false,4096,true);
            using var writer = new StreamWriter(channel,new UTF8Encoding(false),4096,true){AutoFlush=true};
            using var session = new GatewaySession();
            return Serve(reader,writer,session.Execute);
        }
        catch (IngressCleanupException) { return DriverReleaseError; }
        catch { return 1; }
    }

    internal static int Serve(TextReader reader, TextWriter writer, Func<Command,GatewayStats> execute)
    {
        bool started=false;
        Reply? fault=null;
        while (reader.ReadLine() is { } line)
        {
            if (fault==null)
            {
                try
                {
                    var cmd=JsonSerializer.Deserialize<Command>(line) ?? throw new InvalidDataException();
                    if (started == (cmd.Op=="start")) throw new InvalidDataException();
                    var stats=execute(cmd);
                    started=true;
                    writer.WriteLine(JsonSerializer.Serialize(new Reply(stats)));
                    continue;
                }
                catch (Exception ex)
                {
                    fault=new(null,ex is InvalidOperationException
                        ? ex.Message : "无法启动或更新热点专用内核。请确认网卡、节点与管理员权限。");
                }
            }
            // After startup the parent must restore ICS before we drop the TUN.
            // Report errors without executing further commands, waiting for EOF.
            writer.WriteLine(JsonSerializer.Serialize(fault));
            if (!started) return 1;
        }
        return fault==null ? 0 : 1;
    }

    internal static readonly string[] Candidates = [GatewayPlan.Address, "198.19.253.1", "198.19.192.1",
        "198.19.128.1", "198.19.64.1", "198.19.32.1", "198.19.16.1", "198.19.1.1"];

    internal static string SelectAddress(IEnumerable<string> names,
        IEnumerable<(IPAddress Address,int Prefix)> addresses)
    {
        if (names.Contains(GatewayPlan.Device,StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("已有同名热点专用网卡，未接管现有接口。");
        var existing = addresses.ToArray();
        foreach (var candidate in Candidates)
        {
            var ip = IPAddress.Parse(candidate);
            if (!existing.Any(a => WindowsHotspotPlatform.Overlaps(ip,30,a.Address,a.Prefix))) return candidate;
        }
        throw new InvalidOperationException("热点专用网段与现有网卡冲突，所有备用网段均不可用。");
    }

    internal static bool ValidDatabase(FileAttributes attributes, long length) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) == 0 &&
        length is >= 1 and <= 64L*1024*1024;

    internal static void CopyGeoData(GatewayPlan plan, string source, string home)
    {
        if (plan.CnDomain) Copy(GeoSite);
        if (plan.CnIp) Copy(GeoIp);

        void Copy(string name)
        {
            try
            {
                var file = new FileInfo(Path.Combine(source,name));
                if (!file.Exists || !ValidDatabase(file.Attributes,file.Length))
                    throw new IOException();
                using var src = file.OpenRead();
                if (src.Length!=file.Length || !ValidDatabase(File.GetAttributes(file.FullName),src.Length))
                    throw new IOException();
                using var dst = new FileStream(Path.Combine(home,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                src.CopyTo(dst);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"热点规则库 {name} 缺失或不可用，请更新或恢复内置规则库后重试。",ex);
            }
        }
    }

    internal static void CleanupHome(string home)
    {
        // Never recursively follow unknown directories in an elevated process.
        var dir = new DirectoryInfo(home);
        if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach(string name in new[]{"gateway.yaml","routes.yaml","routes.yaml.next","proxy-nodes.yaml","cache.db",GeoSite,GeoIp})
        {
            try { File.Delete(Path.Combine(home,name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        try { dir.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class GatewaySession : IDisposable
{
    private HotspotRoute? _route;
    private HotspotIngress? _ingress;
    private readonly HttpClient _api = new(new HttpClientHandler {UseProxy=false, AllowAutoRedirect=false, UseCookies=false})
        {Timeout=TimeSpan.FromSeconds(3),MaxResponseContentBufferSize=8*1024*1024};
    private readonly object _routeGate=new();
    private Timer? _watchdog;
    private Exception? _routeError;
    private long _initialSent, _initialReceived;
    private string? _home;
    private int _port;
    private StopCore? _stop;
    private string[] _nodes = [];
    private GatewayPlan? _plan;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StartCore([MarshalAs(UnmanagedType.LPUTF8Str)]string home, [MarshalAs(UnmanagedType.LPUTF8Str)]string config);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StopCore();

    internal static string HomePath(Guid sessionId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ESNetauth-Gateway-"+sessionId.ToString("N"));

    private static string PrivateHome(Guid sessionId)
    {
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.SetOwner(admin);
        foreach (var sid in new[]{admin,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
            acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        var dir = new DirectoryInfo(HomePath(sessionId));
        dir.Create(acl);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || !dir.GetAccessControl().AreAccessRulesProtected)
            throw new InvalidOperationException("无法保护热点配置目录。");
        return dir.FullName;
    }

    private HttpResponseMessage Request(HttpMethod method,string path,object? body=null)
    {
        if (!ProxyOwner.OwnsLoopback(_port))
            throw new InvalidOperationException("热点控制端口归属校验失败。");
        using var req = new HttpRequestMessage(method,path);
        if (body!=null) req.Content = new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json");
        var response = _api.Send(req);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new InvalidOperationException("热点转发服务拒绝了配置请求。请检查线路和节点。");
    }

    private JsonDocument GetJson(string path)
    {
        using var res=Request(HttpMethod.Get,path);
        using var stream=res.Content.ReadAsStream();
        return JsonDocument.Parse(stream);
    }

    public GatewayStats Execute(HotspotWorker.Command cmd)
    {
        switch (cmd.Op)
        {
            case "start" when cmd.Plan != null && cmd.SessionId!=Guid.Empty: Open(cmd.Plan,cmd.SessionId); break;
            case "update" when cmd.Plan != null: Update(cmd.Plan); break;
            case "stats": break;
            default: throw new InvalidDataException();
        }
        return Read();
    }

    private void Open(GatewayPlan plan,Guid sessionId)
    {
        if (_home!=null) throw new InvalidOperationException("已有热点实例。");
        if (plan.Options.Legacy)
        {
            // Wintun may reopen an existing adapter by name even when down.
            if (plan.Ingress!=null) throw new InvalidOperationException("共享模式不一致。");
            var nics = NetworkInterface.GetAllNetworkInterfaces();
            string address = HotspotWorker.SelectAddress(nics.Select(n => n.Name),
                nics.SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => (a.Address,a.PrefixLength))));
            plan = plan with { TunnelAddress = address };
            _route = new HotspotRoute(address);
        }
        else if (plan.Ingress==null) throw new InvalidOperationException("缺少移动热点网卡标识。");
        _home=PrivateHome(sessionId);
        HotspotWorker.CopyGeoData(plan,AppContext.BaseDirectory,_home);
        string conf=Path.Combine(_home,"gateway.yaml");
        using (var probe=new TcpListener(IPAddress.Loopback,0) { ExclusiveAddressUse=true })
        {
            probe.Start();
            _port=((IPEndPoint)probe.LocalEndpoint).Port;
        }
        string secret=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _api.BaseAddress=new Uri($"http://127.0.0.1:{_port}/");
        _api.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",secret);
        if (plan.Options.UseProxy)
        {
            var provider = new FileInfo(Path.Combine(AppContext.BaseDirectory,"proxy-nodes.yaml"));
            if (!provider.Exists || provider.Length is < 1 or > 8388608 ||
                provider.LastWriteTimeUtc.Ticks!=plan.Revision || provider.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("请先更新有效的代理节点，再重试热点共享。");
            using var src = provider.OpenRead();
            using var dst = File.Create(Path.Combine(_home,"proxy-nodes.yaml"));
            src.CopyTo(dst);
        }
        File.WriteAllText(Path.Combine(_home,"routes.yaml"),plan.RenderLinks());
        File.WriteAllText(conf,plan.Render(_port,secret));
        var lib=NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,"mihomo.dll"),
            typeof(GatewaySession).Assembly,DllImportSearchPath.AssemblyDirectory|DllImportSearchPath.System32);
        var start=Marshal.GetDelegateForFunctionPointer<StartCore>(NativeLibrary.GetExport(lib,"mihomo_start"));
        _stop=Marshal.GetDelegateForFunctionPointer<StopCore>(NativeLibrary.GetExport(lib,"mihomo_stop"));
        if (start(_home,conf)!=0)
            throw new InvalidOperationException(plan.CnDomain || plan.CnIp
                ? "热点专用内核启动失败，请检查国内规则库、驱动、节点配置及管理员权限。"
                : "热点专用内核启动失败，请核对节点配置及管理员权限。");
        File.Delete(conf);
        ValidateUplink(plan);
        if (plan.Options.UseProxy)
        {
            using var info=GetJson("proxies/selected");
            _nodes=info.RootElement.GetProperty("all").EnumerateArray().Select(n=>n.GetString())
                .OfType<string>().Where(n=>n.Length>0 && n!="REJECT").ToArray();
            if (_nodes.Length==0) throw new InvalidOperationException("没有可用的热点代理节点。");
            if (plan.Options.Node.Length!=0)
            {
                if (!_nodes.Contains(plan.Options.Node,StringComparer.Ordinal))
                    throw new InvalidOperationException("所选热点节点已失效，请重新选择。");
                using var selected=Request(HttpMethod.Put,"proxies/selected",new {name=plan.Options.Node});
            }
        }
        if (!plan.Options.Legacy)
        {
            _ingress=HotspotIngress.Open(plan.Ingress!,lib);
            _plan=plan;
            return;
        }
        // Windows can still be completing duplicate address detection.
        for(int i=0;i<20;i++)
        {
            if (WindowsHotspotPlatform.ReadActiveAddresses().Any(a =>
                a.Name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase) &&
                a.Address.ToString()==plan.TunnelAddress)) break;
            Thread.Sleep(100);
        }
        _route!.Acquire();
        var baseline=Counters();
        _initialSent=baseline.BytesSent;
        _initialReceived=baseline.BytesReceived;
        _plan=plan;
        _watchdog=new Timer(_=>CheckRoute(),null,1000,1000);
    }

    private void ValidateUplink(GatewayPlan plan)
    {
        using var group=GetJson("proxies/uplink");
        plan.ValidateUplink(group.RootElement);
    }

    private static IPv4InterfaceStatistics Counters() => NetworkInterface.GetAllNetworkInterfaces()
        .Single(n=>n.Name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase)).GetIPv4Statistics();

    // Parent polling may stall in HNetShare. Continue checking the route
    // independently, never renewing it from this timer.
    private void CheckRoute()
    {
        lock (_routeGate)
        {
            if (_watchdog==null || _routeError!=null) return;
            try { _route!.Recheck(); }
            catch (Exception ex) { _routeError=ex; }
        }
    }

    private void Update(GatewayPlan plan)
    {
        if (_plan==null || !_plan.SameCore(plan) || _plan.Ingress!=plan.Ingress || _home==null)
            throw new InvalidOperationException("热点配置已变化，请重新开启。");
        string file=Path.Combine(_home,"routes.yaml");
        File.WriteAllText(file+".next",plan.RenderLinks());
        File.Move(file+".next",file,true);
        using var refreshed=Request(HttpMethod.Put,"providers/proxies/routes");
        ValidateUplink(plan);
        _plan=plan with { TunnelAddress=_plan.TunnelAddress };
    }

    private GatewayStats Read()
    {
        if (_plan==null) throw new InvalidOperationException("热点服务尚未就绪。");
        string routeDetail="";
        if (_plan.Options.Legacy) lock (_routeGate)
        {
            if (_routeError!=null) throw new InvalidOperationException("热点路由检查失败，已停止续期。" + (_routeError is InvalidOperationException ? _routeError.Message : ""),_routeError);
            _route!.Renew();
            routeDetail = _route.RouteDetail;
        }
        using var stats=GetJson("connections");
        int count=0;
        if (stats.RootElement.TryGetProperty("connections",out var list) && list.ValueKind==JsonValueKind.Array)
            foreach(var row in list.EnumerateArray())
                if (row.TryGetProperty("metadata",out var meta) && meta.TryGetProperty("type",out var type) &&
                    string.Equals(type.GetString(),"Tun",StringComparison.OrdinalIgnoreCase)) count++;
        var routes = RouteMeter.ReadCore();
        var loops = RouteMeter.ReadLoops();
        if (!_plan.Options.Legacy)
        {
            var packets=_ingress!.Snapshot();
            return new(count,packets.Upload,packets.Download,_nodes,routes.Direct,routes.Proxy,
                Environment.ProcessId,"",loops.Blocked,loops.LastUnix,Ingress:packets.Counters);
        }
        // Legacy adapter deltas may include traffic from the host itself.
        var counters=Counters();
        return new(count,Math.Max(0,counters.BytesSent-_initialSent),Math.Max(0,counters.BytesReceived-_initialReceived),
            _nodes,routes.Direct,routes.Proxy,Environment.ProcessId,_plan.TunnelAddress,loops.Blocked,loops.LastUnix,routeDetail);
    }

    public void Dispose()
    {
        _api.Dispose();
        try
        {
            _ingress?.Dispose();
            lock (_routeGate)
            {
                _watchdog?.Dispose();
                _watchdog=null;
                _route?.Dispose();
            }
        }
        finally
        {
            try { _stop?.Invoke(); }
            finally { if (_home!=null) HotspotWorker.CleanupHome(_home); }
        }
    }
}
