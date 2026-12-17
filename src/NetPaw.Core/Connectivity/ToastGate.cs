namespace NetPaw.Connectivity;

/// <summary>A balloon the tray should show. <paramref name="Kind"/>: "cause", "recovery", "intent" or "state".</summary>
public sealed record GateToast(string Title, string Text, bool Warning, string Kind);

/// <summary>What one <see cref="ToastGate.Flush"/> decided: the balloons to show and the advisories for the panel.</summary>
public sealed record GateResult(IReadOnlyList<GateToast> Toasts, IReadOnlyList<Advisory> ForPanel, bool NeedsCheck);

/// <summary>
/// Makes the "X cannot reach Y" toasts situation-aware (operator report 2026-12-17: one balloon per program while the
/// internet line was down). The connection state gates them:
/// <list type="bullet">
/// <item>While a general cause holds (link, address, gateway, internet), targets the cause explains give no balloon of
/// their own. One balloon names the cause, one names the recovery with the duration.</item>
/// <item>A program can fail before the state check notices: a stuck internet target is held until a state check that
/// finished after it was seen (or <see cref="MaxHold"/>), then dropped when the cause explains it.</item>
/// <item>What the cause does not explain (a LAN host) still gives a balloon; several at once give one grouped balloon,
/// and intent balloons are rate-limited (<see cref="IntentGap"/>).</item>
/// <item>A flapping line: an outage that starts within <see cref="FlapCooldown"/> of the last one ending stays silent.</item>
/// <item>Nothing is lost: every suppressed message goes to <see cref="Log"/>; rate-limited ones still reach the panel.</item>
/// </list>
/// Pure: the clock and the state come in as arguments, so every rule has a test.
/// </summary>
public sealed class ToastGate
{
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan IntentGap = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FlapCooldown = TimeSpan.FromMinutes(5);
    public const int GroupLines = 3;

    /// <summary>Where suppressed balloons go (the tray's log). Null = nowhere (tests read <see cref="Suppressed"/>).</summary>
    public Action<string>? Log { get; set; }
    /// <summary>Every suppressed line since start, newest last (bounded).</summary>
    public IReadOnlyList<string> Suppressed => _suppressed;

    readonly List<string> _suppressed = [];
    readonly List<(StuckTarget Target, Advisory Advisory, DateTimeOffset At)> _held = [];
    readonly List<string> _waiting = [];
    DateTimeOffset _stateAt = DateTimeOffset.MinValue;
    NetState? _cause;
    DateTimeOffset _outageStart;
    bool _announced, _flapping;
    NetState? _announcedCause;
    int _heldBack, _flaps;
    DateTimeOffset? _lastOutageEnd, _lastIntentToast;
    GateToast? _recovery;

    /// <summary>The general cause a state stands for, or null when the state explains no failed connection.</summary>
    public static NetState? CauseOf(NetState s) =>
        s is NetState.LinkDown or NetState.NoAddress or NetState.NoGateway or NetState.IntranetOnly or NetState.CaptivePortal or NetState.DnsBroken ? s : null;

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

    /// <summary>"45 s", "2 min 0 s", "1 h 3 min".</summary>
    public static string Duration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{Math.Max(0, (int)d.TotalSeconds)} s";

    void Suppress(string why, string line)
    {
        var s = $"toast suppressed ({why}): {line}";
        _suppressed.Add(s); if (_suppressed.Count > 200) _suppressed.RemoveAt(0);
        Log?.Invoke(s);
    }

    /// <summary>One finished state check (every round, checks on or off). Tracks the outage: start, cause, recovery.</summary>
    public void Observe(NetState state, DateTimeOffset at)
    {
        if (state == NetState.Unknown) return;
        _stateAt = at;
        var cause = CauseOf(state);
        if (cause is { } c)
        {
            if (_cause is null)
            {
                _outageStart = at; _announced = false; _heldBack = 0; _waiting.Clear(); _recovery = null;
                _flapping = _lastOutageEnd is { } end && at - end < FlapCooldown;
                if (_flapping) _flaps++; else _flaps = 0;
            }
            _cause = c;
            return;
        }
        if (_cause is not { } was) return;
        var took = Duration(at - _outageStart);
        if (_announced)
            _recovery = new GateToast(was == NetState.IntranetOnly ? "Internet is back" : "Back online",
                $"{char.ToUpperInvariant(CauseText(was)[0])}{CauseText(was)[1..]} for {took}." +
                (_heldBack > 0 ? $" {_heldBack} program alert{(_heldBack == 1 ? " was" : "s were")} held back (see the log)." : ""), false, "recovery");
        else Suppress(_flapping ? $"flapping, drop {_flaps} within {Duration(FlapCooldown)}" : "outage not announced", $"recovered after {took}: {CauseText(was)}");
        _cause = null; _lastOutageEnd = at;
    }

    /// <summary>The tray's grace-confirmed state change (the old monitor balloon). <paramref name="wanted"/> = monitor mode
    /// or a link event. Problems: shown when wanted and the line is not flapping. Recoveries from a tracked outage come from
    /// <see cref="Flush"/> (with the duration), so this returns null for them.</summary>
    public GateToast? StateChange(Transitions.Change change, bool wanted)
    {
        if (change.IsProblem)
        {
            if (!wanted) return null;
            if (_flapping) { Suppress($"flapping, drop {_flaps} within {Duration(FlapCooldown)}", $"{change.Title}: {change.Text}"); return null; }
            if (_cause is not null && _announced && _announcedCause == change.To) { Suppress("already announced", $"{change.Title}: {change.Text}"); return null; }
            if (_cause is not null) { _announced = true; _announcedCause = change.To; }
            return new GateToast(change.Title, change.Text, true, "state");
        }
        if (_recovery is not null || _lastOutageEnd is not null && CauseOf(change.From) is not null) return null;   // Flush says it, with the duration
        return wanted ? new GateToast(change.Title, change.Text, false, "state") : null;
    }

    /// <summary>A stuck connection the intent watcher reported, with its advice. Decided at the next <see cref="Flush"/>.</summary>
    public void Stuck(StuckTarget target, Advisory advisory, DateTimeOffset at) => _held.Add((target, advisory, at));

    /// <summary>Decides what to show now. <see cref="GateResult.NeedsCheck"/>: an internet target waits for a fresh state check.</summary>
    public GateResult Flush(DateTimeOffset at)
    {
        var toasts = new List<GateToast>();
        var panel = new List<Advisory>();
        if (_recovery is { } r) { toasts.Add(r); _recovery = null; }

        var ready = new List<(StuckTarget Target, Advisory Advisory)>();
        var needsCheck = false;
        foreach (var h in _held.ToList())
        {
            var fresh = _stateAt > h.At;
            if (h.Target.Internet && !fresh && at - h.At < MaxHold) { needsCheck = true; continue; }   // a program can fail before the check notices
            _held.Remove(h);
            if (_cause is { } c && Explains(c, h.Target))
            {
                _heldBack++;
                if (!_waiting.Contains(h.Target.Process)) _waiting.Add(h.Target.Process);
                Suppress(CauseText(c), $"{h.Advisory.Title} — {h.Advisory.Text}");
            }
            else ready.Add((h.Target, h.Advisory));
        }

        if (_cause is { } cause && _heldBack > 0 && !_announced)
        {
            if (_flapping) Suppress($"flapping, drop {_flaps} within {Duration(FlapCooldown)}", $"{CauseTitle(cause)}: {CauseText(cause)}");
            else
            {
                _announced = true; _announcedCause = cause;
                var who = _waiting.Count <= GroupLines ? string.Join(", ", _waiting) : $"{string.Join(", ", _waiting.Take(GroupLines))} and {_waiting.Count - GroupLines} more";
                toasts.Add(new GateToast(CauseTitle(cause), $"{char.ToUpperInvariant(CauseText(cause)[0])}{CauseText(cause)[1..]}. {who} cannot connect; NetPaw holds back per-program alerts until it is back.", true, "cause"));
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
        return new GateResult(toasts, panel, needsCheck);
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
