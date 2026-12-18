namespace NetPaw.Connectivity;

/// <summary>A balloon the tray should show. <paramref name="Kind"/>: "cause", "recovery", "intent" or "state".</summary>
public sealed record GateToast(string Title, string Text, bool Warning, string Kind);

/// <summary>What one <see cref="ToastGate.Flush"/> decided: the balloons to show and the advisories for the panel.
/// <see cref="InferenceEnded"/>: the inferred "internet may be down" state ended; the panel drops its <see cref="ToastGate.MayBeDown"/> line.</summary>
public sealed record GateResult(IReadOnlyList<GateToast> Toasts, IReadOnlyList<Advisory> ForPanel, bool NeedsCheck, bool InferenceEnded = false);

/// <summary>
/// Makes the "X cannot reach Y" balloons situation-aware (operator report 2026-12-17: one balloon per program while the
/// internet line was down). The connection state gates them:
/// <list type="bullet">
/// <item>A general cause (link, address, gateway, internet, captive portal) gives ONE balloon; targets it explains give
/// none of their own; ONE recovery balloon names the first cause and the duration.</item>
/// <item>An outage counts only once confirmed (two state checks spanning the grace time), so a single failed probe or the
/// "no address" pass during DHCP is not an outage, and cannot make a later real outage look like flapping.</item>
/// <item>A program can fail before the state check notices: a stuck internet target is held until a state check that
/// finished after it was seen (at most <see cref="MaxHold"/>), then judged against the cause that held around the moment
/// it got stuck (so a connection stuck just before the recovery does not toast right after "Internet is back").</item>
/// <item>Checks off (the default): no probe knows about the internet, so internet targets from several programs failing
/// within <see cref="InferWindow"/> count as "internet may be down": one balloon, their own balloons held back. A new
/// internet target waits <see cref="InferDelay"/> for others to join. One such balloon per outage: it ends only on
/// evidence (<see cref="Established"/>: a new connection to an internet address completed), with one "seems back"
/// balloon, or quietly after <see cref="InferQuiet"/> without a new failure. The watcher reports each address once per
/// 10 min, so the end of a burst is no evidence. After the end, a program failing alone gets its own balloon.</item>
/// <item>What no cause explains (a silent LAN host, anything while only DNS fails) still shows; several at once give one
/// grouped balloon; intent balloons are rate-limited (<see cref="IntentGap"/>).</item>
/// <item>A drop within <see cref="FlapCooldown"/> of the last one ending is flapping and stays silent, until the outage
/// lasts <see cref="FlapLongOutage"/>: then it is announced after all, if a program is affected or the state balloon was
/// wanted (a steady outage nobody noticed gives no balloon either).</item>
/// <item>Nothing is lost: every suppressed balloon goes to <see cref="Log"/>; rate-limited ones still reach the panel.</item>
/// </list>
/// Pure: the (monotonic) clock and the state come in as arguments, so every rule has a test.
/// </summary>
public sealed class ToastGate
{
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan IntentGap = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FlapCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FlapLongOutage = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan InferDelay = TimeSpan.FromSeconds(15);   // three reports a few seconds apart still meet
    public static readonly TimeSpan InferWindow = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan InferQuiet = TimeSpan.FromMinutes(10);
    /// <summary>Title of the inferred-outage balloon and panel line.</summary>
    public const string MayBeDown = "Internet may be down";
    /// <summary>How often the tray may ask for a state check for held targets: well under <see cref="MaxHold"/>, so a held
    /// target is judged against a check that ran after it, not the state before the outage.</summary>
    public static readonly TimeSpan CheckAskGap = TimeSpan.FromSeconds(10);
    public const int InferTargets = 3, InferPrograms = 2, GroupLines = 3;
    static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);

    /// <summary>Where suppressed balloons go (the tray's log). Null = nowhere (tests read <see cref="Suppressed"/>).</summary>
    public Action<string>? Log { get; set; }
    /// <summary>Every suppressed line since start, newest last (bounded).</summary>
    public IReadOnlyList<string> Suppressed => _suppressed;

    readonly List<string> _suppressed = [];
    readonly List<(StuckTarget Target, Advisory Advisory, DateTimeOffset At)> _held = [];
    readonly List<(DateTimeOffset At, NetState? Cause)> _timeline = [];
    readonly List<string> _waiting = [];
    DateTimeOffset _stateAt = DateTimeOffset.MinValue;
    bool _checksOn = true;
    // Raw observations, before confirmation.
    int _rawCount, _clearCount;
    DateTimeOffset _rawSince, _clearSince;
    // The confirmed outage.
    NetState? _cause, _firstCause, _announcedCause;
    DateTimeOffset _outageStart;
    bool _announced, _flapping;
    int _heldBack, _flaps;
    bool _stateWanted;
    DateTimeOffset? _lastOutageEnd, _lastIntentToast, _lastInferToast;
    // Checks off: recent internet reports, and the inferred outage they make.
    readonly List<(StuckTarget Target, Advisory Advisory, DateTimeOffset At)> _netReports = [], _inferSuppressed = [];
    bool _inferred, _inferAnnounced;
    DateTimeOffset _inferSince, _lastNetFailure;
    HashSet<string>? _established;
    bool _evidence, _inferEnded;
    int _inferHeld;
    GateToast? _recovery;

    /// <summary>The general cause a state stands for, or null when the state explains no failed connection.</summary>
    public static NetState? CauseOf(NetState s) =>
        s is NetState.LinkDown or NetState.NoAddress or NetState.NoGateway or NetState.IntranetOnly or NetState.CaptivePortal or NetState.DnsBroken ? s : null;

    /// <summary>Causes only a probe can see: with checks off nothing says when they end.</summary>
    static bool ProbeBased(NetState c) => c is NetState.IntranetOnly or NetState.CaptivePortal or NetState.DnsBroken;

    /// <summary>How long a cause must hold before it counts (the tray's grace: DHCP passes through "no address").</summary>
    static TimeSpan Grace(NetState c) => c == NetState.NoAddress ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3);

    /// <summary>Does the cause explain why this connection gets no answer? DNS failing explains no TCP connection (the
    /// program already has the address); the internet being down explains internet targets only.</summary>
    public static bool Explains(NetState cause, StuckTarget t) => cause switch
    {
        NetState.LinkDown or NetState.NoAddress => true,
        NetState.NoGateway => !t.OnLink,
        NetState.IntranetOnly or NetState.CaptivePortal => t.Internet,
        _ => false,
    };

    static string CauseTitle(NetState c) => c switch
    {
        NetState.LinkDown => "Link down",
        NetState.NoAddress => "No address",
        NetState.NoGateway => "Gateway unreachable",
        NetState.IntranetOnly => "Internet unreachable",
        NetState.CaptivePortal => "Captive portal",
        _ => "DNS failing",
    };

    static string CauseText(NetState c) => c switch
    {
        NetState.LinkDown => "the link is down",
        NetState.NoAddress => "there is no IPv4 address",
        NetState.NoGateway => "the gateway does not answer",
        NetState.IntranetOnly => "the internet is unreachable (the LAN works)",
        NetState.CaptivePortal => "a login page intercepts web traffic",
        _ => "DNS is failing",
    };

    static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>"45 s", "2 min 0 s", "1 h 3 min".</summary>
    public static string Duration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{Math.Max(0, (int)d.TotalSeconds)} s";

    void Suppress(string why, string line)
    {
        var s = $"toast suppressed ({why}): {line}";
        _suppressed.Add(s); if (_suppressed.Count > 200) _suppressed.RemoveAt(0);
        Log?.Invoke(s);
    }

    string FlapWhy => $"flapping, drop {_flaps} within {Duration(FlapCooldown)}";

    void StartOutage(DateTimeOffset start, NetState cause)
    {
        _cause = _firstCause = cause; _outageStart = start; _announced = false; _announcedCause = null; _recovery = null; _stateWanted = false;
        _flapping = _lastOutageEnd is { } end && start - end < FlapCooldown;
        _flaps = _flapping ? _flaps + 1 : 0;
    }

    void EndOutage(DateTimeOffset end, bool silent = false)
    {
        var was = _firstCause!.Value;
        var took = Duration(end - _outageStart);
        if (_announced && !silent)
            _recovery = new GateToast(was == NetState.IntranetOnly ? "Internet is back" : "Back online",
                $"{Cap(CauseText(was))} for {took}." + (_heldBack > 0 ? $" {_heldBack} program alert{(_heldBack == 1 ? " was" : "s were")} held back (see the log)." : ""), false, "recovery");
        else Suppress(silent ? "checks turned off, outage tracking ended" : _flapping ? FlapWhy : "outage not announced", $"recovered after {took}: {CauseText(was)}");
        _cause = _firstCause = null; _lastOutageEnd = end; _heldBack = 0; _waiting.Clear();
    }

    /// <summary>One finished state check (every round). <paramref name="checksOn"/>: connectivity checks enabled.</summary>
    public void Observe(NetState state, DateTimeOffset at, bool checksOn = true)
    {
        if (state == NetState.Unknown) return;
        _checksOn = checksOn;
        _stateAt = at;
        var raw = CauseOf(state);
        // Checks turned off mid-outage: nothing can say when a probe-only cause ends. Stop tracking, quietly.
        if (!checksOn && _cause is { } probed && ProbeBased(probed)) { EndOutage(at, silent: true); _rawCount = 0; }
        _timeline.Add((at, raw));
        _timeline.RemoveAll(x => at - x.At > Keep);
        if (raw is { } c)
        {
            _clearCount = 0;
            if (_rawCount++ == 0) _rawSince = at;
            if (_cause is null) { if (_rawCount >= 2 && at - _rawSince >= Grace(c)) StartOutage(_rawSince, c); }
            else _cause = c;
            return;
        }
        _rawCount = 0;
        if (_cause is null) { if (_heldBack > 0) { _heldBack = 0; _waiting.Clear(); } return; }   // a blip that never confirmed
        if (_clearCount++ == 0) _clearSince = at;
        if (_clearCount >= 2 && at - _clearSince >= TimeSpan.FromSeconds(3)) EndOutage(_clearSince);
    }

    /// <summary>The tray's grace-confirmed state change (the old monitor balloon). <paramref name="wanted"/> = monitor mode
    /// or a link event. A problem the tray confirmed also confirms the outage here. Recoveries from a tracked outage come
    /// from <see cref="Flush"/> (with the duration), so this returns null for them.</summary>
    public GateToast? StateChange(Transitions.Change change, DateTimeOffset at, bool wanted)
    {
        if (change.IsProblem)
        {
            if (_cause is null && CauseOf(change.To) is { } c) StartOutage(at, c);
            if (!wanted) return null;
            _stateWanted = true;
            if (_flapping) { Suppress(FlapWhy, $"{change.Title}: {change.Text}"); return null; }
            if (_announced && _announcedCause == change.To) { Suppress("already announced", $"{change.Title}: {change.Text}"); return null; }
            if (_cause is not null) { _announced = true; _announcedCause = change.To; }
            return new GateToast(change.Title, change.Text, true, "state");
        }
        if (_recovery is not null || _cause is not null || _lastOutageEnd is not null && CauseOf(change.From) is not null) return null;   // Flush says it, with the duration
        return wanted ? new GateToast(change.Title, change.Text, false, "state") : null;
    }

    /// <summary>A stuck connection the intent watcher reported, with its advice. Decided at the next <see cref="Flush"/>.</summary>
    public void Stuck(StuckTarget target, Advisory advisory, DateTimeOffset at)
    {
        _held.Add((target, advisory, at));
        _netReports.RemoveAll(x => at - x.At > InferWindow);
        if (target.Internet) { _netReports.Add((target, advisory, at)); _lastNetFailure = at; }
    }

    /// <summary>The ESTABLISHED rows of the TCP table, each watcher sample. A connection to an internet address that was
    /// not established in the previous sample completed its handshake just now: the evidence that ends an inferred outage.
    /// <paramref name="rows"/> null = the table read failed: no sample, the baseline stays (an empty baseline would make
    /// every connection look new). Private, 100.64/10 and 198.18/15 (fake-IP proxies) addresses are no evidence.</summary>
    public void Established(IEnumerable<Net.TcpEndpoint>? rows, DateTimeOffset at)
    {
        if (rows is null) return;
        var now = rows.Where(r => Net.IpMath.IsIPv4(r.Remote) && !Net.IpMath.IsPrivate(r.Remote) && !Net.IpMath.IsBenchmark(r.Remote)).Select(r => r.Key).ToHashSet();
        if (_inferred && _established is { } before && now.Any(k => !before.Contains(k))) _evidence = true;
        _established = now;
    }

    /// <summary>The cause around a moment: the last observation at or before it, and the first one after it (the check that
    /// noticed what the program ran into). Either one explaining the target is enough.</summary>
    NetState? CauseAround(DateTimeOffset at, StuckTarget t)
    {
        var before = _timeline.LastOrDefault(x => x.At <= at).Cause;
        if (before is { } b && Explains(b, t)) return b;
        var after = _timeline.FirstOrDefault(x => x.At > at).Cause;
        if (after is { } a && Explains(a, t)) return a;
        return _cause is { } c && Explains(c, t) ? c : null;
    }

    /// <summary>Decides what to show now. <see cref="GateResult.NeedsCheck"/>: an internet target waits for a fresh state check.</summary>
    public GateResult Flush(DateTimeOffset at)
    {
        var toasts = new List<GateToast>();
        var panel = new List<Advisory>();
        if (_recovery is { } r) { toasts.Add(r); _recovery = null; }

        // A long outage ends the flapping silence: say it once, late.
        if (_cause is { } longCause && _flapping && at - _outageStart >= FlapLongOutage)
        {
            _flapping = false;
            if (!_announced && (_heldBack > 0 || _stateWanted))
            {
                _announced = true; _announcedCause = longCause;
                toasts.Add(new GateToast(CauseTitle(longCause), $"{Cap(CauseText(longCause))} for {Duration(at - _outageStart)} now (the line dropped {_flaps + 1} times within a few minutes).", true, "cause"));
            }
        }

        var ready = new List<(StuckTarget Target, Advisory Advisory)>();
        if (!_checksOn) InferInternet(at, toasts, panel);
        else if (_inferred) EndInference(at, null, null);   // checks on again: the probes say it now

        var needsCheck = false;
        foreach (var h in _held.ToList())
        {
            // Checks on: wait for a state check that finished after the program got stuck (it may fail before the check
            // notices). Checks off: wait a little for other programs to join a burst.
            if (h.Target.Internet && (_checksOn ? at - h.At < MaxHold && _stateAt <= h.At : at - h.At < InferDelay && !_inferred))
            {
                needsCheck |= _checksOn;
                continue;
            }
            _held.Remove(h);
            if (CauseAround(h.At, h.Target) is { } c)
            {
                _heldBack++;
                if (!_waiting.Contains(h.Target.Process)) _waiting.Add(h.Target.Process);
                Suppress(CauseText(c), $"{h.Advisory.Title} — {h.Advisory.Text}");
            }
            else if (!_checksOn && h.Target.Internet && _inferred)
            {
                _inferHeld++; _inferSuppressed.Add(h);
                Suppress("internet probably down (checks off)", $"{h.Advisory.Title} — {h.Advisory.Text}");
            }
            else ready.Add((h.Target, h.Advisory));
        }

        if (_cause is null && _rawCount == 0) { _heldBack = 0; _waiting.Clear(); }   // no outage now or pending: nothing to count toward one

        if (_cause is { } cause && _heldBack > 0 && !_announced)
        {
            if (_flapping) Suppress(FlapWhy, $"{CauseTitle(cause)}: {CauseText(cause)}");
            else
            {
                _announced = true; _announcedCause = cause;
                var who = _waiting.Count <= GroupLines ? string.Join(", ", _waiting) : $"{string.Join(", ", _waiting.Take(GroupLines))} and {_waiting.Count - GroupLines} more";
                toasts.Add(new GateToast(CauseTitle(cause), $"{Cap(CauseText(cause))}. {who} cannot connect; NetPaw holds back per-program alerts until it is back.", true, "cause"));
            }
        }

        if (ready.Count > 0)
        {
            panel.AddRange(ready.Select(x => x.Advisory));
            if (_lastIntentToast is { } last && at - last < IntentGap)
                foreach (var x in ready) Suppress($"rate limit, one per {(int)IntentGap.TotalSeconds} s; still in the panel", $"{x.Advisory.Title} — {x.Advisory.Text}");
            else
            {
                _lastIntentToast = at;
                toasts.Add(ready.Count == 1 ? new GateToast(ready[0].Advisory.Title, ready[0].Advisory.Text, ready[0].Advisory.Severity == AdvisorySeverity.Warning, "intent") : Group(ready));
            }
        }
        var ended = _inferEnded; _inferEnded = false;
        return new GateResult(toasts, panel, needsCheck, ended);
    }

    /// <summary>Checks off: internet targets from several programs failing within <see cref="InferWindow"/> are the
    /// internet. Starts the inferred outage on such a burst; ends it on evidence or after a long quiet.</summary>
    void InferInternet(DateTimeOffset at, List<GateToast> toasts, List<Advisory> panel)
    {
        _netReports.RemoveAll(x => at - x.At > InferWindow);
        if (_inferred)
        {
            if (_evidence) EndInference(at, toasts, panel);
            else if (at - _lastNetFailure >= InferQuiet) EndInference(at, null, panel, $"no new failed internet connection for {Duration(InferQuiet)}, and no evidence the internet is back");
            _evidence = false;
            return;
        }
        _evidence = false;
        if (_netReports.Select(x => x.Target.Remote).Distinct().Count() < InferTargets || _netReports.Select(x => x.Target.Process).Distinct().Count() < InferPrograms) return;
        _inferred = true; _inferSince = _netReports.Min(x => x.At); _inferHeld = 0; _inferSuppressed.Clear();
        var procs = _netReports.Select(x => x.Target.Process).Distinct().ToList();
        var who = procs.Count <= GroupLines ? string.Join(", ", procs) : $"{string.Join(", ", procs.Take(GroupLines))} and {procs.Count - GroupLines} more";
        var text = $"{who} get no answer from {_netReports.Select(x => x.Target.Remote).Distinct().Count()} internet addresses. NetPaw holds back per-program alerts until a new internet connection succeeds. Turn on connectivity checks for a definite answer.";
        panel.Add(new Advisory(AdvisorySeverity.Warning, MayBeDown, text, false));
        _inferAnnounced = _lastInferToast is not { } li || at - li >= FlapCooldown;
        if (_inferAnnounced) { _lastInferToast = at; toasts.Add(new GateToast(MayBeDown, text, true, "cause")); }
        else Suppress($"already said within {Duration(FlapCooldown)}", $"Internet may be down: {text}");
    }

    /// <summary>Ends the inferred outage. With evidence (<paramref name="quiet"/> null): one "seems back" balloon, if "may be
    /// down" was shown. Otherwise only a log line. Held targets still in the window go to the panel.</summary>
    void EndInference(DateTimeOffset at, List<GateToast>? toasts, List<Advisory>? panel, string? quiet = null)
    {
        var text = $"A new internet connection succeeded; failures were seen for about {Duration(at - _inferSince)}."
                 + (_inferHeld > 0 ? $" {_inferHeld} program alert{(_inferHeld == 1 ? " was" : "s were")} held back (see the log)." : "");
        if (quiet is null && toasts is not null && _inferAnnounced) toasts.Add(new GateToast("Internet seems back", text, false, "recovery"));
        else Suppress(quiet ?? (toasts is null ? "checks turned on, the probes take over" : "\"may be down\" was not shown"), $"internet inference ended after {Duration(at - _inferSince)}");
        if (panel is not null) panel.AddRange(_inferSuppressed.Where(x => at - x.At <= InferWindow).Select(x => x.Advisory));
        _inferred = false; _inferAnnounced = false; _inferHeld = 0; _inferSuppressed.Clear(); _netReports.Clear(); _inferEnded = true;
    }

    static GateToast Group(List<(StuckTarget Target, Advisory Advisory)> ready)
    {
        var procs = ready.Select(x => x.Target.Process).Distinct().ToList();
        var targets = ready.Select(x => $"{x.Target.Remote}:{x.Target.Port}").Distinct().ToList();
        var title = procs.Count == 1 ? $"{procs[0]} cannot reach {targets.Count} targets" : $"{procs.Count} programs cannot reach {targets.Count} target{(targets.Count == 1 ? "" : "s")}";
        var lines = ready.Take(GroupLines).Select(x => $"{x.Target.Process} → {x.Target.Remote}:{x.Target.Port}").ToList();
        if (ready.Count > GroupLines) lines.Add($"and {ready.Count - GroupLines} more");
        return new GateToast(title, string.Join("\n", lines) + "\nDetails and fixes are in the panel.", ready.Any(x => x.Advisory.Severity == AdvisorySeverity.Warning), "intent");
    }
}
