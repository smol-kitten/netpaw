namespace NetPaw.Connectivity;

public sealed record MtuResult(string Host, int Mtu, int Probes)
{
    public bool Reduced => Mtu < 1500;
}

/// <summary>
/// Path MTU by Don't-Fragment pings: the largest ICMP payload that still passes, plus 28 bytes of IP+ICMP
/// header. A tunnel or PPPoE on the way answers 1452/1492 instead of 1500 and large packets silently die
/// (web pages hang after the handshake). Inconclusive (null) when even a small DF ping fails: ICMP blocked or host down.
/// </summary>
public static class Mtu
{
    public const int Overhead = 28;
    public const int Floor = 1200;

    /// <summary>Path-MTU search by binary search with DF pings; null when even the floor (576) does not pass.</summary>
    public static async Task<MtuResult?> Discover(IProbe probe, string host, int timeoutMs = 1000, CancellationToken ct = default)
    {
        var probes = 0;
        var silent = false;                             // the last failure was a timeout: too big for a silent hop, or just a lost ping
        /// <summary>One DF ping at this MTU (payload = MTU minus headers); counts the probe.</summary>
        async Task<bool> Passes(int mtu)
        {
            probes++;
            var r = await probe.PingDf(host, mtu - Overhead, timeoutMs, ct);
            if (!r.Ok) silent = r.Detail != "too big";
            return r.Ok;
        }
        if (!await Passes(Floor)) return null;
        var lo = Floor;                                 // passes
        for (var round = 0; round < 4; round++)
        {
            if (await Passes(1500)) return new MtuResult(host, 1500, probes);
            int hi = 1500; var hiSilent = silent;       // fails
            while (hi - lo > 1)
            {
                var mid = (lo + hi) / 2;
                if (await Passes(mid)) lo = mid; else { hi = mid; hiSilent = silent; }
            }
            // One lost ping must not become a "path MTU" with a persistent fix: ask once more at the size that got no answer.
            if (!hiSilent || !await Passes(hi)) return new MtuResult(host, lo, probes);
            lo = hi;
            if (lo == 1500) return new MtuResult(host, 1500, probes);
        }
        return null;                                    // pings keep getting lost: no number is better than a wrong one
    }
}
