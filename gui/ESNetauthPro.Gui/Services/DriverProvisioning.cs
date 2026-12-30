using Microsoft.Win32;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ESNetauthPro.Gui.Services;

internal enum DriverOutcome { Ready, Declined, Reboot, Failed }
internal sealed record DriverResult(DriverOutcome Outcome, string Message, bool InstalledNow = false);

// Identical entry point for the interactive installer and a first-use repair.
// No caller-supplied URL, installer arguments or payload path in production.
internal sealed class DriverProvisioning(
    Func<bool> installed, Func<CancellationToken,Task<byte[]>> download,
    Func<string,bool> verifySignature, Func<string,Task<int>> install,
    string root, int expectedLength, string expectedHash)
{
    private const string Package = "Windows.Packet.Filter.3.6.2.1.x64.msi";
    private const string Official = "https://github.com/wiresock/ndisapi/releases/download/v3.6.2/" + Package;
    private const int Size = 819200;
    private const string Sha256 = "9C388C0B7F189F7FA98720BAE2CAECF7D64F30910838B80B438ECF8956B8502C";
    public const string Notice = "热点共享需要 Windows Packet Filter x64 3.6.2.1。确认后将从 NT Kernel 官方 GitHub 下载，校验并安装。\n\n官方安装程序会将发布者证书加入 Windows 受信任的发布者，安装可能短暂断网。软件不会主动重启。个人非商业或教育用途可免费使用，其他用途请核对授权。许可见程序目录 THIRD-PARTY-NOTICES.txt。\n\n取消后仍可使用其他功能，首次开启热点共享时可再安装。";
    private static int _busy;
    private static readonly DriverResult Ready = new(DriverOutcome.Ready, "热点驱动已安装。");
    internal static DriverProvisioning Windows() => new(Installed, Fetch, Trusted, InstallAsync,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Size, Sha256);

    private static bool Installed()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        // A stopped, busy or incompatible installation must not be overwritten.
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ndisrd");
        return key != null;
    }

    internal async Task<DriverResult> EnsureAsync(Func<Task<bool>> consent, CancellationToken token)
    {
        static DriverResult Fail(string reason) => new(DriverOutcome.Failed, reason);
        if (Interlocked.CompareExchange(ref _busy,1,0)!=0) return Fail("正在准备热点驱动，请稍后再试。");
        string? folder = null, file = null;
        string failure = "无法确认热点驱动状态，请检查系统权限。";
        try
        {
            token.ThrowIfCancellationRequested();
            if (installed()) return Ready;
            if (!await consent()) return new(DriverOutcome.Declined, "未安装热点驱动。再次开启热点共享可重试。");
            token.ThrowIfCancellationRequested();
            failure = "未能下载官方热点驱动，请检查 GitHub 连接后重试。";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(90));
            var bytes = await download(limit.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (bytes.Length != expectedLength || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedHash,StringComparison.OrdinalIgnoreCase))
                return Fail("热点驱动的大小或 SHA-256 不匹配，已阻止安装。");

            // Place the payload below administrator-controlled Program Files. Keep
            // a read-only sharing lease from verification until msiexec exits.
            failure = "无法准备热点驱动，请检查管理员权限和可用空间。";
            if (!Path.IsPathFullyQualified(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                return Fail(failure);
            string path = Path.Combine(root,"ESNetauth-driver-"+Guid.NewGuid().ToString("N"));
            if (Path.Exists(path)) return Fail(failure);
            Directory.CreateDirectory(path);
            folder = path;
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return Fail(failure);
            string dest = Path.Combine(folder, Package);
            using (var output = new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                file = dest;
                output.Write(bytes);
            }
            using var locked = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            failure = "热点驱动签名或文件校验未通过，已阻止安装。";
            if (!SHA256.HashData(locked).AsSpan().SequenceEqual(SHA256.HashData(bytes)) || !verifySignature(file))
                return Fail(failure);
            token.ThrowIfCancellationRequested();
            if (installed()) return Ready;
            failure = "未能安装热点驱动，请检查 Windows Installer。";
            // Once Windows Installer owns the transaction, never kill it on cancellation.
            int code = await install(file).ConfigureAwait(false);
            if (code==1618) return Fail("Windows 正在执行另一项安装，请等待完成后重试。");
            if (code==1641) return new(DriverOutcome.Reboot,"Windows Installer 报告已发起重启。请在重启后再开启热点共享。");
            if (code==3010)
                return new(DriverOutcome.Reboot,"热点驱动需要重启电脑才能生效。请在方便时自行重启。");
            if (code!=0) return Fail($"热点驱动安装未完成（Windows Installer {code}），请稍后重试。");
            return installed() ? Ready with { InstalledNow = true } : Fail("安装后未检测到热点驱动，请在 Windows 中检查安装状态。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (PlatformNotSupportedException) { return Fail("热点共享仅支持 Windows x64。"); }
        catch (Exception) { return Fail(failure); }
        finally
        {
            try
            {
                if (file!=null) File.Delete(file);
                if (folder!=null) Directory.Delete(folder,false);
            }
            catch (Exception) { /* MSI cleanup can finish later. Never delete other files. */ }
            Volatile.Write(ref _busy,0);
        }
    }

    private static async Task<byte[]> Fetch(CancellationToken ct)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        return await DownloadAsync(client, Size, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> DownloadAsync(HttpClient client, int length, CancellationToken ct)
    {
        var url = new Uri(Official);
        for (int hop=0; hop<5; hop++)
        {
            if (url.Scheme!="https" || !url.IsDefaultPort || url.UserInfo.Length!=0 ||
                url.IdnHost is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.UserAgent.ParseAdd("ESNetauthPro-DriverInstaller/1.0");
            using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                url = new Uri(url, next);
                continue;
            }
            if (response.StatusCode!=HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is long size && size!=length)
                throw new InvalidDataException();
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] data = new byte[length];
            await input.ReadExactlyAsync(data,ct).ConfigureAwait(false);
            if (await input.ReadAsync(new byte[1],ct).ConfigureAwait(false)!=0) throw new InvalidDataException();
            return data;
        }
        throw new InvalidDataException();
    }

    private static async Task<int> InstallAsync(string file)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe"))
        {
            UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory,
            ArgumentList = { "/i", file, "/qn", "/norestart", "REBOOT=ReallySuppress", "MSIRESTARTMANAGERCONTROL=Disable" }
        };
        using var process = Process.Start(info) ?? throw new IOException();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }

    // WINTRUST_ACTION_GENERIC_VERIFY_V2 verifies the MSI's embedded Authenticode signature.
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public nint Path, Handle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint Policy, Sip;
        public uint Ui, Revocation, Choice;
        public nint File;
        public uint Action;
        public nint State, Url;
        public uint Flags, Context;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);

    private static bool Trusted(string file)
    {
        var policy = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var source = new TrustFile { Size=(uint)Marshal.SizeOf<TrustFile>(), Path=Marshal.StringToHGlobalUni(file) };
        var data = new TrustData { Size=(uint)Marshal.SizeOf<TrustData>(), Ui=2, Choice=1, Action=1 };
        try
        {
            data.File=Marshal.AllocHGlobal((int)source.Size);
            Marshal.StructureToPtr(source,data.File,false);
            try { return WinVerifyTrust(-1,ref policy,ref data)==0; }
            finally { data.Action=2; WinVerifyTrust(-1,ref policy,ref data); }
        }
        finally
        {
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeHGlobal(source.Path);
        }
    }

    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);

    // Invoked by the interactive Inno installer only. Do not initialize Avalonia,
    // the desktop core, tray, system proxy or app activation event in this branch.
    internal static int Setup()
    {
        const string title="ESNetauth Pro · 热点驱动";
        var result=Windows().EnsureAsync(() => Task.FromResult(
            MessageBoxW(0, Notice+"\n\n现在下载并安装吗？", title, 0x00010134)==6), default).GetAwaiter().GetResult();
        if (result.Outcome is DriverOutcome.Ready or DriverOutcome.Declined) return 0;
        MessageBoxW(0,result.Message,title,0x00010030);
        return 1;
    }
}
