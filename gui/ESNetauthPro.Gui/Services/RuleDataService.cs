using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace ESNetauthPro.Gui.Services;

internal sealed record RulePack(DateOnly Date, byte[] Domains, byte[] Addresses)
{
    internal RuleStamp Stamp => new(Date, Convert.ToHexString(SHA256.HashData(Domains)),
        Convert.ToHexString(SHA256.HashData(Addresses)));
}

internal sealed record RuleStamp(DateOnly Date, string DomainSha256, string IpSha256);

// Never replace a live, possibly memory-mapped MMDB. A pending pair becomes
// visible with one rename. Only startup installs it, committing the stamp last.
internal sealed class RuleDataService(string directory, Func<RulePack> builtIn)
{
    private const int Limit = 64 << 20;
    private const string Domain = "GeoSite.dat", Ip = "geoip.metadb", Marker = "rule-data.active.json";
    private const string Api = "https://api.github.com/repos/MetaCubeX/meta-rules-dat/releases/";
    private string Pending => Path.Combine(directory, "rule-data.pending");
    internal static readonly RuleDataService Current = new(AppContext.BaseDirectory, ReadEmbedded);

    private static RulePack ReadEmbedded()
    {
        static byte[] Resource(string name)
        {
            using var input = typeof(RuleDataService).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException("缺少内置规则库");
            return ReadExact(input, input.Length);
        }
        var stamp = JsonSerializer.Deserialize<RuleStamp>(Resource("rule-data.json"))!;
        return Verified(stamp, Resource(Domain), Resource(Ip));
    }

    private static byte[] ReadExact(Stream stream, long size)
    {
        if (size is < 1 or > Limit) throw new InvalidDataException("规则库大小异常");
        var data = new byte[(int)size];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("规则库长度异常");
        return data;
    }

    private static RulePack Verified(RuleStamp stamp, byte[] domains, byte[] addresses)
    {
        var pack = new RulePack(stamp.Date, domains, addresses);
        if (pack.Stamp != stamp) throw new InvalidDataException("规则库校验失败");
        return pack;
    }

    private static void Replace(string file, Action<Stream> write)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    private RuleStamp? Active()
    {
        string Hash(string name)
        {
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || file.Length is < 1 or > Limit || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return "";
            using var stream = file.OpenRead();
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        var marker = new FileInfo(Path.Combine(directory, Marker));
        if (!marker.Exists || marker.Length > 4096) return null;
        try
        {
            var stamp = JsonSerializer.Deserialize<RuleStamp>(File.ReadAllBytes(marker.FullName));
            return stamp != null && Hash(Domain) == stamp.DomainSha256 && Hash(Ip) == stamp.IpSha256 ? stamp : null;
        }
        catch (JsonException) { return null; }
    }

    private RuleStamp Install(RulePack data)
    {
        var stamp = data.Stamp;
        Replace(Path.Combine(directory, Domain), s => s.Write(data.Domains));
        Replace(Path.Combine(directory, Ip), s => s.Write(data.Addresses));
        Replace(Path.Combine(directory, Marker), s => JsonSerializer.Serialize(s, stamp));
        return stamp;
    }

    private RulePack ReadPending()
    {
        using var zip = ZipFile.OpenRead(Pending);
        byte[] Get(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException();
            if (name == Marker && entry.Length > 4096) throw new InvalidDataException();
            using var input = entry.Open();
            return ReadExact(input, entry.Length);
        }
        var stamp = JsonSerializer.Deserialize<RuleStamp>(Get(Marker)) ?? throw new InvalidDataException();
        return Verified(stamp, Get(Domain), Get(Ip));
    }

    internal RuleStamp Prepare()
    {
        if (File.Exists(Pending))
        {
            try
            {
                var stamp = Install(ReadPending());
                File.Delete(Pending);
                return stamp;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
            {
                // A torn installation cannot pass Active's two digest checks.
                try { File.Delete(Pending); } catch (IOException) { }
            }
        }
        return Active() ?? Install(builtIn());
    }

    internal async Task<DateOnly> StageAsync(bool restore, HttpClient client, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var data = restore ? builtIn() : await Download(client, deadline.Token).ConfigureAwait(false);
        Replace(Pending, stream =>
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
            void Put(string name, byte[] value)
            {
                cancel.ThrowIfCancellationRequested();
                using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                output.Write(value);
            }
            Put(Domain, data.Domains);
            Put(Ip, data.Addresses);
            Put(Marker, JsonSerializer.SerializeToUtf8Bytes(data.Stamp));
        });
        return data.Date;
    }

    private static async Task<RulePack> Download(HttpClient client, CancellationToken ct)
    {
        async Task<byte[]> Fetch(string path, int max, bool binary)
        {
            var uri = new Uri(Api + path);
            for (int hop = 0; hop <= 4; hop++)
            {
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.IdnHost is not ("api.github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("规则库下载地址异常");
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Accept.ParseAdd(binary ? "application/octet-stream" : "application/vnd.github+json");
                using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)reply.StatusCode is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } next)
                {
                    uri = new Uri(uri, next);
                    continue;
                }
                if (reply.StatusCode != HttpStatusCode.OK || reply.Content.Headers.ContentLength > max)
                    throw new InvalidDataException("下载未完成");
                await reply.Content.LoadIntoBufferAsync(max, ct).ConfigureAwait(false);
                return await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
            throw new InvalidDataException("重定向次数过多");
        }
        using var json = JsonDocument.Parse(await Fetch("tags/latest", 2 << 20, false).ConfigureAwait(false));
        var root = json.RootElement;
        var date = DateOnly.FromDateTime(root.GetProperty("published_at").GetDateTimeOffset().UtcDateTime);
        async Task<byte[]> Asset(string name)
        {
            var item = root.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == name);
            var length = item.GetProperty("size").GetInt64();
            var id = item.GetProperty("id").GetInt64();
            if (id <= 0 || length is < 1 or > Limit) throw new InvalidDataException("资源信息异常");
            var bytes = await Fetch($"assets/{id}", (int)length, true).ConfigureAwait(false);
            var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
            if (bytes.Length != length || !digest.Equals(item.GetProperty("digest").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("规则库校验失败");
            return bytes;
        }
        return new RulePack(date, await Asset("geosite.dat").ConfigureAwait(false), await Asset(Ip).ConfigureAwait(false));
    }
}
