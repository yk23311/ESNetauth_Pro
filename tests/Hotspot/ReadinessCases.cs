using ESNetauthPro.Gui.Models;
using ESNetauthPro.Gui.Services;

internal static class ReadinessCases
{
    internal static async Task Run(LinksSnapshot links)
    {
        var ready = new ProxyStatusDto { Tun = true, Running = true, TunGeneration = 17, TunNow = true, TunHealth = "healthy" };
        var down = new ProxyStatusDto { Tun = true, Running = true, TunGeneration = 16, TunHealth = "recovering" };
        var off = new ProxyStatusDto { TunHealth = "off" };
        var rebound = new LinksSnapshot { PrimaryId = links.PrimaryId, Links = links.Links.Select(l=>l with { Ipv4="192.0.2.1" }).ToList() };
        List<int> notified = [];
        int reads = 0;
        Task Notify(int generation, CancellationToken ct) { notified.Add(generation); return Task.CompletedTask; }
        Task<HotspotInputs> Next(CancellationToken ct) => ++reads switch
        {
            1 => throw new IOException(),
            2 => Task.FromResult(new HotspotInputs(new(), ready)),
            3 => Task.FromResult(new HotspotInputs(links, down)),
            4 => Task.FromResult(new HotspotInputs(links, ready)),
            _ => Task.FromResult(new HotspotInputs(rebound, ready))
        };
        Task Wait(CancellationToken ct) => Task.CompletedTask;
        var gate = new HotspotReadiness(Next, Notify, Wait);
        var current = await gate.WaitAsync(16, 3, default);
        if (reads != 7 || current.Links != rebound || !notified.SequenceEqual([16]))
            throw new Exception("rc8 must re-read stable uplinks and wait for recovery");
        gate = new(_ => Task.FromResult(new HotspotInputs(links, off)), Notify, Wait);
        if ((await gate.WaitAsync(0, 1, default)).Proxy.Tun || notified.Count != 1)
            throw new Exception("must not enable TUN on regular start");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await gate.WaitAsync(17, 1, cancel.Token); throw new Exception("ignored cancel"); }
        catch (OperationCanceledException) when (notified.Count == 1) { }
        gate = new(_ => Task.FromResult(new HotspotInputs(links, down)), Notify, Wait);
        try { await gate.WaitAsync(0, 2, default); throw new Exception("unbounded recovery"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("TUN")) { }
        int retries = 0, probes = 0;
        gate = new(_ => Task.FromResult(new HotspotInputs(links, ++probes == 1 ?
            new() { Tun = true, TunHealth = "failed" } : ready)), (generation, _) =>
        {
            if (generation != 16 || ++retries == 1) throw new IOException();
            return Task.CompletedTask;
        }, Wait);
        await gate.WaitAsync(16, 2, default);
        if (retries != 2 || probes != 3) throw new Exception("transient rebind failure must stay on original generation");
        Console.WriteLine("PASS  rc8 driver generation, recovery, stable uplink, TUN off, timeout, cancellation (fakes)");
    }
}
