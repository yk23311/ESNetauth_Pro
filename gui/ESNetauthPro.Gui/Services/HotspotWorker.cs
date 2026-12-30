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

// The DLL owns process-wide Go state. An isolated process allows two TUNs
// with separate controllers and no config reload of the desktop instance.
internal sealed class HotspotWorker : IGatewayWorker
{
    private const string Prefix = "ESNetauth.Gateway.";
    private Process? _child;
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    internal sealed record Command(string Op, GatewayPlan? Plan = null);
    internal sealed record Reply(GatewayStats? Stats, string Error = "");

    public bool Running => _child is { HasExited:false } && _pipe is { IsConnected:true };
    public void Start(GatewayPlan plan)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath == null ||
            Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动共享需要 Windows 单文件正式版。");
        if (_child != null) throw new InvalidOperationException("热点进程尚未退出。");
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
            Exchange(new("start",plan),25);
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
        _child.Dispose();
        _child=null;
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

    internal static void EnsureAvailable(string name, IEnumerable<(IPAddress Address,int Prefix)> addresses)
    {
        if (name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase) ||
            addresses.Any(a => WindowsHotspotPlatform.Overlaps(IPAddress.Parse(GatewayPlan.Address),30,a.Address,a.Prefix)))
            throw new InvalidOperationException("热点专用接口或 198.19.254.0/30 地址段已被使用。");
    }
}

[SupportedOSPlatform("windows")]
internal sealed class GatewaySession : IDisposable
{
    private readonly HotspotRoute _route = new();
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

    private static string PrivateHome()
    {
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.SetOwner(admin);
        foreach (var sid in new[]{admin,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
            acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        var dir = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ESNetauth-Gateway-"+Guid.NewGuid().ToString("N")));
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
            case "start" when cmd.Plan != null: Open(cmd.Plan); break;
            case "update" when cmd.Plan != null: Update(cmd.Plan); break;
            case "stats": break;
            default: throw new InvalidDataException();
        }
        return Read();
    }

    private void Open(GatewayPlan plan)
    {
        if (_home!=null) throw new InvalidOperationException("已有热点实例。");
        // sing-tun may reopen an existing Wintun by name even when it is
        // down or has no IPv4 address. Preflight every adapter, not just Up.
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
            HotspotWorker.EnsureAvailable(nic.Name,nic.GetIPProperties().UnicastAddresses.Select(a=>(a.Address,a.PrefixLength)));
        _home=PrivateHome();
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
            throw new InvalidOperationException("热点 TUN 启动失败，请核对驱动、节点配置及管理员权限。");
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
        // Windows can still be completing duplicate address detection.
        for(int i=0;i<20;i++)
        {
            if (WindowsHotspotPlatform.ReadActiveAddresses().Any(a =>
                a.Name.Equals(GatewayPlan.Device,StringComparison.OrdinalIgnoreCase) &&
                a.Address.ToString()==GatewayPlan.Address)) break;
            Thread.Sleep(100);
        }
        _route.Acquire();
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
            try { _route.Recheck(); }
            catch (Exception ex) { _routeError=ex; }
        }
    }

    private void Update(GatewayPlan plan)
    {
        if (_plan==null || !_plan.SameCore(plan) || _home==null)
            throw new InvalidOperationException("热点配置已变化，请重新开启。");
        string file=Path.Combine(_home,"routes.yaml");
        File.WriteAllText(file+".next",plan.RenderLinks());
        File.Move(file+".next",file,true);
        using var refreshed=Request(HttpMethod.Put,"providers/proxies/routes");
        ValidateUplink(plan);
        _plan=plan;
    }

    private GatewayStats Read()
    {
        if (_plan==null) throw new InvalidOperationException("热点服务尚未就绪。");
        lock (_routeGate)
        {
            if (_routeError!=null) throw new InvalidOperationException("热点路由检查失败，已停止续期。",_routeError);
            _route.Renew();
        }
        using var stats=GetJson("connections");
        int count=0;
        if (stats.RootElement.TryGetProperty("connections",out var list) && list.ValueKind==JsonValueKind.Array)
            foreach(var row in list.EnumerateArray())
                if (row.TryGetProperty("metadata",out var meta) && meta.TryGetProperty("type",out var type) &&
                    string.Equals(type.GetString(),"Tun",StringComparison.OrdinalIgnoreCase)) count++;
        // These deltas can include OS traffic and do not identify client devices.
        var counters=Counters();
        return new(count,Math.Max(0,counters.BytesSent-_initialSent),Math.Max(0,counters.BytesReceived-_initialReceived),_nodes);
    }

    public void Dispose()
    {
        _api.Dispose();
        try
        {
            lock (_routeGate)
            {
                _watchdog?.Dispose();
                _watchdog=null;
                _route.Dispose();
            }
        }
        finally
        {
            try { _stop?.Invoke(); }
            finally { CleanupHome(); }
        }
    }

    private void CleanupHome()
    {
        if (_home==null) return;
        // Never recursively follow unknown directories in an elevated process.
        foreach(string name in new[]{"gateway.yaml","routes.yaml","routes.yaml.next","proxy-nodes.yaml","cache.db"})
        {
            try { File.Delete(Path.Combine(_home,name)); } catch (IOException) { }
        }
        try { Directory.Delete(_home); } catch (IOException) { }
    }
}
