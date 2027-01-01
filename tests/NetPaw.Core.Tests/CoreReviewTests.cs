using NetPaw.Adapters;
using NetPaw.Arp;
using NetPaw.Connectivity;
using NetPaw.Model;
using NetPaw.Net;
using NetPaw.Planning;
using NetPaw.Repos;
using NetPaw.Scan;
using NetPaw.Store;
using Xunit;

namespace NetPaw.Tests;

/// <summary>Regression tests for the Core review of 2027-01-01.</summary>
public class CoreReviewTests
{
    [Fact]
    public void A_pack_with_a_second_entries_key_is_refused()
    {
        var key = PackSigner.Generate();
        var p = new Pack { Name = "t", Entries = [new PackEntry { Id = "a", Kind = "preset", Vendor = "MikroTik", Ip = "192.168.88.1" }] };
        PackSigner.Sign(p, key.PrivateKeyPem);
        var json = PackJson.Serialize(p);
        Assert.True(PackSigner.Verify(PackJson.Parse(json), key.PublicKeyBase64));
        var forged = json.TrimEnd().TrimEnd('}') + ",\"Entries\":[{\"id\":\"evil\",\"kind\":\"preset\",\"vendor\":\"X\",\"ip\":\"10.6.6.6\"}]}";
        Assert.Throws<System.Text.Json.JsonException>(() => PackJson.Parse(forged));   // before: signature valid, entries = evil
    }

    static NetPawService Service(FakeRunner runner, IVlanProvider vlan, params AdapterInfo[] nics)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        return new NetPawService(new JsonStore(dir), new FakeAdapters(nics), vlan, runner, new MachineStore(Path.Combine(dir, "profiles.d")), () => Policy.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_while_a_borrowed_address_settles_returns_it(bool dhcp)
    {
        var runner = new FakeRunner();
        var nic = Fx.Adapter(dhcp: dhcp, gw: "192.168.1.1");
        var (add, _) = Service(runner, new FakeVlan(false), nic).Borrower(nic, allowLeaseDrop: true, settleMs: 30_000);
        using var cts = new CancellationTokenSource();
        var t = add(IpAddr.Parse("10.5.5.250/24"), cts.Token);
        while (runner.Ran.Count == 0) await Task.Delay(5);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
        Assert.Contains(runner.Ran, s => dhcp ? s.Arguments.Contains("source=dhcp") : s.Arguments.Contains("delete address"));
    }

    sealed class DriverVlan(int id) : IVlanProvider { public int Id = id; public int Forgotten; public VlanInfo Query(string a) => new(true, Id, "VlanID"); public void Forget(string a) => Forgotten++; }

    [Fact]
    public void A_vlan_step_drops_the_cached_id_so_the_next_profile_sets_its_own()
    {
        var vlan = new DriverVlan(20); var nic = Fx.Adapter(dhcp: true, gw: "192.168.1.1");
        var svc = Service(new FakeRunner(), vlan, nic);
        Profile P(int id) { var p = Fx.Static("v" + id); p.VlanId = id; return p; }
        svc.ApplyProfile(P(10), nic); vlan.Id = 10;              // the driver is on 10 now
        Assert.Equal(1, vlan.Forgotten);
        Assert.Contains(svc.PlanProfile(P(20), nic).Steps, s => s.Arguments.Contains("'VlanID'") && s.Arguments.Contains("20"));
    }

    static Profile Auto(string name, string mac) { var p = Fx.Static(name, "10.9.0.1", "10.9.0.50/24"); p.AutoSwitch = true; p.Fingerprint = new NetworkFingerprint(mac, null, "10.9.0.0/24"); return p; }

    [Theory]
    [InlineData("00-00-5e-00-01-01", 1)]     // a VRRP MAC is the same at every site
    [InlineData("de-ad-be-ef-00-01", 2)]     // two profiles for one gateway: never guess
    public async Task Without_a_lease_a_shared_mac_or_two_matches_never_switch(string mac, int profiles)
    {
        var sw = new AutoSwitcher(new FakeArp(new() { ["10.9.0.1"] = mac }), (_, _) => Task.FromResult(true), (_, _) => Task.CompletedTask);
        var d = await sw.Decide(Fx.Nic(dhcp: true, addrs: ["169.254.3.3/16"]), Enumerable.Range(0, profiles).Select(i => Auto("p" + i, mac)).ToList());
        Assert.Null(d.Profile);
    }

    [Fact]
    public void Prefer_leaves_a_vpn_adapter_alone()
    {
        var eth = Fx.Nic("Ethernet", addrs: ["10.0.0.5/24"], gw: "10.0.0.1");
        var wifi = Fx.Nic("Wi-Fi", addrs: ["192.168.1.20/24"], gw: "192.168.1.1", wireless: true, index: 2);
        var vpn = Fx.Nic("office", "WireGuard Tunnel", physical: false, addrs: ["10.8.0.2/24"], gw: "10.8.0.1", index: 3);
        Assert.Equal(["Metric 10 on Ethernet", "Metric 50 on Wi-Fi"], Advisor.PlanPrefer(eth, [eth, wifi, vpn]).Steps.Select(s => s.Description));
    }

    sealed class NoProbe : ISourceProber
    {
        public readonly List<string> Arped = [];
        public Task<SourceProbe> Ping(string target, string source, int ttl, int timeoutMs, CancellationToken ct) => Task.FromResult(new SourceProbe("timeout", null, null));
        public Task<SourceProbe> Connect(string target, int port, string source, int timeoutMs, CancellationToken ct) => Task.FromResult(new SourceProbe("timeout", null, null));
        public Task<string?> Arp(string ip, string source, CancellationToken ct) { Arped.Add(ip); return Task.FromResult<string?>(null); }
    }

    [Fact]
    public async Task Diagnose_tests_the_gateway_of_the_chosen_adapter_not_the_first_default_route()
    {
        var p = new NoProbe();
        List<RouteEntry> routes = [new("0.0.0.0/0", 5, "192.168.178.1", 0), new("0.0.0.0/0", 12, "10.1.0.1", 0)];   // Wi-Fi first, equal metrics
        await PathDiagnosis.Run("8.8.8.8", null, Fx.Adapter(addrs: ["10.1.0.20/24"]) with { Index = 12 }, [new("10.1.0.20", 24)], routes, null, p);
        Assert.Equal(["10.1.0.1"], p.Arped.Distinct());
    }

    /// <summary>A 1500-byte path that loses the n-th DF ping; a silent hop otherwise, or one with a smaller MTU.</summary>
    sealed class LossyProbe(int mtu, params int[] lost) : FakeProbe, IProbe
    {
        int _n;
        Task<ProbeResult> IProbe.PingDf(string host, int payload, int timeoutMs, CancellationToken ct)
        {
            var ok = !lost.Contains(++_n) && payload + Mtu.Overhead <= mtu;
            return Task.FromResult(new ProbeResult(host, ok, 3, ok ? "Success" : "TimedOut"));
        }
    }

    [Theory]
    [InlineData(1500, 1500, 2)]              // the one 1500-byte ping is lost
    [InlineData(1492, 1492, 3)]              // a loss in the middle of the search
    [InlineData(1492, 1492, 5)]
    [InlineData(1400, 1400)]                 // no loss: the silent hop still gives its MTU
    public async Task One_lost_ping_does_not_change_the_path_mtu(int real, int expected, params int[] lost) =>
        Assert.Equal(expected, (await Mtu.Discover(new LossyProbe(real, lost), "1.1.1.1"))!.Mtu);

    [Theory]
    [InlineData("10.0.0.0/8 192.168.1.1", false)]
    [InlineData("10.0.0.0/8 via", false)]
    [InlineData("10.0.0.0/8 via 192.168.1.1 metric 5", true)]
    [InlineData("10.0.0.0/8", true)]
    public void A_route_with_a_word_left_over_is_refused(string text, bool ok) => Assert.Equal(ok, StaticRoute.TryParse(text, out _));
}
