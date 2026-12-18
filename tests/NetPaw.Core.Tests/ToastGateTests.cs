using NetPaw.Connectivity;
using NetPaw.Model;
using NetPaw.Net;
using NetPaw.Reach;
using Xunit;

namespace NetPaw.Tests;

/// <summary>Operator report 2026-12-17: the internet line was down 22:27:34–22:29:34 Berlin (LAN, gateway 10.0.0.1 and DNS
/// 10.10.0.53 up; 1.1.1.1 and 9.9.9.9 failed) and NetPaw sent one balloon per program. These replay that case and its
/// neighbours (and the #162 review findings) through the gate. Times are the gate's monotonic clock.</summary>
public class ToastGateTests
{
    static readonly DateTimeOffset Down = new(2026, 12, 17, 21, 27, 34, TimeSpan.Zero);   // 22:27:34 Berlin

    static StuckTarget T(string remote, string proc, DateTimeOffset since, bool onLink = false, int port = 443, ReachKind kind = ReachKind.TempAddress) =>
        new(remote, port, 100, proc, onLink ? StuckKind.OnLinkSilent : StuckKind.OffLinkNoReply,
            new ReachDecision(kind, remote, null, null, kind == ReachKind.TempAddress ? new IpAddr(remote[..remote.LastIndexOf('.')] + ".254", 24) : null, "x"), since, onLink);

    static void Stuck(ToastGate g, StuckTarget t, DateTimeOffset at) => g.Stuck(t, Advisor.FromStuck(t, at), at);

    /// <summary>Two observations spanning the grace: what makes a state count (one failed probe does not).</summary>
    static void Hold(ToastGate g, NetState s, DateTimeOffset from, int seconds = 5, bool checksOn = true)
    {
        g.Observe(s, from, checksOn);
        g.Observe(s, from.AddSeconds(seconds), checksOn);
    }

    /// <summary>An ESTABLISHED row (the evidence a new connection got through).</summary>
    static TcpEndpoint E(string remote, int localPort) => new(remote, 443, 100, "10.0.0.5", localPort);

    static Transitions.Change Ch(NetState from, NetState to, string title) => new(from, to, title, "x", Snapshot.IsProblem(to));

    [Fact]
    public void Replay_internet_down_many_programs_one_cause_balloon_then_one_recovery_with_the_duration()
    {
        var g = new ToastGate();
        Hold(g, NetState.Online, Down.AddSeconds(-40));
        // The programs fail before the state check notices: their balloons are held, not shown.
        Stuck(g, T("142.251.152.13", "chrome", Down.AddSeconds(-2)), Down.AddSeconds(2));
        Stuck(g, T("52.112.0.10", "Teams", Down), Down.AddSeconds(2));
        var early = g.Flush(Down.AddSeconds(2));
        Assert.Empty(early.Toasts); Assert.True(early.NeedsCheck);
        // Checks at +6 and +11 see "intranet only": one balloon for the cause, none per program.
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(6));
        Assert.Empty(g.Flush(Down.AddSeconds(6)).Toasts);                // one check is not an outage yet
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(11));
        var cause = g.Flush(Down.AddSeconds(11));
        var c = Assert.Single(cause.Toasts);
        Assert.Equal("cause", c.Kind); Assert.Equal("Internet unreachable", c.Title); Assert.Contains("chrome, Teams cannot connect", c.Text);
        Assert.Empty(cause.ForPanel);
        // More programs during the outage: silent, but logged.
        for (var i = 0; i < 10; i++) Stuck(g, T($"20.{i}.1.1", $"app{i}", Down.AddSeconds(30)), Down.AddSeconds(36));
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(40));
        Assert.Empty(g.Flush(Down.AddSeconds(40)).Toasts);
        Assert.Equal(12, g.Suppressed.Count(s => s.Contains("internet is unreachable")));
        Assert.Contains(g.Suppressed, s => s.Contains("chrome cannot reach 142.251.152.13:443"));
        // Recovery at 22:29:34 (confirmed by the next check): one balloon with the duration and the held-back count.
        g.Observe(NetState.Online, Down.AddSeconds(120));
        Assert.Empty(g.Flush(Down.AddSeconds(120)).Toasts);
        g.Observe(NetState.Online, Down.AddSeconds(125));
        var back = Assert.Single(g.Flush(Down.AddSeconds(125)).Toasts);
        Assert.Equal("recovery", back.Kind); Assert.Equal("Internet is back", back.Title);
        Assert.Contains("for 1 min 54 s", back.Text); Assert.Contains("12 program alerts were held back", back.Text);
        // The monitor's own "Back online" does not repeat it.
        Assert.Null(g.StateChange(Ch(NetState.IntranetOnly, NetState.Online, "Back online"), Down.AddSeconds(126), wanted: true));
    }

    [Fact]
    public void An_internet_or_overlay_address_never_gets_reach_or_a_temporary_address()
    {
        var t = T("142.251.152.13", "chrome", Down);
        Assert.True(t.Internet);
        var a = Advisor.FromStuck(t, Down.AddSeconds(2));
        Assert.DoesNotContain("reach 142", a.Text); Assert.DoesNotContain("temporary address", a.Text);
        Assert.Contains("internet address", a.Text); Assert.Equal(RepairKind.None, a.Repair);
        var cgnat = T("100.101.5.9", "tailscale-app", Down);
        Assert.False(cgnat.Internet);                                         // not explained by an internet outage …
        Assert.Contains("VPN overlay address", Advisor.FromStuck(cgnat, Down).Text);   // … and no temporary address either
        Assert.False(T("172.31.9.9", "x", Down).Internet);                   // private: the temp-address advice stays
        Assert.Contains("'reach 172.31.9.9' adds a temporary address", Advisor.FromStuck(T("172.31.9.9", "x", Down), Down).Text);
        Assert.False(T("198.51.100.77", "x", Down, onLink: true).Internet);   // on this adapter's subnet: not "internet"
        Assert.True(IpMath.IsPrivate("127.0.0.53")); Assert.True(IpMath.IsPrivate("100.64.0.1")); Assert.True(IpMath.IsPrivate("100.127.255.254"));
        Assert.False(IpMath.IsPrivate("100.128.0.1")); Assert.False(IpMath.IsPrivate("100.63.255.255"));
    }

    [Fact]
    public void A_flapping_line_announces_the_first_drop_only()
    {
        var g = new ToastGate();
        var at = Down;
        Hold(g, NetState.Online, at.AddSeconds(-20));
        var shown = new List<GateToast>();
        for (var flap = 0; flap < 4; flap++)
        {
            Stuck(g, T("1.1.1.1", "chrome", at), at);
            Hold(g, NetState.IntranetOnly, at.AddSeconds(2));
            shown.AddRange(g.Flush(at.AddSeconds(7)).Toasts);
            Hold(g, NetState.Online, at.AddSeconds(20));
            shown.AddRange(g.Flush(at.AddSeconds(25)).Toasts);
            at = at.AddSeconds(60);
        }
        Assert.Equal(["cause", "recovery"], shown.Select(t => t.Kind));
        Assert.Contains(g.Suppressed, s => s.Contains("flapping"));
        // The monitor balloon for a flap is held back too.
        Hold(g, NetState.IntranetOnly, at);
        Assert.Null(g.StateChange(Ch(NetState.Online, NetState.IntranetOnly, "Internet lost"), at.AddSeconds(5), wanted: true));
        Hold(g, NetState.Online, at.AddSeconds(20));
        g.Flush(at.AddSeconds(25));
        // Quiet for the cooldown: the next drop is announced again.
        var later = at.AddMinutes(6);
        Stuck(g, T("1.1.1.1", "chrome", later), later);
        Hold(g, NetState.IntranetOnly, later.AddSeconds(2));
        Assert.Equal("cause", Assert.Single(g.Flush(later.AddSeconds(7)).Toasts).Kind);
    }

    [Fact]
    public void Review1_a_single_failed_probe_or_a_dhcp_pass_is_not_an_outage_so_a_long_drop_after_it_is_announced()
    {
        var g = new ToastGate();
        Hold(g, NetState.Online, Down);
        g.Observe(NetState.IntranetOnly, Down.AddSeconds(10));               // one failed probe round
        g.Observe(NetState.Online, Down.AddSeconds(15));
        g.Observe(NetState.NoAddress, Down.AddSeconds(30));                  // DHCP renegotiating, 5 s (< the 10 s grace)
        g.Observe(NetState.NoAddress, Down.AddSeconds(35));
        Hold(g, NetState.Online, Down.AddSeconds(40));
        Assert.DoesNotContain(g.Suppressed, s => s.Contains("recovered"));    // no outage ended, so nothing to flap against
        // A real one-hour drop two minutes later: cause balloon, monitor balloon allowed, recovery with the duration.
        var t0 = Down.AddMinutes(2);
        Stuck(g, T("1.1.1.1", "chrome", t0), t0);
        Hold(g, NetState.IntranetOnly, t0.AddSeconds(1));
        Assert.Equal("cause", Assert.Single(g.Flush(t0.AddSeconds(6)).Toasts).Kind);
        Assert.NotNull(g.StateChange(Ch(NetState.Online, NetState.LinkDown, "Link down"), t0.AddSeconds(30), wanted: true));
        Hold(g, NetState.Online, t0.AddHours(1));
        Assert.Contains("for 59 min 59 s", Assert.Single(g.Flush(t0.AddHours(1).AddSeconds(5)).Toasts).Text);   // from the first check that saw it (t0+1 s)
    }

    [Fact]
    public void Review1_a_long_outage_ends_the_flapping_silence()
    {
        var g = new ToastGate();
        var at = Down;
        for (var i = 0; i < 3; i++)                                           // three confirmed drops a minute apart
        {
            Hold(g, NetState.IntranetOnly, at);
            Hold(g, NetState.Online, at.AddSeconds(20));
            g.Flush(at.AddSeconds(25));
            at = at.AddSeconds(60);
        }
        Hold(g, NetState.IntranetOnly, at);                                  // the fourth one stays
        Assert.Null(g.StateChange(Ch(NetState.Online, NetState.IntranetOnly, "Internet unreachable"), at.AddSeconds(5), wanted: true));   // monitor on: flapping, silent
        Assert.Empty(g.Flush(at.AddMinutes(1)).Toasts);                      // still flapping
        g.Observe(NetState.IntranetOnly, at + ToastGate.FlapLongOutage);
        var late = Assert.Single(g.Flush(at + ToastGate.FlapLongOutage).Toasts);
        Assert.Equal("cause", late.Kind); Assert.Contains("for 3 min 0 s now", late.Text); Assert.Contains("dropped", late.Text);
        Hold(g, NetState.Online, at.AddMinutes(10));
        Assert.Equal("recovery", Assert.Single(g.Flush(at.AddMinutes(10).AddSeconds(5)).Toasts).Kind);
    }

    [Fact]
    public void Review2_checks_off_a_burst_of_internet_targets_gives_one_balloon_and_no_probe_requests()
    {
        var g = new ToastGate();
        Hold(g, NetState.ChecksOff, Down, checksOn: false);
        var procs = new[] { "chrome", "Teams", "OneDrive", "Spotify" };
        for (var i = 0; i < procs.Length; i++) Stuck(g, T($"20.{i}.1.1", procs[i], Down.AddSeconds(i)), Down.AddSeconds(10 + i));
        var r = g.Flush(Down.AddSeconds(14));
        Assert.False(r.NeedsCheck);                                           // no probe round with checks off
        var one = Assert.Single(r.Toasts);
        Assert.Equal("Internet may be down", one.Title); Assert.Contains("chrome, Teams, OneDrive and 1 more", one.Text);
        Assert.Equal("Internet may be down", Assert.Single(r.ForPanel).Title);   // the state, not one line per program
        // A LAN target still shows while the internet is inferred down.
        Stuck(g, T("192.168.1.20", "nas-sync", Down.AddSeconds(20), onLink: true, port: 445, kind: ReachKind.AlreadyReachable), Down.AddSeconds(20));
        Assert.Equal("nas-sync cannot reach 192.168.1.20:445", Assert.Single(g.Flush(Down.AddSeconds(20)).Toasts).Title);
        // The failures stop, but that is no evidence (the watcher reports each address once per 10 min): no "back".
        Assert.Empty(g.Flush(Down.AddSeconds(60)).Toasts);
        // A new internet connection completes: that is the evidence, one "seems back" balloon.
        g.Established([E("140.82.112.3", 50001)], Down.AddSeconds(90));
        g.Established([E("140.82.112.3", 50001), E("151.101.1.69", 50002)], Down.AddSeconds(92));
        var back = Assert.Single(g.Flush(Down.AddSeconds(92)).Toasts);
        Assert.Equal("Internet seems back", back.Title); Assert.Contains("4 program alerts were held back", back.Text);
        // A single internet target with checks off is just that program.
        var g2 = new ToastGate();
        Hold(g2, NetState.ChecksOff, Down, checksOn: false);
        Stuck(g2, T("1.1.1.1", "chrome", Down), Down.AddSeconds(10));
        Assert.Empty(g2.Flush(Down.AddSeconds(12)).Toasts);                  // waits a little for others to join
        Assert.Equal("intent", Assert.Single(g2.Flush(Down.AddSeconds(25)).Toasts).Kind);
    }

    [Fact]
    public void Review5A_checks_off_staggered_reports_with_a_flush_every_2_s_give_the_inference_not_per_program_balloons()
    {
        var g = new ToastGate();
        Hold(g, NetState.ChecksOff, Down, checksOn: false);
        var procs = new[] { "chrome", "Teams", "OneDrive", "Spotify", "Outlook" };
        var toasts = new List<GateToast>();
        for (var s = 0; s <= 1800; s += 2)                                    // a 30-minute outage; nothing recovers
        {
            var at = Down.AddSeconds(10 + s);
            if (s % 6 == 0 && s / 6 < procs.Length) Stuck(g, T($"20.{s}.1.1", procs[s / 6], at.AddSeconds(-6)), at);   // one every 6 s
            g.Established([E("140.82.112.3", 50001)], at);                    // a connection from before the outage: not new
            var r = g.Flush(at);
            Assert.False(r.NeedsCheck);
            toasts.AddRange(r.Toasts);
        }
        // One balloon for the outage; no "back" without evidence (the reports stop after +34 s, the internet does not
        // come back); after 10 min without a new failure the inference ends quietly. None per program.
        Assert.Equal(["Internet may be down"], toasts.Select(t => t.Title));
        Assert.Contains(g.Suppressed, x => x.Contains("no evidence the internet is back"));
        Assert.Equal(5, g.Suppressed.Count(x => x.Contains("probably down")));
    }

    [Fact]
    public void Review5B_back_on_evidence_then_one_program_failing_alone_gets_its_own_balloon()
    {
        var g = new ToastGate();
        Hold(g, NetState.ChecksOff, Down, checksOn: false);
        g.Established([E("140.82.112.3", 50001)], Down);
        Stuck(g, T("20.0.1.1", "chrome", Down), Down.AddSeconds(10));
        Stuck(g, T("20.1.1.1", "Teams", Down), Down.AddSeconds(10));
        Stuck(g, T("20.2.1.1", "updater", Down), Down.AddSeconds(10));
        var start = g.Flush(Down.AddSeconds(10));
        Assert.Equal("Internet may be down", Assert.Single(start.Toasts).Title);
        Assert.Contains(start.ForPanel, a => a.Title == "Internet may be down");   // the panel shows the state too
        // The updater keeps failing on new addresses: still the outage, silent, no "back".
        var toasts = new List<GateToast>();
        for (var s = 12; s <= 120; s += 2)
        {
            if (s % 10 == 0) Stuck(g, T($"30.{s}.0.1", "updater", Down.AddSeconds(s - 6)), Down.AddSeconds(s));
            g.Established([E("140.82.112.3", 50001)], Down.AddSeconds(s));
            toasts.AddRange(g.Flush(Down.AddSeconds(s)).Toasts);
        }
        Assert.Empty(toasts);
        // A new internet connection completes: one "seems back"; the updater's next failure is its own balloon.
        g.Established([E("140.82.112.3", 50001), E("13.107.42.14", 50010)], Down.AddSeconds(122));
        Assert.Equal("Internet seems back", Assert.Single(g.Flush(Down.AddSeconds(122)).Toasts).Title);
        Stuck(g, T("30.200.0.1", "updater", Down.AddSeconds(124)), Down.AddSeconds(130));
        Assert.Empty(g.Flush(Down.AddSeconds(131)).Toasts);                   // waits for others to join
        Assert.Equal("updater cannot reach 30.200.0.1:443", Assert.Single(g.Flush(Down.AddSeconds(146)).Toasts).Title);
    }

    /// <summary>A gate in the inferred outage, with one internet connection from before it as the baseline.</summary>
    static ToastGate Inferred()
    {
        var g = new ToastGate();
        Hold(g, NetState.ChecksOff, Down, checksOn: false);
        g.Established([E("140.82.112.3", 50001)], Down);
        Stuck(g, T("20.0.1.1", "chrome", Down), Down.AddSeconds(10));
        Stuck(g, T("20.1.1.1", "Teams", Down), Down.AddSeconds(10));
        Stuck(g, T("20.2.1.1", "updater", Down), Down.AddSeconds(10));
        Assert.Equal(ToastGate.MayBeDown, Assert.Single(g.Flush(Down.AddSeconds(10)).Toasts).Title);
        return g;
    }

    [Fact]
    public void Review6_a_failed_table_read_keeps_the_baseline_so_the_next_good_sample_is_no_evidence()
    {
        var g = Inferred();
        g.Established(null, Down.AddSeconds(12));                            // the read failed
        g.Established([E("140.82.112.3", 50001)], Down.AddSeconds(14));      // same connection as before: nothing new
        var r = g.Flush(Down.AddSeconds(14));
        Assert.Empty(r.Toasts); Assert.False(r.InferenceEnded);
    }

    [Fact]
    public void Review6_a_new_connection_to_a_private_overlay_or_fake_ip_address_is_no_evidence()
    {
        var g = Inferred();
        g.Established([E("140.82.112.3", 50001), E("192.168.1.20", 50002), E("100.100.1.1", 50003), E("198.18.0.7", 50004)], Down.AddSeconds(12));
        Assert.Empty(g.Flush(Down.AddSeconds(12)).Toasts);
        g.Established([E("140.82.112.3", 50001), E("13.107.42.14", 50005)], Down.AddSeconds(14));   // a real one
        var r = g.Flush(Down.AddSeconds(14));
        Assert.Equal("Internet seems back", Assert.Single(r.Toasts).Title);
        Assert.True(r.InferenceEnded);                                         // the panel drops its "may be down" line
        Assert.True(IpMath.IsBenchmark("198.19.255.1")); Assert.False(IpMath.IsBenchmark("198.20.0.1"));
    }

    [Fact]
    public void Negative_no_inference_for_one_program_with_three_dead_hosts_or_two_programs_with_one_host()
    {
        var g = new ToastGate();
        Hold(g, NetState.ChecksOff, Down, checksOn: false);
        for (var i = 0; i < 3; i++) Stuck(g, T($"20.{i}.1.1", "updater", Down), Down.AddSeconds(10 + i));
        var one = Assert.Single(g.Flush(Down.AddSeconds(30)).Toasts);
        Assert.Equal("updater cannot reach 3 targets", one.Title);

        var g2 = new ToastGate();
        Hold(g2, NetState.ChecksOff, Down, checksOn: false);
        Stuck(g2, T("20.0.1.1", "chrome", Down), Down.AddSeconds(10));
        Stuck(g2, T("20.0.1.1", "Teams", Down), Down.AddSeconds(11));
        var two = Assert.Single(g2.Flush(Down.AddSeconds(30)).Toasts);
        Assert.Equal("2 programs cannot reach 1 target", two.Title);
        Assert.DoesNotContain(g.Suppressed.Concat(g2.Suppressed), x => x.Contains("probably down"));
    }

    [Fact]
    public void Review5C_a_long_flapping_outage_nobody_noticed_and_the_monitor_off_gives_no_late_balloon()
    {
        var g = new ToastGate();
        var at = Down;
        for (var i = 0; i < 3; i++)
        {
            Hold(g, NetState.IntranetOnly, at);
            Hold(g, NetState.Online, at.AddSeconds(20));
            g.Flush(at.AddSeconds(25));
            at = at.AddSeconds(60);
        }
        Hold(g, NetState.IntranetOnly, at);
        Assert.Null(g.StateChange(Ch(NetState.Online, NetState.IntranetOnly, "Internet unreachable"), at.AddSeconds(3), wanted: false));
        g.Observe(NetState.IntranetOnly, at + ToastGate.FlapLongOutage);
        Assert.Empty(g.Flush(at + ToastGate.FlapLongOutage).Toasts);        // a steady outage would give none either
        // A program affected later: the normal cause balloon.
        Stuck(g, T("1.1.1.1", "chrome", at.AddMinutes(4)), at.AddMinutes(4));
        g.Observe(NetState.IntranetOnly, at.AddMinutes(4).AddSeconds(5));
        Assert.Equal("Internet unreachable", Assert.Single(g.Flush(at.AddMinutes(4).AddSeconds(5)).Toasts).Title);
    }

    [Fact]
    public void Review5D_the_check_request_gap_is_shorter_than_the_hold() => Assert.True(ToastGate.CheckAskGap < ToastGate.MaxHold);

    [Fact]
    public void Review3_a_target_stuck_just_before_the_recovery_is_judged_by_the_outage()
    {
        var g = new ToastGate();
        Hold(g, NetState.Online, Down);
        Stuck(g, T("1.1.1.1", "chrome", Down.AddSeconds(10)), Down.AddSeconds(10));
        Hold(g, NetState.IntranetOnly, Down.AddSeconds(12));
        Assert.Equal("cause", Assert.Single(g.Flush(Down.AddSeconds(17)).Toasts).Kind);
        Stuck(g, T("52.112.0.10", "Teams", Down.AddSeconds(55)), Down.AddSeconds(58));   // stuck while it was still down …
        Hold(g, NetState.Online, Down.AddSeconds(60));                        // … decided after the recovery
        var r = g.Flush(Down.AddSeconds(65));
        Assert.Equal(["recovery"], r.Toasts.Select(t => t.Kind));            // no "Teams cannot reach" after "Internet is back"
        Assert.Contains(g.Suppressed, s => s.Contains("Teams cannot reach"));
    }

    [Fact]
    public void Review4_the_recovery_names_the_first_cause_and_checks_off_is_not_a_recovery()
    {
        var g = new ToastGate();
        Hold(g, NetState.Online, Down);
        Hold(g, NetState.LinkDown, Down.AddSeconds(10));
        Assert.Equal("Link down", g.StateChange(Ch(NetState.Online, NetState.LinkDown, "Link down"), Down.AddSeconds(15), wanted: true)!.Title);
        Hold(g, NetState.NoAddress, Down.AddSeconds(30), seconds: 12);        // cable back, DHCP slow
        Hold(g, NetState.Online, Down.AddSeconds(70));
        var back = Assert.Single(g.Flush(Down.AddSeconds(75)).Toasts);
        Assert.Contains("The link is down for 1 min 0 s", back.Text);
        // Checks turned off in the middle of an internet outage: tracking ends quietly, no "Internet is back".
        var g2 = new ToastGate();
        Hold(g2, NetState.Online, Down);
        Hold(g2, NetState.IntranetOnly, Down.AddSeconds(10));
        g2.StateChange(Ch(NetState.Online, NetState.IntranetOnly, "Internet lost"), Down.AddSeconds(15), wanted: true);
        Hold(g2, NetState.ChecksOff, Down.AddSeconds(40), checksOn: false);
        Assert.Empty(g2.Flush(Down.AddSeconds(45)).Toasts);
        Assert.Contains(g2.Suppressed, s => s.Contains("checks turned off"));
    }

    [Fact]
    public void Gateway_down_explains_off_link_targets_but_not_a_silent_host_on_this_subnet()
    {
        var g = new ToastGate();
        Hold(g, NetState.NoGateway, Down);
        Stuck(g, T("10.20.0.5", "rdp", Down.AddSeconds(5), port: 3389), Down.AddSeconds(6));   // off-link LAN: the gateway explains it
        Stuck(g, T("8.8.8.8", "chrome", Down.AddSeconds(5)), Down.AddSeconds(6));
        Stuck(g, T("192.168.1.50", "nas-sync", Down.AddSeconds(5), onLink: true, port: 445, kind: ReachKind.AlreadyReachable), Down.AddSeconds(6));
        g.Observe(NetState.NoGateway, Down.AddSeconds(10));
        var r = g.Flush(Down.AddSeconds(10));
        Assert.Equal(["cause", "intent"], r.Toasts.Select(t => t.Kind));
        Assert.Equal("Gateway unreachable", r.Toasts[0].Title);
        Assert.Equal("nas-sync cannot reach 192.168.1.50:445", r.Toasts[1].Title);
        Assert.Single(r.ForPanel);
    }

    [Fact]
    public void A_lan_target_while_the_internet_works_shows_at_once_then_rate_limits_and_groups()
    {
        var g = new ToastGate();
        Hold(g, NetState.Online, Down);
        Stuck(g, T("192.168.88.1", "msedge", Down, port: 80), Down.AddSeconds(6));
        var one = g.Flush(Down.AddSeconds(6));                                // LAN: no hold for a state check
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
        Hold(g, NetState.DnsBroken, Down);
        Stuck(g, T("93.184.216.34", "curl", Down.AddSeconds(6)), Down.AddSeconds(6));
        Assert.Empty(g.Flush(Down.AddSeconds(6)).Toasts);                    // held for a fresh check first
        g.Observe(NetState.DnsBroken, Down.AddSeconds(9));
        Assert.Equal("intent", Assert.Single(g.Flush(Down.AddSeconds(9)).Toasts).Kind);   // DNS explains no connection to an address
        Assert.Equal("DNS failing", g.StateChange(Ch(NetState.Online, NetState.DnsBroken, "DNS failing"), Down.AddSeconds(10), wanted: true)!.Title);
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
        Hold(g, NetState.Online, Down);
        Assert.Null(g.StateChange(Ch(NetState.Online, NetState.IntranetOnly, "Internet lost"), Down.AddSeconds(6), wanted: false));
        g = new ToastGate();
        Assert.Equal("Configured", g.StateChange(Ch(NetState.Unknown, NetState.ChecksOff, "Configured"), Down.AddSeconds(7), wanted: true)!.Title);
        Assert.Equal("45 s", ToastGate.Duration(TimeSpan.FromSeconds(45))); Assert.Equal("1 h 3 min", ToastGate.Duration(TimeSpan.FromMinutes(63)));
    }
}
