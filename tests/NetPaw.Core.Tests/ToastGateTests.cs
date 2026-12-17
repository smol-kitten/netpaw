using NetPaw.Connectivity;
using NetPaw.Model;
using NetPaw.Reach;
using Xunit;

namespace NetPaw.Tests;

/// <summary>Operator report 2026-12-17: the internet line was down 22:27:34–22:29:34 Berlin (LAN, gateway 10.0.0.1 and DNS
/// 10.10.0.53 up; 1.1.1.1 and 9.9.9.9 failed) and NetPaw sent one balloon per program. These replay that case and its
/// neighbours through the gate.</summary>
public class ToastGateTests
{
    static readonly DateTimeOffset Down = new(2026, 12, 17, 21, 27, 34, TimeSpan.Zero);   // 22:27:34 Berlin

    static StuckTarget T(string remote, string proc, DateTimeOffset since, bool onLink = false, int port = 443, ReachKind kind = ReachKind.TempAddress) =>
        new(remote, port, 100, proc, onLink ? StuckKind.OnLinkSilent : StuckKind.OffLinkNoReply,
            new ReachDecision(kind, remote, null, null, kind == ReachKind.TempAddress ? new IpAddr(remote[..remote.LastIndexOf('.')] + ".254", 24) : null, "x"), since, onLink);

    static void Stuck(ToastGate g, StuckTarget t, DateTimeOffset at) => g.Stuck(t, Advisor.FromStuck(t, at), at);

    [Fact]
    public void Replay_internet_down_many_programs_one_cause_balloon_then_one_recovery_with_the_duration()
    {
        var g = new ToastGate();
        g.Observe(NetState.Online, Down.AddSeconds(-30));
        // The programs fail before the state check notices: their balloons are held, not shown.
        Stuck(g, T("142.251.152.13", "chrome", Down.AddSeconds(-2)), Down.AddSeconds(4));
        Stuck(g, T("52.112.0.10", "Teams", Down), Down.AddSeconds(4));
        var early = g.Flush(Down.AddSeconds(4));
        Assert.Empty(early.Toasts); Assert.True(early.NeedsCheck);
        // The fresh check sees "intranet only": one balloon for the cause, none per program.
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(6));
        var cause = g.Flush(Down.AddSeconds(6));
        var c = Assert.Single(cause.Toasts);
        Assert.Equal("cause", c.Kind); Assert.Equal("Internet unreachable", c.Title); Assert.Contains("chrome, Teams cannot connect", c.Text);
        Assert.Empty(cause.ForPanel);
        // More programs during the outage: silent, but logged.
        for (var i = 0; i < 10; i++) Stuck(g, T($"20.{i}.1.1", $"app{i}", Down.AddSeconds(30)), Down.AddSeconds(36));
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(40));
        Assert.Empty(g.Flush(Down.AddSeconds(40)).Toasts);
        Assert.Equal(12, g.Suppressed.Count(s => s.Contains("internet is unreachable")));
        Assert.Contains(g.Suppressed, s => s.Contains("chrome cannot reach 142.251.152.13:443"));
        // Recovery at 22:29:34: one balloon with the duration (from the first check that saw the outage) and the held-back count.
        g.Observe(NetState.Online, Down.AddSeconds(120));
        var back = Assert.Single(g.Flush(Down.AddSeconds(120)).Toasts);
        Assert.Equal("recovery", back.Kind); Assert.Equal("Internet is back", back.Title);
        Assert.Contains("for 1 min 54 s", back.Text); Assert.Contains("12 program alerts were held back", back.Text);
        // The monitor's own "Back online" does not repeat it.
        Assert.Null(g.StateChange(new Transitions.Change(NetState.IntranetOnly, NetState.Online, "Back online", "x", false), wanted: true));
    }

    [Fact]
    public void An_internet_address_never_gets_reach_or_a_temporary_address()
    {
        var t = T("142.251.152.13", "chrome", Down);
        Assert.True(t.Internet);
        var a = Advisor.FromStuck(t, Down.AddSeconds(2));
        Assert.DoesNotContain("reach 142", a.Text); Assert.DoesNotContain("temporary address", a.Text);
        Assert.Contains("internet address", a.Text); Assert.Equal(RepairKind.None, a.Repair);
        Assert.False(T("172.31.9.9", "x", Down).Internet);                 // private: the temp-address advice stays
        Assert.False(T("198.51.100.77", "x", Down, onLink: true).Internet); // on this adapter's subnet: not "internet"
    }

    [Fact]
    public void A_flapping_line_announces_the_first_drop_only()
    {
        var g = new ToastGate();
        var at = Down;
        g.Observe(NetState.Online, at);
        var shown = new List<GateToast>();
        for (var flap = 0; flap < 4; flap++)
        {
            Stuck(g, T("1.1.1.1", "chrome", at), at);
            g.Observe(NetState.IntranetOnly, at.AddSeconds(2));
            shown.AddRange(g.Flush(at.AddSeconds(2)).Toasts);
            g.Observe(NetState.Online, at.AddSeconds(20));
            shown.AddRange(g.Flush(at.AddSeconds(20)).Toasts);
            at = at.AddSeconds(60);
        }
        Assert.Equal(["cause", "recovery"], shown.Select(t => t.Kind));
        Assert.Contains(g.Suppressed, s => s.Contains("flapping"));
        // The monitor balloon for a flap is held back too.
        Stuck(g, T("1.1.1.1", "chrome", at), at);
        g.Observe(NetState.IntranetOnly, at.AddSeconds(1));
        Assert.Null(g.StateChange(new Transitions.Change(NetState.Online, NetState.IntranetOnly, "Internet lost", "x", true), wanted: true));
        // Quiet for the cooldown: the next drop is announced again.
        g.Observe(NetState.Online, at.AddSeconds(10));
        g.Flush(at.AddSeconds(10));
        var later = at.AddMinutes(6);
        Stuck(g, T("1.1.1.1", "chrome", later), later);
        g.Observe(NetState.IntranetOnly, later.AddSeconds(2));
        Assert.Equal("cause", Assert.Single(g.Flush(later.AddSeconds(2)).Toasts).Kind);
    }

    [Fact]
    public void Gateway_down_explains_off_link_targets_but_not_a_silent_host_on_this_subnet()
    {
        var g = new ToastGate();
        g.Observe(NetState.NoGateway, Down);
        Stuck(g, T("10.20.0.5", "rdp", Down, port: 3389), Down.AddSeconds(1));                       // off-link LAN: the gateway explains it
        Stuck(g, T("8.8.8.8", "chrome", Down), Down.AddSeconds(1));
        Stuck(g, T("192.168.1.50", "nas-sync", Down, onLink: true, port: 445, kind: ReachKind.AlreadyReachable), Down.AddSeconds(1));
        g.Observe(NetState.NoGateway, Down.AddSeconds(2));
        var r = g.Flush(Down.AddSeconds(2));
        Assert.Equal(["cause", "intent"], r.Toasts.Select(t => t.Kind));
        Assert.Equal("Gateway unreachable", r.Toasts[0].Title);
        Assert.Equal("nas-sync cannot reach 192.168.1.50:445", r.Toasts[1].Title);
        Assert.Single(r.ForPanel);
    }

    [Fact]
    public void A_lan_target_while_the_internet_works_shows_at_once_then_rate_limits_and_groups()
    {
        var g = new ToastGate();
        g.Observe(NetState.Online, Down);
        Stuck(g, T("192.168.88.1", "msedge", Down, port: 80), Down.AddSeconds(1));
        var one = g.Flush(Down.AddSeconds(1));                            // LAN: no hold for a state check
        Assert.Equal("msedge cannot reach 192.168.88.1:80", Assert.Single(one.Toasts).Title);
        Assert.False(one.NeedsCheck);
        // Inside the gap: no balloon, but the panel still lists it and the log says why.
        Stuck(g, T("192.168.88.2", "msedge", Down, port: 80), Down.AddSeconds(20));
        var limited = g.Flush(Down.AddSeconds(20));
        Assert.Empty(limited.Toasts); Assert.Single(limited.ForPanel);
        Assert.Contains(g.Suppressed, s => s.Contains("rate limit"));
        // After the gap, several at once: one grouped balloon.
        var at = Down.AddSeconds(90);
        foreach (var (ip, p) in new[] { ("192.168.88.3", "winbox"), ("192.168.88.4", "putty"), ("192.168.88.5", "msedge"), ("192.168.88.6", "ssh") })
            Stuck(g, T(ip, p, at, port: 22), at);
        var grouped = Assert.Single(g.Flush(at).Toasts);
        Assert.Equal("4 programs cannot reach 4 targets", grouped.Title);
        Assert.Contains("winbox → 192.168.88.3:22", grouped.Text); Assert.Contains("and 1 more", grouped.Text);
    }

    [Fact]
    public void Dns_only_down_does_not_explain_a_tcp_connection()
    {
        var g = new ToastGate();
        g.Observe(NetState.DnsBroken, Down);
        Stuck(g, T("93.184.216.34", "curl", Down), Down.AddSeconds(1));
        Assert.Empty(g.Flush(Down.AddSeconds(1)).Toasts);                 // held for a fresh check first
        g.Observe(NetState.DnsBroken, Down.AddSeconds(3));
        var r = g.Flush(Down.AddSeconds(3));
        Assert.Equal("intent", Assert.Single(r.Toasts).Kind);              // DNS explains no connection to an address
        var dns = g.StateChange(new Transitions.Change(NetState.Online, NetState.DnsBroken, "DNS failing", "x", true), wanted: true);
        Assert.Equal("DNS failing", dns!.Title);
    }

    [Fact]
    public void A_held_internet_target_is_released_after_the_maximum_hold_without_a_check()
    {
        var g = new ToastGate();
        Stuck(g, T("1.1.1.1", "chrome", Down), Down);
        Assert.True(g.Flush(Down.AddSeconds(5)).NeedsCheck);
        var r = g.Flush(Down + ToastGate.MaxHold);
        Assert.Equal("intent", Assert.Single(r.Toasts).Kind); Assert.False(r.NeedsCheck);
    }

    [Fact]
    public void Monitor_balloons_without_an_outage_behave_as_before()
    {
        var g = new ToastGate();
        g.Observe(NetState.Online, Down);
        Assert.Null(g.StateChange(new Transitions.Change(NetState.Online, NetState.IntranetOnly, "Internet lost", "x", true), wanted: false));
        g.Observe(NetState.LinkDown, Down.AddSeconds(5));
        var link = g.StateChange(new Transitions.Change(NetState.Online, NetState.LinkDown, "Link down", "x", true), wanted: true);
        Assert.Equal("Link down", link!.Title);
        g.Observe(NetState.Online, Down.AddSeconds(65));
        var back = Assert.Single(g.Flush(Down.AddSeconds(65)).Toasts);
        Assert.Equal("Back online", back.Title); Assert.Contains("the link is down for 1 min 0 s", back.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("45 s", ToastGate.Duration(TimeSpan.FromSeconds(45))); Assert.Equal("1 h 3 min", ToastGate.Duration(TimeSpan.FromMinutes(63)));
    }
}
