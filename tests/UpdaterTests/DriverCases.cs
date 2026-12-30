using ESNetauthPro.Gui.Services;
using System.Net;
using System.Security.Cryptography;

internal static class DriverCases
{
    internal static async Task Run()
    {
        static void Check(bool test, string message)
        {
            if (!test) throw new Exception(message);
        }

        var body = "unexecutable test payload"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(body));
        var dir = Directory.CreateTempSubdirectory("fake-driver-");
        try
        {
            int downloads=0, installs=0, signatures=0;
            bool present=false, trusted=true, register=true;
            int code=0;
            byte[] received=body;
            var driver = new DriverProvisioning(() => present, token =>
            {
                token.ThrowIfCancellationRequested();
                downloads++;
                return Task.FromResult(received);
            }, file =>
            {
                signatures++;
                return trusted && File.ReadAllBytes(file).SequenceEqual(body);
            }, file =>
            {
                Check(File.ReadAllBytes(file).SequenceEqual(body), "wrong package");
                try
                {
                    using var writer = File.OpenWrite(file);
                    throw new Exception("MSI unlocked during install");
                }
                catch (IOException) {}
                installs++;
                present = register && code==0;
                return Task.FromResult(code);
            },dir.FullName,body.Length,digest);
            async Task<DriverOutcome> Install(bool yes=true)
            {
                int before=installs;
                var result=await driver.EnsureAsync(()=>Task.FromResult(yes),CancellationToken.None);
                Check(result.InstalledNow == (installs > before && result.Outcome == DriverOutcome.Ready),
                    "rc8 rebind hint requires a successful new installation");
                Check(!dir.EnumerateFileSystemInfos().Any(),"left files");
                return result.Outcome;
            }
            present=true;
            Check(await Install(false)==DriverOutcome.Ready && downloads==0,"existing driver must not be replaced");
            present=false;
            Check(await Install(false)==DriverOutcome.Declined && downloads==0,"consent before download");
            received=[0];
            Check(await Install()==DriverOutcome.Failed && signatures==0,"length");
            received=body.Reverse().ToArray();
            Check(await Install()==DriverOutcome.Failed && signatures==0,"digest");
            received=body;
            trusted=false;
            Check(await Install()==DriverOutcome.Failed && installs==0,"signature");
            trusted=true;
            code=1603;
            Check(await Install()==DriverOutcome.Failed,"installer failure");
            code=1618;
            Check(await Install()==DriverOutcome.Failed,"another installer active");
            code=1641;
            Check(await Install()==DriverOutcome.Reboot,"installer requested restart");
            code=3010;
            Check(await Install()==DriverOutcome.Reboot,"never force reboot");
            code=0;
            register=false;
            Check(await Install()==DriverOutcome.Failed,"verify after install");
            register=true;
            Check(await Install()==DriverOutcome.Ready && await Install()==DriverOutcome.Ready && installs==6,"idempotent");
            present=false;
            using var cts=new CancellationTokenSource();
            await driver.EnsureAsync(()=>{cts.Cancel();return Task.FromResult(true);},cts.Token)
                .ContinueWith(t=>Check(t.IsCanceled,"honor cancellation"));
            Check(installs==6,"cancelled install");
            var latch=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending=driver.EnsureAsync(()=>latch.Task,default);
            Check(await Install()==DriverOutcome.Failed,"concurrent provisioning");
            latch.SetResult(false);
            Check((await pending).Outcome==DriverOutcome.Declined,"cancel concurrent");
        }
        finally {dir.Delete(true);}
    }

    internal static async Task Download()
    {
        foreach (var bad in new[]{"http://github.com/test", "https://evil.github.com/test",
            "https://release-assets.githubusercontent.com.evil.example/file","https://user@github.com/file",
            "https://github.com:1234/file", "https://127.0.0.1/"})
        {
            var fake=new Delivery(bad,new byte[1]);
            using var client=new HttpClient(fake);
            try {await DriverProvisioning.DownloadAsync(client,1,default);throw new Exception("accepted foreign host");}
            catch (InvalidDataException) {}
            if(fake.Requests!=1)throw new Exception("redirect followed");
        }
        foreach (bool unknown in new[]{true,false})
        foreach (int size in new[]{3,4,5})
        {
            var fake=new Delivery("https://release-assets.githubusercontent.com/releases/download/a",new byte[size],unknown);
            using var client=new HttpClient(fake);
            try
            {
                var data=await DriverProvisioning.DownloadAsync(client,4,default);
                if(data.Length!=4 || size!=4)throw new Exception("accepted invalid response");
            }
            catch(InvalidDataException) when(size!=4) {}
            catch(EndOfStreamException) when(unknown && size<4) {}
            if(fake.Requests!=2)throw new Exception("official release redirect");
        }
    }

    private sealed class Delivery(string location,byte[] data,bool unknown=false):HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(++Requests==1)
            {
                if(request.RequestUri?.AbsoluteUri!="https://github.com/wiresock/ndisapi/releases/download/v3.6.2/Windows.Packet.Filter.3.6.2.1.x64.msi")
                    throw new Exception("incorrect official URL");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers={Location=new Uri(location)} });
            }
            var content=new ByteArrayContent(data);
            if(unknown)content.Headers.ContentLength=null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=content});
        }
    }
}
