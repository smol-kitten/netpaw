using System.Diagnostics;
using System.Net.NetworkInformation;
using NetPaw.Adapters;
using NetPaw.Connectivity;
using NetPaw.Hotkeys;
using NetPaw.Ipc;
using NetPaw.Model;
using NetPaw.Net;
using NetPaw.Planning;
using NetPaw.Reach;
using NetPaw.Scan;

namespace NetPaw.Tray;

/// <summary>Owns the tray icon, menu, hotkeys, the quick panel and the "apply" pipeline with notifications.</summary>
sealed class TrayApp : ApplicationContext
{
    readonly NetPawService _svc;
    // From v0.14 the tray is asInvoker and cannot run netsh itself: every change goes through this one seam,
    // which sends typed intents to the service when it is running, applies in-process when elevated (portable
    // zip), and otherwise refuses. Re-probed before each change and every 60 s.
    readonly ChangeChannel _channel;
    readonly System.Windows.Forms.Timer _channelTimer = new() { Interval = 60_000 };
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu;
    readonly HotkeyManager _hotkeys = new();
    readonly System.Windows.Forms.Timer _refresh = new() { Interval = 15_000 };
    QuickPanel? _panel;
    ProfileEditorForm? _editor;
    InfoToast? _toast;
    HelpForm? _help;
    public IProbe Probe { get; } = new NetworkProbe();
    readonly ConnectivityChecker _checker;
    readonly System.Windows.Forms.Timer _checkTimer = new();
    // Intent watcher: every 2 s read the SYN_SENT rows (one IP Helper call), report what nobody answers.
    readonly System.Windows.Forms.Timer _intentTimer = new() { Interval = 2000 };
    readonly IntentWatcher _intent = new(Environment.ProcessId, pid => { try { return Process.GetProcessById(pid).ProcessName; } catch (Exception) { return null; } });
    readonly ITcpTable _tcpTable = OperatingSystem.IsWindows() ? new IpHelperTcpTable() : new NullTcpTable();
    readonly List<(Advisory Advisory, DateTimeOffset At)> _intentAdvisories = [];
    readonly ToastGate _gate = new();   // the connection state gates the intent and outage balloons (operator report 2026-12-17)
    DateTimeOffset _gateCheckAsked;
    /// <summary>The gate's clock: monotonic (a wall-clock jump must not end a hold or stretch an outage).</summary>
    static DateTimeOffset Mono() => DateTimeOffset.UnixEpoch.AddMilliseconds(Environment.TickCount64);
    bool _intentSampling;
    int _tcpFails; DateTimeOffset _tcpFailLogged;
    /// <summary>Advice rows from the intent watcher (kept 10 min), rendered after the adapter advice.</summary>
    public IReadOnlyList<Advisory> IntentAdvisories => _intentAdvisories.Select(x => x.Advisory).ToList();
    Snapshot? _snapshot, _previous, _announced;
    readonly RenewScheduler _renew = new();
    IReadOnlyList<Advisory> _advisories = [];
    IReadOnlyList<VpnInfo> _vpns = [];
    readonly Dictionary<string, IReadOnlyList<Discovery.SwitchNeighbor>> _switches = new(StringComparer.OrdinalIgnoreCase);
    bool _discovering;
    public IReadOnlyList<Discovery.SwitchNeighbor> SwitchNeighbors(string adapter) => _switches.TryGetValue(adapter, out var l) ? l : [];
    public void SetSwitchNeighbors(string adapter, IReadOnlyList<Discovery.SwitchNeighbor> list) { _switches[adapter] = list; _switchSeen[adapter] = DateTime.UtcNow; _toast?.Render(_snapshot); }
    readonly Dictionary<string, DateTime> _switchSeen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Switch neighbour usable as a fingerprint signal: seen on this adapter within the last 24 h (older captures may predate a re-patch).</summary>
    Discovery.SwitchNeighbor? RecentSwitch(string adapter) =>
        _switchSeen.TryGetValue(adapter, out var t) && DateTime.UtcNow - t < TimeSpan.FromHours(24) ? SwitchNeighbors(adapter).FirstOrDefault() : null;
    readonly Arp.WindowsArpProvider _arp = new();
    bool _autoSwitchArmed = true, _autoSwitching;
    Profile? _autoSwitchUndo;
    public IReadOnlyList<VpnInfo> Vpns => _vpns;
    IReadOnlyList<string> _loggedAdvisories = [];
    DateTime? _advisoriesSince;
    IncidentLog? _incidents;
    NetState? _pendingState; DateTime _pendingSince;
    readonly System.Windows.Forms.Timer _confirm = new() { Interval = 3000 };
    // G4: the countdown of the commit-confirm window the service holds; the service's Status is the source of truth (re-read every
    // 5 ticks and whenever the channel is re-probed), the local deadline only paints the seconds in between.
    readonly System.Windows.Forms.Timer _countdown = new() { Interval = 1000 };
    (string Adapter, string Title, DateTime Deadline)? _pendingConfirm;
    int _countdownTicks;
    bool _checking;
    bool _busy;
    bool _menuOpen;
    readonly Queue<(string Title, string Text, ToolTipIcon Icon)> _deferred = new();
    string? _lastStatus;
    IReadOnlyList<AdapterInfo> _adapters = [];

    public NetPawService Service => _svc;
    public Snapshot? LastSnapshot => _snapshot;
    public IReadOnlyList<Advisory> Advisories => _advisories;
    /// <summary>Set when the process is running as a different Windows account than the interactive session user (NetPaw.UserContextGuard).</summary>
    public string? CurrentUserMismatch { get; }
    /// <summary>The per-user "start with Windows" scheduled task. Guarded: never written when <see cref="CurrentUserMismatch"/> is set.</summary>
    public NetPaw.Autorun Autorun { get; }
    /// <summary>Snapshots of the other host-facing adapters (gateway ping only) and their findings; the work adapter stays the target of repairs and renews.</summary>
    public IReadOnlyList<Snapshot> Secondaries { get; private set; } = [];
    public IReadOnlyList<Advisory> SecondaryAdvisories { get; private set; } = [];
    public string RenewInfo => _svc.Settings.Repair.AutoRenew
        ? $"Renew lease now  (auto-renew {_renew.Attempts}/{_svc.Settings.Repair.AutoRenewMaxAttempts} this incident)"
        : "Renew lease now  (ipconfig /renew)";
    /// <summary>(text, kind) kind: "busy" | "ok" | "warn" | "error". The quick panel shows it inline instead of a balloon.</summary>
    public event Action<string, string>? Status;
    bool PanelShowing => _panel is { Visible: true };
    public AdapterInfo? Work => _svc.WorkAdapter(_adapters);

    public TrayApp(NetPawService svc, bool showPanelAtStart, string? currentUserMismatch = null)
    {
        _svc = svc;
        CurrentUserMismatch = currentUserMismatch;
        _channel = new ChangeChannel(DetectMode);
        _channelTimer.Tick += (_, _) => { var before = _channel.Mode; if (_channel.Refresh() != before) OnChannelModeChanged(before); };
        _channelTimer.Start();
        Autorun = new NetPaw.Autorun(new NetPaw.RegistryAutorunStore(), RunSchTasks);
        // Registry + schtasks(for migration) can block; never run them on the constructor / UI thread.
        _ = Task.Run(MigrateAndRepairAutorun);
        _checker = new ConnectivityChecker(Probe) { WlanReader = n => Wlan.Read(_svc.Runner, n), Dot1xReader = n => Dot1x.Read(_svc.Runner, n) };
        _menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Theme.Base, ShowImageMargin = true, ShowCheckMargin = false };
        // WinForms cancels Opening for a menu without items, and the first one is empty until BuildMenu ran: without the reset the first
        // right-click shows nothing, Closed never comes, and every balloon waits for a menu that is not open.
        _menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; _menuOpen = true; };
        _menu.Closed += (_, _) => { _menuOpen = false; FlushDeferred(); };
        _tray = new NotifyIcon { Icon = Icons.Paw(Theme.Down), Text = "NetPaw", Visible = true, ContextMenuStrip = _menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { if (_svc.Settings.TrayClick == "main") ShowMain(); else TogglePanel(); } };
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
        _tray.BalloonTipClicked += (_, _) => { if (_balloonAction is { } act) { _balloonAction = null; act(); } else OpenLog(); };
        _refresh.Tick += (_, _) => RefreshState();
        _refresh.Start();
        _countdown.Tick += (_, _) => CountdownTick();
        _channelTimer.Tick += (_, _) => SyncPendingConfirm();   // a window armed by the CLI or by policy shows up here
        _hotkeys.ShowRequested += () => ShowPanel();
        RegisterHotkeys();
        RefreshState();
        _checkTimer.Tick += (_, _) => { Watchdog(); _ = RunCheck(); };
        _intentTimer.Tick += (_, _) => _ = Guarded("intent", IntentSample);
        _gate.Log = line => _svc.Store.Log(line);   // suppressed balloons stay readable in the log
        _confirm.Tick += (_, _) => { _confirm.Stop(); _ = RunCheck(); };
        ConfigureChecks();
        // Instant reaction to cable pulls / address changes, on top of the periodic probe.
        NetworkChange.NetworkAvailabilityChanged += (_, _) => OnNetworkEvent();
        NetworkChange.NetworkAddressChanged += (_, _) => OnNetworkEvent();
        _ = RunCheck();
        AskUpdateOptIn();
        _ = Guarded("update-check", () => CheckForUpdates());
        var leftovers = _svc.TempAddresses;
        if (leftovers.Count > 0)
            Notify("Temporary addresses from a previous session", $"{leftovers.Count} address{(leftovers.Count == 1 ? "" : "es")} NetPaw added earlier {(leftovers.Count == 1 ? "is" : "are")} still tracked ({string.Join(", ", leftovers.Select(t => t.Address.ToString()))}). Remove them from the panel or tray menu if you are done.", ToolTipIcon.Warning, force: true);
#if TELEMETRY
        // Only the telemetry build carries this text (and the hub hostname); the default binary has no telemetry strings at all.
        if (!_svc.Settings.TelemetryNoticeShown)
        {
            _svc.Settings.TelemetryNoticeShown = true; _svc.SaveSettings();
            Notify("Telemetry build", $"This build sends crash reports and anonymous usage counts to {TelemetryHost.EndpointHost} (no addresses, no names). Settings → Telemetry turns it off.", ToolTipIcon.Info, force: true);
        }
#endif
        if (showPanelAtStart) { var once = new System.Windows.Forms.Timer { Interval = 200 }; once.Tick += (_, _) => { once.Dispose(); ShowPanel(); }; once.Start(); }
    }

    // ---- connectivity ----------------------------------------------------------------------

    public void ConfigureChecks()
    {
        var c = _svc.Settings.Checks;
        _checkTimer.Stop(); _currentInterval = 0;
        if (c.Enabled) { _checkTimer.Interval = Math.Clamp(c.IntervalSeconds, 5, 3600) * 1000; _checkTimer.Start(); }
        _intentTimer.Stop();
        if (_svc.Settings.Repair.IntentWatch && _svc.Allowed(Capability.IntentWatch)) _intentTimer.Start();
        else { _intentAdvisories.Clear(); }
    }

    /// <summary>One watcher sample: table → stuck endpoints → classification + reach recommendation → advice, balloon, incident.</summary>
    async Task IntentSample()
    {
        if (_intentSampling || _busy) return;
        _intentSampling = true;
        try
        {
            var now = DateTimeOffset.Now;
            _intentAdvisories.RemoveAll(x => now - x.At >= IntentWatcher.Cooldown);
            var (rows, established) = await Task.Run(_tcpTable.Rows);
            _gate.Established(established, Mono());                                   // a new internet connection ends an inferred outage
            var rp = _svc.Settings.Repair; _intent.MinSamples = rp.IntentMinSamples; _intent.IgnoreTargets = rp.IntentIgnoreTargets; _intent.IgnoreProcesses = rp.IntentIgnoreProcesses;
            if (rows is null)
            {
                // Log the first failure of a run, then at most once a minute with the count.
                if (_tcpFails++ == 0 || now - _tcpFailLogged >= TimeSpan.FromMinutes(1))
                {
                    _tcpFailLogged = now;
                    _svc.Store.Verbose("intent", $"sample at {now:HH:mm:ss.fff}: TCP table read failed, sample skipped ({_tcpFails} in this run)");
                }
                return;
            }
            if (_tcpFails > 0) { _svc.Store.Verbose("intent", $"TCP table read works again after {_tcpFails} failed sample(s)"); _tcpFails = 0; }
            var stuck = _intent.Sample(rows, now);
            if (rows.Count > 0) _svc.Store.Verbose("intent", $"sample at {now:HH:mm:ss.fff}: {rows.Count} syn_sent [{string.Join(" ", rows.Select(r => $"{r.Remote}:{r.Port}/{r.LocalPort}#{r.Pid}"))}] stuck={stuck.Count}");
            if (stuck.Count == 0) return;
            var work = Work;
            if (work is null || !work.HasRealAddress) return;                      // no address: the adapter advice already says why nothing works
            var arp = await Task.Run(() => { try { return _arp.ReadCache(); } catch (Exception) { return (IReadOnlyList<Arp.ArpEntry>)[]; } });
            foreach (var (endpoint, since) in stuck)
            {
                var t = _intent.Describe(endpoint, since, work, arp, _svc.Profiles, _svc.Presets, _svc.Settings.ReachDefaultPrefix);
                var adv = Advisor.FromStuck(t, now);
                _svc.Store.Verbose("intent", $"{adv.Title}: {adv.Text}");
                _gate.Stuck(t, adv, Mono());                                          // shown, grouped, held or suppressed by ApplyGate
                if (_svc.Settings.Repair.IncidentLog) (_incidents ??= new IncidentLog(_svc.Store.IncidentsFile)).Append(new Incident(now, work.Name, "intent", "", t.Kind.ToString(), $"{adv.Title} — {adv.Text}", []));
                TelemetryHost.Event("intent", t.Kind.ToString(), t.Decision.Kind.ToString());
            }
        }
        finally { _intentSampling = false; ApplyGate(); }
    }

    /// <summary>Shows what the gate lets through: the cause and recovery balloons, one (grouped) intent balloon; held
    /// internet targets ask for a fresh state check (checks on only; RunCheck coalesces; at most one ask per ToastGate.CheckAskGap).</summary>
    void ApplyGate()
    {
        var now = DateTimeOffset.Now; var mono = Mono();
        var g = _gate.Flush(mono);
        if (g.InferenceEnded) _intentAdvisories.RemoveAll(x => x.Advisory.Title == ToastGate.MayBeDown);
        foreach (var a in g.ForPanel) _intentAdvisories.Add((a, now));
        foreach (var t in g.Toasts) Notify(t.Title, t.Text, t.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info, force: true);
        if (g.NeedsCheck && mono - _gateCheckAsked >= ToastGate.CheckAskGap) { _gateCheckAsked = mono; _ = RunCheck(); }
        if (g.ForPanel.Count > 0 || g.Toasts.Count > 0) _toast?.Render(_snapshot);
    }

    // ---- loop health: adaptive cadence, watchdog, guarded background work ------------------------
    readonly DateTimeOffset _started = DateTimeOffset.Now;
    DateTimeOffset _tickStarted, _lastChange = DateTimeOffset.Now;
    CancellationTokenSource? _tickCts;
    int _currentInterval; long _tick;
    NetState _lastState = NetState.Unknown; List<string> _lastAdviceTitles = [];
    /// <summary>Seconds the loop currently waits between rounds (grows on a stable network); the card uses it to call a snapshot stale.</summary>
    public int CurrentInterval => _currentInterval > 0 ? _currentInterval : Math.Clamp(_svc.Settings.Checks.IntervalSeconds, 5, 3600);

    /// <summary>A round that outlives twice the interval is stuck (a probe ignoring its timeout, a hung netsh): cancel it, log it, let the next one run.</summary>
    void Watchdog()
    {
        if (!_checking || _tickCts is null) return;
        var age = DateTimeOffset.Now - _tickStarted;
        if (age <= Cadence.Deadline(CurrentInterval)) return;
        _svc.Store.Log($"check: watchdog cancelled a round after {(int)age.TotalSeconds} s");
        TelemetryHost.Event("check", "watchdog", null, age.TotalSeconds);
        try { _tickCts.Cancel(); } catch (ObjectDisposedException) { }
        _checking = false; _currentInterval = 0;
        _checkTimer.Interval = Math.Clamp(_svc.Settings.Checks.IntervalSeconds, 5, 3600) * 1000;
    }

    /// <summary>Every background task goes through here: failures are logged with the operation name and reported with context; nothing reaches the UI loop.</summary>
    Task Guarded(string op, Func<Task> work) => Diagnostics.Guard.Run(op, work, _svc.Store.Log, Report);
    void Report(Exception ex, string op) => TelemetryHost.Error(ex, op, Diagnostics.Guard.Context(op, _snapshot?.State.ToString(), _snapshot?.Adapter?.Name,
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0", DateTimeOffset.Now - _started, _svc.Store.Recent));

    /// <summary>After a round: remember what changed and pick the next wait.</summary>
    void Schedule(Snapshot snap)
    {
        var titles = _advisories.Select(a => a.Title).ToList();
        var changed = snap.State != _lastState || !titles.SequenceEqual(_lastAdviceTitles);
        if (changed) _lastChange = DateTimeOffset.Now;
        _lastState = snap.State; _lastAdviceTitles = titles;
        if (!_svc.Settings.Checks.Enabled) return;
        _currentInterval = Cadence.Next(Snapshot.IsProblem(snap.State), changed, _lastChange, DateTimeOffset.Now, _currentInterval, _svc.Settings.Checks);
        if (_checkTimer.Interval != _currentInterval * 1000) { _checkTimer.Interval = _currentInterval * 1000; _svc.Store.Verbose("check", $"next round in {_currentInterval} s"); }
    }

    /// <summary>NetworkChange fires on a worker thread, in bursts; hop to the UI thread and let RunCheck coalesce.</summary>
    void OnNetworkEvent()
    {
        if (!_hotkeys.IsHandleCreated) return;
        try { _hotkeys.BeginInvoke(() => _ = RunCheck()); } catch (InvalidOperationException) { }
    }

    /// <summary>One probe round on a worker thread; updates icon and toast, and (monitor mode) notifies on transitions.</summary>
    public Task RunCheck() => Guarded("check", RunCheckCore);

    async Task RunCheckCore()
    {
        if (_checking) return;
        _checking = true; _tickStarted = DateTimeOffset.Now;
        _tickCts?.Dispose(); _tickCts = new CancellationTokenSource(); var ct = _tickCts.Token;
        try
        {
            try { _adapters = _svc.GetAdapters(); } catch (Exception ex) { _svc.Store.Log("adapters: " + ex.Message); }
            var work = Work;
            // netsh readers (routes, Wi-Fi, 802.1X) cost a process each: only on link-up, an address change, or every 5th round.
            _tick++;
            var addressesChanged = work is not null && (_previous?.Adapter?.Name != work.Name || !(_previous?.Adapter?.Addresses.Select(x => x.ToString()).SequenceEqual(work.Addresses.Select(x => x.ToString())) ?? false));
            var linkChanged = work is not null && _previous?.Adapter?.Up != work.Up;
            var readersDue = linkChanged || addressesChanged || _tick % 5 == 1;
            var snap = await Task.Run(() => _checker.Check(work, _svc.Settings.Checks, ct, readersDue), ct);
            if (!readersDue && _previous is not null && _previous.Adapter?.Name == snap.Adapter?.Name) snap = snap with { Wlan = _previous.Wlan, Dot1x = _previous.Dot1x, Routes = _previous.Routes };
            if (snap.Adapter is not null && _pathMtu.TryGetValue(snap.Adapter.Name, out var knownMtu)) snap = snap with { PathMtu = knownMtu };
            if (readersDue && snap.Link && snap.HasAddress && OperatingSystem.IsWindows()) { try { snap = snap with { Routes = await Task.Run(() => RouteTable.ReadAll(_svc.Runner), ct) }; } catch (Exception ex) { _svc.Store.Log("routes", ex.Message); } }
            _svc.Store.Verbose("check", $"round {_tick} on {snap.Adapter?.Name ?? "-"}: {snap.State}{(readersDue ? " (readers)" : "")}");
            _previous = _snapshot; _snapshot = snap;
            _gate.Observe(snap.State, Mono(), _svc.Settings.Checks.Enabled);
            ApplyGate();                                  // a recovery balloon, held targets this fresh check decides
            _advisories = _svc.Settings.Repair.DhcpAdvisory ? Advisor.Analyze(snap, _adapters) : [];
            var secondaries = AdapterSelector.Secondaries(_adapters, work);
            Secondaries = secondaries.Count == 0 ? [] : await Task.Run(() => _checker.CheckSecondaries(secondaries, _svc.Settings.Checks, ct), ct);
            // Secondary findings are shown, never auto-repaired: the renew scheduler and the incident log stay on the work adapter.
            SecondaryAdvisories = _svc.Settings.Repair.DhcpAdvisory ? Secondaries.SelectMany(x => Advisor.Analyze(x, null)).Where(x => x.Severity != AdvisorySeverity.Info).ToList() : [];
            // Auto-switch: one decision per link-up (armed again when the link drops), never while busy.
            var linkUp = snap.Link && snap.Adapter is not null && (_previous is null || !_previous.Link || _previous.Adapter?.Name != snap.Adapter.Name);
            if (!snap.Link) { _autoSwitchArmed = true; if (snap.Adapter is not null) _switches.Remove(snap.Adapter.Name); }
            if (linkUp && _svc.Settings.Repair.DiscoverSwitchOnLinkUp && !_discovering && Discovery.PktmonCapture.Available && _svc.Allowed(Capability.Capture) && snap.Adapter is not null)
                _ = Guarded("switch-discovery", () => DiscoverSwitch(snap.Adapter.Name));
            if (linkUp && _autoSwitchArmed && !_busy && !_autoSwitching && _svc.Allowed(Capability.AutoSwitch) && _svc.Profiles.Any(p => p.AutoSwitch && p.Fingerprint is not null))
            {
                _autoSwitchArmed = false;
                _ = Guarded("auto-switch", () => AutoSwitch(snap.Adapter!));
            }
            var vpns = VpnDetector.Detect(_adapters);
            foreach (var msg in VpnDetector.Changes(_vpns, vpns))
            {
                _svc.Store.Log("vpn", msg);
                if (_svc.Settings.Repair.VpnNotifications && _previous is not null) Notify("VPN", msg, ToolTipIcon.Info, force: true);
                if (_svc.Settings.Repair.IncidentLog) (_incidents ??= new IncidentLog(_svc.Store.IncidentsFile)).Append(new Incident(DateTimeOffset.Now, msg.Contains('\'') ? msg.Split('\'')[1] : "vpn", "vpn", "", "", msg, []));
            }
            _vpns = vpns;
            RefreshState();
            if (_svc.Settings.Repair.IncidentLog)
            {
                // Findings are logged once they held for 10 s (DHCP negotiation is not an "invalid config"); clearing is logged at once.
                var titles = _advisories.Select(a => a.Title).ToList();
                if (titles.SequenceEqual(_loggedAdvisories)) _advisoriesSince = null;
                else
                {
                    _advisoriesSince ??= DateTime.UtcNow;
                    if (titles.Count == 0 || DateTime.UtcNow - _advisoriesSince >= TimeSpan.FromSeconds(10))
                    {
                        _incidents ??= new IncidentLog(_svc.Store.IncidentsFile);
                        if (IncidentLog.FromChange(snap, null, _advisories, _loggedAdvisories) is { } cfg) { _incidents.Append(cfg); TelemetryHost.Export(_svc, cfg.Kind == "config" ? "warn" : "info", cfg.Text, new() { ["adapter"] = cfg.Adapter, ["kind"] = cfg.Kind, ["state"] = cfg.To, ["findings"] = string.Join("; ", cfg.Advisories) }, isIncident: true); }
                        _loggedAdvisories = titles; _advisoriesSince = null;
                    }
                    else { _confirm.Stop(); _confirm.Interval = 10_100; _confirm.Start(); }
                }
            }
            _toast?.Render(snap);
            // Optional self-repair: a bounded ipconfig /renew when an advisory says a fresh lease could help.
            if (!_busy && _renew.ShouldRenew(_svc.Settings.Repair, _advisories, DateTimeOffset.Now) && work is { Dhcp: true })
                Renew(manual: false);
            // Announce against the last *announced* state, and only once the new state has held for its
            // grace period — a reconnect passes through "no address" while DHCP negotiates, which is noise.
            var change = Transitions.Detect(_announced, snap);
            if (change is null) { _pendingState = null; _announced ??= snap; }
            else
            {
                var grace = snap.State == NetState.NoAddress ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3);
                if (_pendingState != snap.State) { _pendingState = snap.State; _pendingSince = DateTime.UtcNow; }
                var held = DateTime.UtcNow - _pendingSince;
                if (held < grace) { _confirm.Stop(); _confirm.Interval = (int)(grace - held).TotalMilliseconds + 100; _confirm.Start(); }
                else
                {
                    _announced = snap; _pendingState = null;
                    if (_svc.Settings.Repair.IncidentLog) (_incidents ??= new IncidentLog(_svc.Store.IncidentsFile)).Append(IncidentLog.FromChange(snap, change, _advisories, [])!);
                    // Link-down/up is always announced (it needs no probes); the finer states only in monitor mode.
                    var linkEvent = change.To == NetState.LinkDown || change.From == NetState.LinkDown;
                    if (_svc.Settings.Checks.MonitorMode || linkEvent)
                    {
                        _svc.Store.Log($"monitor: {change.From} -> {change.To}: {change.Text}");
                        TelemetryHost.Event("monitor", change.To.ToString(), change.From.ToString());
                        TelemetryHost.Export(_svc, change.IsProblem ? "warn" : "info", change.Title + ": " + change.Text, new() { ["adapter"] = snap.Adapter?.Name, ["from"] = change.From.ToString(), ["to"] = change.To.ToString(), ["kind"] = change.IsProblem ? "problem" : "recovery" }, isIncident: true);
                    }
                    // The gate decides the balloon: flapping lines stay quiet, a recovery comes with the outage's duration.
                    if (_gate.StateChange(change, Mono(), _svc.Settings.Checks.MonitorMode || linkEvent) is { } st)
                        Notify(st.Title, st.Text, st.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info, force: true);
                }
            }
            // Path MTU once per link-up (checks on): ~10 DF pings, then the advisor sees it on every later tick.
            if (linkUp && snap.ChecksEnabled && snap.HasAddress && snap.InternetOk && snap.Internet.FirstOrDefault(p => p.Ok) is { } via && !_pathMtu.ContainsKey(snap.Adapter!.Name))
            {
                var name = snap.Adapter.Name;
                var m = await Task.Run(() => Mtu.Discover(Probe, via.Target, ct: ct), ct);
                if (m is not null && _snapshot?.Adapter?.Name == name)
                {
                    _pathMtu[name] = m; _svc.Store.Log($"path mtu on {name}: {m.Mtu} via {m.Host} ({m.Probes} probes)");
                    _snapshot = snap = snap with { PathMtu = m };
                    _advisories = _svc.Settings.Repair.DhcpAdvisory ? Advisor.Analyze(snap, _adapters) : [];
                    _toast?.Render(snap); RefreshState();
                }
            }
            if (!snap.Link && snap.Adapter is not null) _pathMtu.Remove(snap.Adapter.Name);
            var card = _svc.Settings.CardSettings();
            if (card.AutoPin != Visibility.Never && !_menuOpen)
            {
                var pin = card.ShouldPin(Snapshot.IsProblem(snap.State));
                if (pin || _toast is { Visible: true }) { _toast ??= new InfoToast(this); _toast.AutoPin(pin); }
            }
        }
        finally { _checking = false; if (_snapshot is { } done && !ct.IsCancellationRequested) Schedule(done); }
    }

    /// <summary>ipconfig /renew on the work adapter; automatic runs count against the per-incident limit.</summary>
    public void Renew(bool manual)
    {
        var w = Work; if (w is null || !w.Dhcp) return;
        var plan = Advisor.PlanRenew(w);
        if (!manual) { _renew.Mark(DateTimeOffset.Now); _svc.Store.Log($"auto-renew attempt {_renew.Attempts}/{_svc.Settings.Repair.AutoRenewMaxAttempts} on {w.Name}: {string.Join("; ", _advisories.Where(a => a.CanRenew).Select(a => a.Title))}"); }
        TelemetryHost.Event("repair", manual ? "renew-manual" : "renew-auto", _advisories.FirstOrDefault(a => a.CanRenew)?.Title);
        RunInBackground($"Renewing DHCP lease on {w.Name}", () => _channel.Run(ServiceChange.Renew(w), plan, () => _svc.Apply(plan)), $"Renewed lease on {w.Name}");
        // Re-probe once the lease had time to land.
        var later = new System.Windows.Forms.Timer { Interval = 8000 }; later.Tick += (_, _) => { later.Dispose(); _ = RunCheck(); }; later.Start();
    }

    public void ShowScan()
    {
        var w = Work; if (w is null) { Notify("No adapter", "Pick a work adapter first.", ToolTipIcon.Warning); return; }
        if (!_svc.Allowed(Capability.Scan)) { Denied(Capability.Scan); return; }
        if (!Elevated) { Notify("Scan needs administrator rights", NeedsElevation("The scan"), ToolTipIcon.Info, force: true); Status?.Invoke(NeedsElevation("The scan"), "warn"); return; }
        if (_busy) { Notify("Busy", "Another change is still running.", ToolTipIcon.Warning); return; }
        using var f = new ScanForm(this, w);
        f.ShowDialog();
        RefreshState(); _ = RunCheck();
    }

    AutoSwitcher MakeSwitcher(AdapterInfo live)
    {
        var (add, remove) = _svc.Borrower(live);
        return new AutoSwitcher(_arp, add, remove)
        {
            Switch = RecentSwitch,
            Wlan = (a, ct) => Task.Run(() => Wlan.Read(_svc.Runner, a.Name), ct),
        };
    }

    async Task AutoSwitch(AdapterInfo adapter)
    {
        _autoSwitching = true;
        try
        {
            // Give DHCP a moment; a lease makes identification a single ARP.
            await Task.Delay(4000);
            if (_busy) { _svc.Store.Log("auto-switch", "skipped: a manual change is running"); return; }
            var live = _svc.GetAdapters().FirstOrDefault(a => a.Name == adapter.Name); if (live is null || !live.Up) return;
            _busy = true; RefreshState(); // deciding may borrow addresses: hold the gate so a click cannot interleave
            AutoSwitcher.Decision d;
            try { d = await MakeSwitcher(live).Decide(live, _svc.Profiles, _svc.Settings.AutoSwitchDeclinedIds); }
            finally { _busy = false; RefreshState(); }
            _svc.Store.Log($"auto-switch on {live.Name}: {d.Reason}");
            if (d.Profile is null) return;
            var p = d.Profile;
            if (!_svc.AutoSwitchConfirmed(p))
            {
                var ok = MessageBox.Show($"NetPaw recognised this network ({d.Observed}) as profile '{p.Name}'.\n\nApply it automatically now and every time this network is detected on {live.Name}?\n\n(You can turn auto-switch off per profile in the editor.)",
                    "NetPaw — auto-switch", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                if (!ok) { _svc.DeclineAutoSwitch(p); Notify("Auto-switch off", $"'{p.Name}' will not switch automatically on this machine.", ToolTipIcon.Info); return; }
                _svc.ConfirmAutoSwitch(p);
            }
            _autoSwitchUndo = _svc.Snapshot("before auto-switch", live);
            if (_svc.Settings.Repair.IncidentLog) (_incidents ??= new IncidentLog(_svc.Store.IncidentsFile)).Append(new Incident(DateTimeOffset.Now, live.Name, "auto-switch", "", p.Name, d.Reason, []));
            TelemetryHost.Event("apply", "auto-switch", p.Dhcp ? "dhcp" : "static");
            ApplyProfileVerified(p, live);
            Status?.Invoke($"Auto-switched to '{p.Name}' ({d.Reason}). Undo: tray menu.", "ok");
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { _svc.Store.Log("auto-switch failed: " + ex.Message); }
        finally { _autoSwitching = false; }
    }

    async Task DiscoverSwitch(string adapter)
    {
        _discovering = true;
        try
        {
            var mac = _adapters.FirstOrDefault(a => a.Name == adapter)?.Mac;
            var (found, err) = await Discovery.SwitchListen.Run(adapter, mac, Math.Clamp(_svc.Settings.Repair.DiscoverSeconds, 10, 120), Elevated, null, _svc.Store.Log);
            if (err is not null) { _svc.Store.Log("switch", err); return; }
            SetSwitchNeighbors(adapter, found);
            if (found.Count > 0)
            {
                Status?.Invoke($"Connected to {found[0].Headline}", "ok");
                if (_svc.Settings.Repair.IncidentLog) (_incidents ??= new IncidentLog(_svc.Store.IncidentsFile)).Append(new Incident(DateTimeOffset.Now, adapter, "switch", "", found[0].Protocol, found[0].Headline, []));
            }
        }
        finally { _discovering = false; }
    }

    /// <summary>First start: one explicit yes/no for the daily update check. Nothing leaves the machine before the answer; policy-denied installs are never asked.</summary>
    void AskUpdateOptIn()
    {
        var s = _svc.Settings;
        if (s.UpdateCheckAsked) return;
        if (!_svc.Allowed(Capability.UpdateCheck)) { s.UpdateCheckAsked = true; s.UpdateCheck = false; _svc.SaveSettings(); return; }
        using var f = new Form
        {
            Text = "NetPaw — updates", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true, ClientSize = new Size(460, 150), TopMost = true,
        };
        var text = new Label
        {
            Text = "May NetPaw ask GitHub once a day whether a newer release exists?\n\nOne request to api.github.com (version number only, nothing about you or your networks). " +
                   "A newer release shows one balloon; nothing is ever downloaded or installed. Change it any time in Settings → Updates.",
            Location = new Point(16, 14), Size = new Size(428, 86), Font = Theme.Base,
        };
        var yes = new Button { Text = "Yes, check daily", DialogResult = DialogResult.Yes, Location = new Point(216, 108), Size = new Size(130, 30) };
        var no = new Button { Text = "No", DialogResult = DialogResult.No, Location = new Point(354, 108), Size = new Size(90, 30) };
        f.Controls.Add(text); f.Controls.Add(yes); f.Controls.Add(no); f.AcceptButton = yes; f.CancelButton = no;
        Theme.Apply(f); Theme.Primary(yes);
        f.Shown += (_, _) => Native.ForceForeground(f.Handle);
        var answer = f.ShowDialog();
        s.UpdateCheck = answer == DialogResult.Yes; s.UpdateCheckAsked = true; _svc.SaveSettings();
        TelemetryHost.Event("updates", s.UpdateCheck ? "opt-in" : "opt-out");
    }

    readonly Dictionary<string, MtuResult> _pathMtu = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a click on the current balloon does (default: open the log). Set right before Notify.</summary>
    Action? _balloonAction;
    static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly HttpClient UpdateDownload = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>
    /// Daily, opt-in, policy-gated: one balloon per newer release. The installer is downloaded and verified first
    /// (SIGNATURES.md hash + Authenticode to the pinned root, <see cref="Updates.UpdateTrust"/>); only a verified
    /// file is offered for install, and it is verified again right before msiexec starts. Anything else says
    /// "NOT verified" and the click opens the release page — an unverified file is never launched.
    /// </summary>
    public async Task CheckForUpdates(bool manual = false)
    {
        try
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
            var checker = new Updates.UpdateChecker(async (url, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd($"NetPaw/{version}"); req.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var resp = await UpdateHttp.SendAsync(req, ct); resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct);
            }, version, TelemetryHost.IsTelemetryBuild);
            var s = _svc.Settings;
            if (manual) { s.UpdateLastCheck = null; s.UpdateLastVersionSeen = null; }
            var info = await Task.Run(() => checker.Run(s, _svc.Allowed(Capability.UpdateCheck), DateTimeOffset.Now));
            _svc.SaveSettings();
            if (info is null) { if (manual) Notify("NetPaw is up to date", $"Version {version} is the latest release.", ToolTipIcon.Info, force: true); return; }
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetPaw", "updates");
            var got = await Task.Run(() => Updates.UpdateChecker.DownloadAndVerify(info, async (url, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd($"NetPaw/{version}");
                using var resp = await UpdateDownload.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > Updates.UpdateTrust.MaxDownload) throw new IOException("download too large");
                return await resp.Content.ReadAsByteArrayAsync(ct);
            }, dir, Updates.UpdateTrust.PinnedRoots));
            _svc.Store.Log($"update {info.Version}: {(got.Verified ? "verified" : "NOT verified")} — {got.Reason}");
            if (got is { Verified: true, Path: { } msi })
            {
                Notify($"NetPaw {info.Version} is available", (info.Headline is null ? "" : info.Headline + " — ") + "signature verified. Click to install.", ToolTipIcon.Info, force: true, onClick: () => InstallVerifiedUpdate(msi, info));
            }
            else
            {
                Notify($"NetPaw {info.Version} is available but NOT verified", got.Reason + " — not installing it. Click to open the release page.", ToolTipIcon.Warning, force: true, onClick: () => Process.Start(new ProcessStartInfo(info.Url) { UseShellExecute = true }));
            }
        }
        catch (Exception ex) { _svc.Store.Error("update", ex.Message); if (manual) Notify("Update check failed", ex.Message, ToolTipIcon.Warning, force: true); }
    }

    /// <summary>Re-checks the downloaded file (it sat on disk since the balloon) and only then hands it to msiexec.</summary>
    void InstallVerifiedUpdate(string msi, Updates.UpdateInfo info)
    {
        try
        {
            var bytes = File.ReadAllBytes(msi);
            var check = Updates.MsiAuthenticode.Verify(bytes, Updates.UpdateTrust.PinnedRoots, Updates.UpdateTrust.Intermediates);
            if (!check.Ok) { Notify("Update NOT installed", check.Reason, ToolTipIcon.Warning, force: true); _svc.Store.Error("update", $"re-verify failed: {check.Reason}"); return; }
            Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{msi}\"") { UseShellExecute = true });
            TelemetryHost.Event("updates", "install");
        }
        catch (Exception ex) { _svc.Store.Error("update", ex.Message); Notify("Update failed", ex.Message, ToolTipIcon.Warning, force: true); }
    }

    public void UndoAutoSwitch()
    {
        if (_autoSwitchUndo is null) return;
        var p = _autoSwitchUndo; _autoSwitchUndo = null; _autoSwitchArmed = false;
        var adapter = _svc.AdapterFor(p, _adapters);
        Execute(p.Managed ? ServiceChange.Managed(p.Id, adapter) : ServiceChange.Profile(p, adapter),
                _svc.PlanProfile(p, adapter), subtitle: "Undo the last automatic switch.");
    }

    /// <summary>Editor helper: learn the fingerprint of whatever the adapter runs now.</summary>
    public async Task<NetworkFingerprint?> LearnFingerprint(AdapterInfo adapter)
    {
        var live = _svc.GetAdapters().FirstOrDefault(a => a.Name == adapter.Name) ?? adapter;
        return await MakeSwitcher(live).Learn(live);
    }

    /// <summary>The helpdesk zip: ipconfig/route/arp/netsh output + NetPaw's log, incidents and redacted settings. Addresses stay in by design (the help topic says so).</summary>
    public void ExportDiagnostics()
    {
        var now = DateTimeOffset.Now;
        using var dlg = new SaveFileDialog { Title = "Export diagnostics", Filter = "Zip archive|*.zip", FileName = Diagnostics.Bundle.DefaultName(Environment.MachineName, now), InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop) };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        var path = dlg.FileName;
        Status?.Invoke("Collecting diagnostics…", "busy");
        Task.Run(() => Diagnostics.Bundle.Write(path, _svc.Runner, _svc.Store, _svc.GetAdapters(), _svc.Settings, System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0", Environment.MachineName, now))
            .ContinueWith(t =>
            {
                if (t.IsFaulted) { var msg = t.Exception?.GetBaseException().Message ?? "failed"; Status?.Invoke("Diagnostics export failed: " + msg, "error"); Notify("Export failed", msg, ToolTipIcon.Error, force: true); return; }
                _svc.Store.Log($"diagnostics exported to {path} ({t.Result.Count} entries)");
                Status?.Invoke($"Diagnostics saved: {path}", "ok");
                Notify("Diagnostics exported", $"{Path.GetFileName(path)} ({t.Result.Count} files). Click to show it. Addresses are included; credentials are not.", ToolTipIcon.Info, force: true, onClick: () => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }));
                TelemetryHost.Event("diag", "export");
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Wake-on-LAN towards the subnet the MAC was seen on. Nothing to verify — the target answers ARP a few seconds later if it worked.</summary>
    public async Task Wake(string mac, IpAddr? subnet)
    {
        try
        {
            await WakeOnLan.Wake(new UdpWol(), mac, subnet);
            _svc.Store.Log($"wake {mac} via {string.Join(", ", WakeOnLan.Targets(subnet))}");
            Status?.Invoke($"Magic packet sent to {mac}. Re-check the map in a few seconds.", "ok"); Notify("Wake-on-LAN", $"Magic packet sent to {mac} ({string.Join(", ", WakeOnLan.Targets(subnet).Select(t => t.Address))}). Same segment only — routers do not forward it.", ToolTipIcon.Info, force: true);
            TelemetryHost.Event("map", "wake");
        }
        catch (Exception ex) { Status?.Invoke("Wake failed: " + ex.Message, "error"); }
    }

    /// <summary>Route table for the map's Routes tab and the "delete this stale route" action.</summary>
    public IReadOnlyList<RouteEntry> ReadRoutes() { try { return OperatingSystem.IsWindows() ? RouteTable.ReadAll(_svc.Runner) : []; } catch (Exception ex) { _svc.Store.Log("routes: " + ex.Message); return []; } }
    public void DeleteRoute(RouteEntry r, Action? after = null)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Index == r.InterfaceIndex);
        var adapterName = adapter?.Name ?? r.InterfaceName;
        Execute(adapter is null ? ServiceChange.DeleteRoute(r.Prefix, r.Gateway, adapterName) : ServiceChange.DeleteRoute(r.Prefix, r.Gateway, adapter), ApplyPlanner.PlanDeleteRoute(r, adapterName, adapter),
                subtitle: "Removes one route; the adapter's own routes come back with the next apply or renew.", after: after);
    }

    /// <summary>Traceroute window; the probe is the same one the monitor uses.</summary>
    /// <summary>Reachability diagnosis window on the work adapter (or the first adapter with an address).</summary>
    public void ShowDiagnose(string? target = null)
    {
        var a = Work ?? _adapters.FirstOrDefault(x => x.HasRealAddress);
        if (a is null) { Notify("Diagnose", "No adapter with an IPv4 address.", ToolTipIcon.Warning); return; }
        var f = new DiagnoseForm(this, a, target); f.Show(); Native.ForceForeground(f.Handle);
    }

    public void ShowTrace(string host) { var f = new TraceForm(Probe, host); f.Show(); Native.ForceForeground(f.Handle); }

    MainForm? _main;
    /// <summary>The optional main window; created on first use, hidden on close, one instance.</summary>
    public void ShowMain(string? page = null)
    {
        if (_main is null || _main.IsDisposed) _main = new MainForm(this);
        _main.Open(page);
    }

    public void ShowMap() => ShowMap(0);
    /// <param name="tab">0 neighbours, 1 find routers, 2 switch (LLDP/CDP), 3 routes.</param>
    public void ShowMap(int tab)
    {
        var w = Work; if (w is null) { Notify("No adapter", "Pick a work adapter first.", ToolTipIcon.Warning); return; }
        using var f = new NetworkMapForm(this, w, tab);
        f.ShowDialog();
        RefreshState();
    }

    // ---- tools that take one input: a prompt, then the existing action ------------------------
    public void AskTrace() { var host = Prompt.Ask("Trace route", "Host or address:", _snapshot?.Internet.FirstOrDefault()?.Target ?? "1.1.1.1"); if (!string.IsNullOrWhiteSpace(host)) ShowTrace(host.Trim()); }
    public void AskCheckPort() { var t = Prompt.Ask("Check a TCP port", "host:port, e.g. 10.0.0.5:443 or nas:22", ""); if (t is not null && PortCheck.TryParse(t, out var h, out var p)) _ = Guarded("port-check", () => CheckPort(h, p)); else if (!string.IsNullOrWhiteSpace(t)) Notify("Check port", $"'{t}' is not host:port", ToolTipIcon.Warning); }
    public void AskWake() { var mac = Prompt.Ask("Wake-on-LAN", "MAC address (aa:bb:cc:dd:ee:ff):", ""); if (mac is not null && WakeOnLan.TryParseMac(mac, out _)) _ = Guarded("wake", () => Wake(mac.Trim(), Work?.RealAddress)); else if (!string.IsNullOrWhiteSpace(mac)) Notify("Wake-on-LAN", $"'{mac}' is not a MAC address", ToolTipIcon.Warning); }

    public void ShowInfo()
    {
        if (_menuOpen) return;
        _toast ??= new InfoToast(this);
        _toast.Present();
        _ = RunCheck();
    }

    public void ShowHelp(string topic)
    {
        if (_help is null || _help.IsDisposed) _help = new HelpForm();
        _help.Show(); _help.Activate(); Native.ForceForeground(_help.Handle);
        _help.Open(topic);
    }

    // ---- state -----------------------------------------------------------------------------

    public void RefreshState()
    {
        _main?.OnStateChanged();
        try { _adapters = _svc.GetAdapters(); } catch (Exception ex) { _svc.Store.Log("adapters: " + ex.Message); }
        var w = Work;
        var temps = _svc.TempAddresses.Count;
        var color = _busy ? Theme.Busy : w is null || !w.Up || w.VSwitchUplink ? Theme.Down : temps > 0 ? Theme.Temp : w.Dhcp ? Theme.Dhcp : Theme.Static;
        var problem = _snapshot is not null && Snapshot.IsProblem(_snapshot.State);
        _tray.Icon = Icons.Paw(color, problem ? Theme.Error : null);
        var current = w is null ? null : _svc.Profiles.FirstOrDefault(p => ApplyPlanner.Matches(p, w));
        var text = w is null ? "NetPaw — no adapter" : $"NetPaw — {w.Name}: {(current?.Name is { } n ? n + " · " : "")}{w.Summary()}{(_snapshot is { ChecksEnabled: true } ? " · " + Snapshot.Describe(_snapshot.State) : "")}";
        if (_pendingConfirm is { } pc) text += $" · auto-revert in {SecondsLeft(pc)} s";
        if (ChangeMode == ChannelMode.User) text += " · read-only (no service)";
        else if (ChangeMode == ChannelMode.Service && ServiceChange.LastStatus?.Tier is { } tier) text += $" · tier {tier}";   // G12: the tier the service will gate you at
        _tray.Text = text.Length > 127 ? text[..124] + "…" : text;
        _panel?.RefreshHeader();
    }

    public void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var problems = new List<string>();
        if (HotkeyParser.TryParse(_svc.Settings.PanelHotkey, out var panelKey))
            if (_hotkeys.Register(panelKey, () => ShowPanel()) is { } err) problems.Add(err);
        if (HotkeyParser.TryParse(_svc.Settings.InfoHotkey, out var infoKey))
            if (_hotkeys.Register(infoKey, ShowInfo) is { } err2) problems.Add(err2);
        foreach (var p in _svc.Profiles.Where(p => p.Hotkey is not null))
        {
            if (!HotkeyParser.TryParse(p.Hotkey, out var k)) { problems.Add($"'{p.Name}': bad hotkey {p.Hotkey}"); continue; }
            var profile = p;
            if (_hotkeys.Register(k, () => ApplyProfile(profile)) is { } err) problems.Add($"'{p.Name}': {err}");
        }
        if (problems.Count > 0) Notify("Hotkeys not registered", string.Join("\n", problems), ToolTipIcon.Warning);
    }

    // ---- menu ------------------------------------------------------------------------------

    void BuildMenu()
    {
        _menu.Items.Clear();
        var w = Work;
        var header = new ToolStripMenuItem(w is null ? "No adapter" : $"{w.Name}  ·  {w.Summary()}") { Enabled = false, Tag = Theme.Muted, Font = Theme.Small };
        _menu.Items.Add(header);
        if (_snapshot is { ChecksEnabled: true } || _lastStatus is not null)
        {
            var line = _snapshot is { ChecksEnabled: true } ? Snapshot.Describe(_snapshot.State) + (_lastStatus is null ? "" : "  ·  " + _lastStatus) : _lastStatus!;
            _menu.Items.Add(new ToolStripMenuItem(line.Length > 90 ? line[..87] + "…" : line) { Enabled = false, Tag = _snapshot is not null && Snapshot.IsProblem(_snapshot.State) ? Theme.Error : Theme.Muted, Font = Theme.Small, ToolTipText = _lastStatus });
        }
        _menu.Items.Add(new ToolStripSeparator());

        // User mode (no service, not elevated): applying is refused anyway, so disable the change items and say why
        // once, rather than letting the user click into a refusal. Diagnostics, capture and the map stay enabled.
        var canApply = ChangeMode != ChannelMode.User;
        // G4: the window the service holds; Keep is one click, the countdown is repainted while the menu is open by the 1-s timer.
        if (_pendingConfirm is { } pc)
            _menu.Items.Add(new ToolStripMenuItem($"Keep '{pc.Title}' on {pc.Adapter}  ({SecondsLeft(pc)} s left)", Icons.Dot(Theme.Accent), (_, _) => Keep()) { ToolTipText = "The service reverts this apply when the time is up (or sooner when the gateway and DNS stop answering) unless you keep it.", Enabled = canApply, Font = Theme.Section });
        if (!canApply)
            _menu.Items.Add(new ToolStripMenuItem("Read-only — changes need the NetPaw service (install the MSI) or an elevated run")
            { Enabled = false, Tag = Theme.Error, Font = Theme.Small });

        var profiles = _svc.Profiles.Where(p => !p.Temporary).ToList();
        if (profiles.Count == 0) _menu.Items.Add(new ToolStripMenuItem("No profiles yet — Manage profiles…") { Enabled = false });
        foreach (var p in profiles)
        {
            var item = new ToolStripMenuItem(p.Name) { ShortcutKeyDisplayString = p.Hotkey, Image = Icons.Dot(p.Dhcp ? Theme.Dhcp : Theme.Static), Enabled = canApply };
            item.ToolTipText = p.Summary();
            if (w is not null && ApplyPlanner.Matches(p, w)) item.Checked = true;
            item.Click += (_, _) => ApplyProfile(p);
            _menu.Items.Add(item);
        }
        _menu.Items.Add(new ToolStripSeparator());
        if (_svc.Allowed(Capability.Dhcp))
            _menu.Items.Add(new ToolStripMenuItem("DHCP now", Icons.Dot(Theme.Dhcp), (_, _) => ApplyDhcp()) { Checked = w?.Dhcp == true, Enabled = canApply });
        if (w is { Dhcp: true })
            _menu.Items.Add(new ToolStripMenuItem("Renew DHCP lease", null, (_, _) => Renew(manual: true)) { Enabled = canApply });
        if (w is not null)
            _menu.Items.Add(new ToolStripMenuItem("Reset adapter (disable → enable)", null, (_, _) => ResetAdapter()) { Enabled = canApply });
        if (_autoSwitchUndo is not null)
            _menu.Items.Add(new ToolStripMenuItem("Undo last auto-switch", Icons.Dot(Theme.Temp), (_, _) => UndoAutoSwitch()) { Enabled = canApply });
        if (_svc.Allowed(Capability.Reach))
            _menu.Items.Add(new ToolStripMenuItem("Reach IP…", null, (_, _) => ShowPanel()) { ShortcutKeyDisplayString = _svc.Settings.PanelHotkey, Enabled = canApply });

        var presets = new ToolStripMenuItem("Device presets") { Visible = _svc.Allowed(Capability.Reach) && _svc.Allowed(Capability.TempAddresses), Enabled = canApply };
        foreach (var vendor in _svc.Presets.GroupBy(p => p.Vendor).OrderBy(g => g.Key))
        {
            var vm = new ToolStripMenuItem(vendor.Key);
            foreach (var preset in vendor)
            {
                var pr = preset;
                vm.DropDownItems.Add(new ToolStripMenuItem($"{pr.Model}  ({pr.Ip})", null, (_, _) => ApplyPreset(pr)) { ToolTipText = pr.Note });
            }
            presets.DropDownItems.Add(vm);
        }
        foreach (ToolStripDropDownItem d in presets.DropDownItems) d.DropDown.Renderer = _menu.Renderer;
        presets.DropDown.Renderer = _menu.Renderer;
        _menu.Items.Add(presets);

        var temps = _svc.TempAddresses;
        if (temps.Count > 0)
            _menu.Items.Add(new ToolStripMenuItem($"Remove {temps.Count} temporary address{(temps.Count == 1 ? "" : "es")}", Icons.Dot(Theme.Temp), (_, _) => ClearTemp()) { Enabled = canApply });
        // G13: the service keeps a snapshot of the adapter from just before its last apply; one click puts it back.
        if (ChangeMode == ChannelMode.Service && ServiceChange.LastStatus?.LastApply is { } lastApply)
            _menu.Items.Add(new ToolStripMenuItem("Revert last apply", Icons.Dot(Theme.Temp), (_, _) => RevertLastApply()) { ToolTipText = "Undo: " + lastApply + " (as of the last service check; restores DHCP/addresses/gateway/DNS, not metrics, VLAN, routes or IPv6)", Enabled = canApply });

        // 0.17: the service resolves, verifies and installs a NetPaw update from the CatWinget source (admin tier by default).
        if (ChangeMode == ChannelMode.Service && _svc.Allowed(Capability.CatWingetUpdate))
        {
            _menu.Items.Add(new ToolStripMenuItem(CatWingetLabel(), Icons.Dot(Theme.Accent), async (_, _) => await UpdateFromCatWinget()) { ToolTipText = "The NetPaw service checks https://winget.goes.moe, verifies the installer's SHA-256 and signature and installs it. Needs the Admin tier (policy: Tier.InstallUpdate)." });
            _ = RefreshCatWingetAvailable();   // the label names the version once the source has answered (throttled)
        }

        _menu.Items.Add(new ToolStripSeparator());
        var adapters = new ToolStripMenuItem("Work adapter");
        foreach (var a in _adapters.Where(a => a.HostFacing || a.Up))
        {
            var ad = a;
            var it = new ToolStripMenuItem($"{a.Name}  ·  {a.Summary()}") { Checked = w?.Name == a.Name, Image = Icons.Dot(a.VSwitchUplink ? Theme.Muted : a.Up ? Theme.Static : Theme.Down) };
            it.Click += (_, _) => { _svc.Settings.WorkAdapter = ad.Name; _svc.SaveSettings(); RefreshState(); };
            adapters.DropDownItems.Add(it);
        }
        adapters.DropDownItems.Add(new ToolStripSeparator());
        var auto = new ToolStripMenuItem("Auto-detect") { Checked = _svc.Settings.WorkAdapter is null };
        auto.Click += (_, _) => { _svc.Settings.WorkAdapter = null; _svc.SaveSettings(); RefreshState(); };
        adapters.DropDownItems.Add(auto);
        adapters.DropDown.Renderer = _menu.Renderer;
        _menu.Items.Add(adapters);
        if (_svc.Allowed(Capability.UserProfiles))
            _menu.Items.Add(new ToolStripMenuItem("Capture current as profile…", null, (_, _) => CaptureCurrent()));
        _menu.Items.Add(new ToolStripMenuItem("Open NetPaw window…", null, (_, _) => ShowMain()) { Font = new Font(Theme.Base, FontStyle.Bold) });
        _menu.Items.Add(new ToolStripMenuItem("Network info", null, (_, _) => ShowInfo()) { ShortcutKeyDisplayString = _svc.Settings.InfoHotkey });
        if (_svc.Allowed(Capability.Scan))
            _menu.Items.Add(new ToolStripMenuItem("Scan for a working profile…", null, (_, _) => ShowScan()));
        _menu.Items.Add(new ToolStripMenuItem("Network map — neighbours, routers, switch, routes…", null, (_, _) => ShowMap()));
        // Every tool in one place; the panel finds them by name too ("lldp", "trace", "routes", "check", "wake", "diag").
        var tools = new ToolStripMenuItem("Tools");
        tools.DropDownItems.Add(new ToolStripMenuItem("Which switch port am I on? (LLDP/CDP)…", null, (_, _) => ShowMap(2)) { Enabled = _svc.Allowed(Capability.Capture) });
        tools.DropDownItems.Add(new ToolStripMenuItem("Route table…", null, (_, _) => ShowMap(3)));
        tools.DropDownItems.Add(new ToolStripMenuItem("Find routers on this cable…", null, (_, _) => ShowMap(1)) { Enabled = _svc.Allowed(Capability.Scan) });
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add(new ToolStripMenuItem("Trace route…", null, (_, _) => AskTrace()));
        tools.DropDownItems.Add(new ToolStripMenuItem("Why can't I reach…? (per-address diagnosis)", null, (_, _) => ShowDiagnose()));
        tools.DropDownItems.Add(new ToolStripMenuItem("Check a TCP port…", null, (_, _) => AskCheckPort()));
        tools.DropDownItems.Add(new ToolStripMenuItem("Wake-on-LAN…", null, (_, _) => AskWake()));
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add(new ToolStripMenuItem("Export diagnostics…", null, (_, _) => ExportDiagnostics()));
        tools.DropDown.Renderer = new DarkMenuRenderer();
        _menu.Items.Add(tools);
        if (_svc.Settings.Repair.IncidentLog)
            _menu.Items.Add(new ToolStripMenuItem("Open incident log", null, (_, _) => OpenFolder(_svc.Store.IncidentsFile)));
        _menu.Items.Add(new ToolStripMenuItem("Manage profiles…", null, (_, _) => ShowEditor()));
        _menu.Items.Add(new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()));
        _menu.Items.Add(new ToolStripMenuItem("Open log", null, (_, _) => OpenLog()));
        _menu.Items.Add(new ToolStripMenuItem("Help", null, (_, _) => ShowHelp("overview")) { ShortcutKeyDisplayString = "F1" });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => Quit()));
    }

    // ---- actions ---------------------------------------------------------------------------

    public void ApplyProfile(Profile p)
    {
        try { ApplyProfileVerified(p, _svc.AdapterFor(p, _adapters)); }
        catch (InvalidOperationException ex) { Status?.Invoke(ex.Message, "error"); Notify("Cannot apply " + p.Name, ex.Message, ToolTipIcon.Error); }
    }

    public void ApplyDhcp()
    {
        var w = Work; if (w is null) { Notify("No adapter", "Pick a work adapter first.", ToolTipIcon.Warning); return; }
        if (!_svc.Allowed(Capability.Dhcp)) { Denied(Capability.Dhcp); return; }
        Execute(ServiceChange.Dhcp(w), ApplyPlanner.PlanDhcp(w));
    }

    /// <summary>Scan and Find routers change the adapter many times from this process; the service has no intent for that, so without
    /// rights every step would fail and the result would describe the unchanged configuration.</summary>
    public static string NeedsElevation(string what) => $"{what} tries many addresses from NetPaw itself and needs administrator rights. Close NetPaw and start it with 'Run as administrator'.";

    void Denied(Capability c) { var msg = new DeniedByPolicyException(c).Message; Status?.Invoke(msg, "error"); Notify("Not allowed", msg, ToolTipIcon.Warning); }

    public void ApplyPreset(Presets.Preset preset)
    {
        var w = Work; if (w is null) { Notify("No adapter", "Pick a work adapter first.", ToolTipIcon.Warning); return; }
        var d = _svc.ResolvePreset(preset, w);
        if (d.Kind == ReachKind.AlreadyReachable) { Status?.Invoke(d.Explanation, "ok"); Notify("Already reachable", d.Explanation, ToolTipIcon.Info); return; }
        var (plan, _) = _svc.Reach(d, w, dryRun: true);
        Execute(ServiceChange.For(d, w, !_svc.Settings.ReachAsSecondary), plan, () => _svc.Reach(d, w).Outcome!, d.Explanation);
    }

    /// <summary>One TCP connect, verdict in the status line and a balloon. No address change — reach mode's read-only cousin.</summary>
    public async Task CheckPort(string host, int port)
    {
        Status?.Invoke($"Checking {host}:{port}…", "busy");
        var r = await PortCheck.Run(Probe, host, port, 2000);
        _svc.Store.Log($"check {host}:{port}: {r.Verdict} {r.Ms} ms");
        Status?.Invoke(r.Text, r.Open ? "ok" : "warn");
        Notify(r.Open ? "Port open" : "Port check", r.Text, r.Open ? ToolTipIcon.Info : ToolTipIcon.Warning, force: true);
        TelemetryHost.Event("check", "port", r.Verdict.ToString());
    }

    public void Reach(string target, bool? replace = null)
    {
        var w = Work; if (w is null) { Notify("No adapter", "Pick a work adapter first.", ToolTipIcon.Warning); return; }
        if (!_svc.Allowed(Capability.Reach)) { Denied(Capability.Reach); return; }
        var d = _svc.ResolveReach(target, w);
        if (d.Kind == ReachKind.PortCheck && PortCheck.TryParse(d.Target, out var h, out var p)) { _ = Guarded("port-check", () => CheckPort(h, p)); return; }
        if (d.Kind is ReachKind.TempAddress or ReachKind.UsePreset && !_svc.Allowed(Capability.TempAddresses)) { Denied(Capability.TempAddresses); return; }
        switch (d.Kind)
        {
            case ReachKind.Invalid: Status?.Invoke(d.Explanation, "error"); Notify("Reach", d.Explanation, ToolTipIcon.Warning); return;
            case ReachKind.AlreadyReachable: Status?.Invoke(d.Explanation, "ok"); Notify("Already reachable", d.Explanation, ToolTipIcon.Info); return;
        }
        var (plan, _) = _svc.Reach(d, w, dryRun: true, replace);
        Execute(ServiceChange.For(d, w, replace ?? !_svc.Settings.ReachAsSecondary), plan, () =>
        {
            // Elevated mode: re-run through the local service so temp addresses get tracked; plan is identical.
            // (In service mode the NetPaw service does this and tracks the temp address in its own store.)
            var (_, outcome) = _svc.Reach(d, w, dryRun: false, replace);
            return outcome!;
        }, d.Explanation);
    }

    static readonly HttpClient CatWingetHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    Updates.CatWingetResolve? _catwinget; DateTimeOffset _catwingetAt;

    /// <summary>The button/menu text says what a click does: "Update to 0.15.0 from CatWinget (verified signature)", with the
    /// channel named when it is prerelease; before the source has answered, or when nothing is available, a plain label.</summary>
    public string CatWingetLabel()
    {
        var pre = _svc.Settings.UpdatePrerelease;
        if (_catwinget is { Ok: true, Update: { } u }) return $"Update to {u.Version.ToString(3)}{(pre ? " (prerelease)" : "")} from CatWinget (verified signature)";
        return pre ? "Update from CatWinget (prerelease channel, verified signature)…" : "Update from CatWinget (verified signature)…";
    }

    /// <summary>Resolves installed vs available read-only, at most once per 10 minutes, and rebuilds the menu label.</summary>
    async Task RefreshCatWingetAvailable()
    {
        if (DateTimeOffset.Now - _catwingetAt < TimeSpan.FromMinutes(10)) return;
        _catwingetAt = DateTimeOffset.Now;
        try { _catwinget = await ResolveCatWinget(); if (_catwinget is { Ok: true }) RefreshState(); }
        catch (Exception ex) { _svc.Store.Log("catwinget: " + ex.Message); }
    }

    async Task<Updates.CatWingetResolve> ResolveCatWinget()
    {
        var channel = _svc.Settings.UpdatePrerelease ? Updates.CatWingetSource.PrereleaseChannel : Updates.CatWingetSource.StableChannel;
        var current = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build)) : new Version(0, 0, 0);
        var manifest = await Updates.CatWingetSource.Download(Updates.CatWingetSource.ManifestUrl(Updates.CatWingetSource.PackageId), async (url, ct) =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await CatWingetHttp.SendAsync(req, ct);
            var status = (int)resp.StatusCode;
            return new Updates.HttpAnswer(status, resp.Headers.Location?.ToString(), status == 200 ? await resp.Content.ReadAsByteArrayAsync(ct) : []);
        }, 4 * 1024 * 1024);
        if (manifest.Result is null) return new(null, "source unreachable: " + manifest.Reason);
        return Updates.CatWingetSource.Resolve(System.Text.Encoding.UTF8.GetString(manifest.Result.Body), current, channel);
    }

    /// <summary>
    /// "Update from CatWinget": shows current vs available (resolved read-only in this process, same rules as the
    /// service) and asks; on Yes the SERVICE resolves, downloads, verifies twice and installs. This process never
    /// runs an installer here and sends no URL or path: only the channel, and the version it showed, so the service
    /// refuses if the source changed in between.
    /// </summary>
    public async Task UpdateFromCatWinget()
    {
        if (ChangeMode != ChannelMode.Service) { Notify("Update from CatWinget", "This needs the NetPaw service (install the MSI). Use \"Check now\" for the GitHub path.", ToolTipIcon.Warning, force: true); return; }
        if (!_svc.Allowed(Capability.CatWingetUpdate)) { Denied(Capability.CatWingetUpdate); return; }
        var channel = _svc.Settings.UpdatePrerelease ? Updates.CatWingetSource.PrereleaseChannel : Updates.CatWingetSource.StableChannel;
        var current = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build)) : new Version(0, 0, 0);
        try
        {
            var r = _catwinget = await ResolveCatWinget(); _catwingetAt = DateTimeOffset.Now;
            if (!r.Ok) { Notify("Update from CatWinget", r.Reason, ToolTipIcon.Info, force: true); return; }
            var u = r.Update!;
            var answer = MessageBox.Show($"Installed: {current.ToString(3)}\nAvailable ({channel}): {u.Version.ToString(3)}\n\nRelease notes: {u.ReleaseNotesUrl}\n\nThe NetPaw service will download the installer, verify its SHA-256 against the CatWinget manifest and its signature against the root built into NetPaw, then install it silently. NetPaw restarts afterwards.\n\nInstall now?",
                "Update from CatWinget", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            var plan = new ApplyPlan { Title = $"update to {u.Version.ToString(3)} from CatWinget" };
            RunInBackground($"Updating to {u.Version.ToString(3)}", () => _channel.Run(ServiceChange.InstallUpdate(u.Version.ToString(3), channel), plan,
                () => throw new InvalidOperationException("Update from CatWinget needs the NetPaw service.")), $"Installer started; NetPaw {u.Version.ToString(3)} installs in the background");
            TelemetryHost.Event("updates", "catwinget-install");
        }
        catch (Exception ex) { _svc.Store.Error("update", ex.Message); Notify("Update from CatWinget failed", ex.Message, ToolTipIcon.Warning, force: true); }
    }

    public void RevertLastApply()
    {
        var plan = new ApplyPlan { Title = "Revert last apply" };
        RunInBackground("Reverting the last apply", () => _channel.Run(WithConfirmSetting(ServiceChange.RevertLastApply()), plan,
            () => throw new InvalidOperationException("Revert needs the NetPaw service; it keeps the pre-apply snapshot.")), "Adapter put back to its pre-apply state",
            after: () => { ServiceChange.ServiceAnswers(); RefreshState(); });
    }

    // ---- G4 commit-confirm -----------------------------------------------------------------

    /// <summary>The user's auto-revert setting, attached only in service mode (an in-process apply has nothing that could revert it)
    /// and only to the kinds a window applies to. The service may raise it to the policy minimum and says so in its answer.</summary>
    ServiceRequest WithConfirmSetting(ServiceRequest r) =>
        ChangeMode == ChannelMode.Service && ServiceChange.CanConfirm(r.Kind) ? r.WithConfirm(_svc.Settings.CommitConfirmSeconds) : r;

    static int SecondsLeft((string Adapter, string Title, DateTime Deadline) p) => Math.Max(0, (int)Math.Ceiling((p.Deadline - DateTime.UtcNow).TotalSeconds));

    void StartCountdown(string adapter, string title, int seconds)
    {
        _pendingConfirm = (adapter, title, DateTime.UtcNow.AddSeconds(seconds));
        _countdownTicks = 0;
        _countdown.Start();
        RefreshState();
    }

    void StopCountdown((string Text, ToolTipIcon Icon)? why)
    {
        if (_pendingConfirm is null) return;
        _pendingConfirm = null; _countdown.Stop();
        if (why is { } w) { Status?.Invoke(w.Text, w.Icon == ToolTipIcon.Info ? "info" : w.Icon == ToolTipIcon.Error ? "error" : "warn"); Notify("Auto-revert", w.Text, w.Icon, force: w.Icon != ToolTipIcon.Info); }
        RefreshState();
    }

    /// <summary>Once a second: repaint; every 5th tick and at the deadline re-read the service's Status, which decides whether the window is
    /// still armed (a confirm from the CLI, a revert by the service, or a window the tray never saw).</summary>
    void CountdownTick()
    {
        if (_pendingConfirm is not { } pc) { _countdown.Stop(); return; }
        if (++_countdownTicks % 5 == 0 || SecondsLeft(pc) <= 0) SyncPendingConfirm();
        else RefreshState();
    }

    /// <summary>Align the tray with the service's Status off the UI thread: a new window starts the countdown, a gone window ends it.</summary>
    void SyncPendingConfirm()
    {
        if (ChangeMode != ChannelMode.Service) { StopCountdown(null); return; }
        Task.Run(() => ServiceChange.ServiceAnswers()).ContinueWith(_ =>
        {
            var p = ServiceChange.LastStatus?.PendingConfirm;
            if (p is null) { if (_pendingConfirm is { } was) StopCountdown(WindowEnded(was, ServiceChange.LastStatus?.LastConfirm)); return; }
            var title = _pendingConfirm is { } cur && cur.Adapter.Equals(p.Adapter, StringComparison.OrdinalIgnoreCase) ? cur.Title : ServiceChange.LastStatus?.LastApply ?? "the last apply";
            var fresh = _pendingConfirm is null;
            _pendingConfirm = (p.Adapter, title, DateTime.UtcNow.AddSeconds(p.SecondsLeft));
            if (fresh)
            {
                _countdownTicks = 0; _countdown.Start();
                var who = p.Reason == "policy" ? "your organisation's policy" : p.Caller;
                Notify("Auto-revert armed", $"'{title}' on {p.Adapter} reverts in {p.SecondsLeft} s unless kept (armed by {who}) — click here or use the menu.", ToolTipIcon.Warning, force: true, onClick: Keep);
            }
            RefreshState();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>What to tell the user when the window vanished: the service's own record of how it ended (review of #154: a liveness revert
    /// at 40 s of 120 must not read as "closed"); when the service has no record for this adapter, name both cases and point to the CLI.</summary>
    static (string Text, ToolTipIcon Icon) WindowEnded((string Adapter, string Title, DateTime Deadline) was, LastConfirm? last)
    {
        var name = $"'{was.Title}' on {was.Adapter}";
        if (last is null || !last.Adapter.Equals(was.Adapter, StringComparison.OrdinalIgnoreCase))
            return ($"The auto-revert window for {name} ended: it was either kept or reverted by the service. Check the adapter, or run: netpaw-cli service status", ToolTipIcon.Warning);
        var why = last.Reason switch
        {
            "liveness" => "the gateway and DNS stopped answering",
            "timeout" => "it was not kept in time",
            "interrupted" => "the revert was resumed after a service restart",
            _ => last.Reason,
        };
        return last.Outcome switch
        {
            "kept" => ($"{name} was kept by {last.By}.", ToolTipIcon.Info),
            "reverted" => ($"{name} was REVERTED by the service: {why}. The adapter is back in its pre-apply state.", ToolTipIcon.Warning),
            "revert-failed" => ($"The service tried to revert {name} ({why}) and FAILED; the change is still in place. Use 'Revert last apply' or 'Reset adapter'.", ToolTipIcon.Error),
            "cancelled" => ($"The auto-revert window for {name} was replaced by {last.By}.", ToolTipIcon.Info),
            _ => ($"The auto-revert window for {name} ended ({last.Outcome}, {last.Reason}).", ToolTipIcon.Warning),
        };
    }

    /// <summary>Keep: close the service's window on the adapter so the apply stays.</summary>
    public void Keep()
    {
        if (_pendingConfirm is not { } pc) { Notify("Nothing to keep", "No auto-revert window is armed.", ToolTipIcon.Info); return; }
        var plan = new ApplyPlan { Title = $"keep '{pc.Title}'", Adapter = pc.Adapter };
        RunInBackground($"Keeping '{pc.Title}'", () => _channel.Run(ServiceChange.Confirm(pc.Adapter), plan,
            () => throw new InvalidOperationException("Keep needs the NetPaw service; it holds the auto-revert window.")), $"'{pc.Title}' on {pc.Adapter} stays",
            after: () => { _pendingConfirm = null; _countdown.Stop(); ServiceChange.ServiceAnswers(); RefreshState(); });
    }

    public void ClearTemp()
    {
        var plan = new ApplyPlan { Title = "Remove temporary addresses" };
        RunInBackground("Removing temporary addresses", () => _channel.Run(ServiceChange.ClearTemp(), plan, () => _svc.ClearTemp() ?? new ApplyOutcome()), "Temporary addresses removed");
    }

    public void CaptureCurrent()
    {
        var w = Work; if (w is null) return;
        if (!_svc.Allowed(Capability.UserProfiles)) { Denied(Capability.UserProfiles); return; }
        var name = Prompt.Ask("Capture current configuration", $"Save {w.Name} ({w.Summary()}) as profile:", w.Dhcp ? "DHCP" : w.Primary?.Network ?? "profile");
        if (string.IsNullOrWhiteSpace(name)) return;
        var p = _svc.Capture(name.Trim(), w);
        _svc.Profiles.Add(p); _svc.SaveProfiles();
        Notify("Profile saved", $"{p.Name}: {p.Summary()}", ToolTipIcon.Info);
    }

    public IReadOnlyList<string> LastVerifyDiffs { get; private set; } = [];
    public string? LastVerifyAdapter { get; private set; }

    public void ApplyProfileVerified(Profile p, AdapterInfo adapter) =>
        Execute(p.Managed ? ServiceChange.Managed(p.Id, adapter) : ServiceChange.Profile(p, adapter),
                _svc.PlanProfile(p, adapter));

    /// <summary>A verify mismatch (the documented "still DHCP / two gateways" state, a route Windows refused, a
    /// metric it ignored) becomes a warning with a Reset action on that adapter. Driven by the apply report, so it
    /// surfaces the same whether the change ran in-process or through the service. Called on the UI thread.</summary>
    void SurfaceVerifyMismatch(ApplyReport report)
    {
        LastVerifyDiffs = report.VerifyDiffs; LastVerifyAdapter = report.Adapter;
        var text = $"Windows did not fully take '{report.Title}' on {report.Adapter}: {string.Join("; ", report.VerifyDiffs)}. Network info → Reset adapter usually clears it.";
        Status?.Invoke(text, "warn"); Notify("Apply not fully effective", text, ToolTipIcon.Warning, force: true);
        TelemetryHost.Event("apply", "verify-mismatch", report.Title, report.VerifyDiffs.Count);
    }

    // ---- change channel --------------------------------------------------------------------

    /// <summary>Service answering the pipe → service mode; else an elevated process → elevated (portable, direct)
    /// mode; else user (read-only) mode. The service probe is one short Status round-trip.</summary>
    ChannelMode DetectMode()
    {
        if (OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers()) return ChannelMode.Service;
        return IsElevated() ? ChannelMode.Elevated : ChannelMode.User;
    }

    /// <summary>True when this tray process runs elevated (pktmon and friends work in-process; otherwise the service does it).</summary>
    public bool Elevated => IsElevated();

    static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { using var id = System.Security.Principal.WindowsIdentity.GetCurrent(); return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    /// <summary>Which path changes take right now (info card / menu).</summary>
    public ChannelMode ChangeMode => _channel.Mode;

    void OnChannelModeChanged(ChannelMode before)
    {
        _svc.Store.Log($"change channel: {before} -> {_channel.Mode}");
        if (before == ChannelMode.Service && _channel.Mode != ChannelMode.Service)
            Notify("NetPaw service not running", _channel.Mode == ChannelMode.Elevated
                ? "Changes now run directly from this elevated session."
                : "Changes are paused until the service is back, or run NetPaw as administrator. Diagnostics still work.", ToolTipIcon.Warning, force: true);
        RefreshState();
    }

    /// <summary>Repair actions from advisories: Release/Reset on the named adapter, Prefer the work adapter.</summary>
    public void Repair(Advisory adv)
    {
        var target = _adapters.FirstOrDefault(a => a.Name == adv.RepairAdapter); if (target is null) return;
        (ApplyPlan Plan, ServiceRequest Request)? step = adv.Repair switch
        {
            RepairKind.Renew => (Advisor.PlanRenew(target), ServiceChange.Renew(target)),
            RepairKind.Release => (Advisor.PlanRelease(target), ServiceChange.Release(target)),
            RepairKind.Reset => (ApplyPlanner.PlanResetAdapter(target), ServiceChange.ResetAdapter(target)),
            RepairKind.Prefer => (Advisor.PlanPrefer(target, _adapters), ServiceChange.Prefer(target)),
            RepairKind.SetMtu => (Advisor.PlanSetMtu(target, adv.Value ?? 1500), ServiceChange.SetMtu(adv.Value ?? 1500, target)),
            RepairKind.DeleteRoute when adv.Route is { } route => (ApplyPlanner.PlanDeleteRoute(route, target.Name), ServiceChange.DeleteRoute(route.Prefix, route.Gateway, target)),
            _ => null,
        };
        if (step is null) return;
        var (plan, request) = step.Value;
        TelemetryHost.Event("repair", adv.Repair.ToString().ToLowerInvariant(), adv.Title);
        Execute(request, plan, subtitle: adv.Title + " — " + adv.Text);
    }

    /// <summary>Reset the named adapter, else the one the last verify complained about, else the work adapter.</summary>
    public void ResetAdapter(string? adapterName = null)
    {
        var name = adapterName ?? LastVerifyAdapter ?? Work?.Name; if (name is null) return;
        var target = _adapters.FirstOrDefault(a => a.Name == name) ?? Work; if (target is null) return;
        Execute(ServiceChange.ResetAdapter(target), ApplyPlanner.PlanResetAdapter(target), subtitle: "Disable → enable. The documented cure for 'static applied but Windows still shows DHCP / two gateways'.");
    }

    /// <summary>Runs a plan on a worker thread (netsh can take a couple of seconds), optionally after a preview.</summary>
    public void Execute(ServiceRequest request, ApplyPlan plan, Func<ApplyOutcome>? custom = null, string? subtitle = null, Action? after = null)
    {
        if (_busy) { Notify("Busy", "Another change is still running.", ToolTipIcon.Warning); return; }
        if (plan.IsEmpty)
        {
            var text = plan.Warnings.Count > 0 ? string.Join(" ", plan.Warnings) : "Nothing to do.";
            Status?.Invoke(text, "warn"); Notify(plan.Title, text, ToolTipIcon.Info);
            return;
        }
        // Re-probe right before the change: a service that stopped since the last tick means user mode, where this is refused.
        if (_channel.Refresh() == ChannelMode.User)
        {
            var text = "This change needs the NetPaw service (install the MSI), or run the portable copy as administrator. Diagnostics still work.";
            Status?.Invoke(text, "warn"); Notify(plan.Title, text, ToolTipIcon.Warning, force: true);
            return;
        }
        // Shift while choosing = show the exact netsh lines first, even when "Confirm" is off. (In service mode the
        // service re-plans from the intent; the preview is the tray's own plan for the same change.)
        if (_svc.Settings.ConfirmBeforeApply || plan.Warnings.Count > 0 || (Control.ModifierKeys & Keys.Shift) == Keys.Shift)
            if (!PlanPreviewForm.Confirm(plan, subtitle)) { Status?.Invoke("Cancelled.", "warn"); return; }
        var kind = plan.Title == "DHCP" ? "dhcp" : plan.Title.StartsWith("reach ") ? "reach" : subtitle is not null ? "preset" : "profile";
        request = WithConfirmSetting(request);
        RunInBackground($"Applying {plan.Title}", () =>
        {
            ChangeResult? r = null;
            try { var res = _channel.Run(request, plan, custom ?? (() => _svc.ApplyAndVerify(plan))); r = res; return res; }
            finally
            {
                TelemetryHost.Apply(kind, plan, r?.Report);
                TelemetryHost.Export(_svc, r is { Ok: true } ? "info" : "error", $"apply {kind} '{plan.Title}' on {plan.Adapter}: {(r is null ? "crashed" : r.Ok ? "ok" : "failed")}", new() { ["adapter"] = plan.Adapter, ["kind"] = kind, ["profile"] = plan.Title, ["steps"] = plan.Steps.Count, ["result"] = r is null ? "crashed" : r.Ok ? "ok" : "failed" }, isIncident: false);
            }
        }, $"{plan.Title} → {plan.Adapter}", after);
    }

    void RunInBackground(string title, Func<ChangeResult> work, string doneText, Action? after = null)
    {
        _busy = true; RefreshState();
        Status?.Invoke(title + "…", "busy");
        Task.Run(work).ContinueWith(t =>
        {
            _busy = false;
            var result = t.IsFaulted ? null : t.Result;
            if (result is null)
            {
                _svc.Store.Error("apply", "crashed: " + t.Exception);
                if (t.Exception is not null) TelemetryHost.Error(t.Exception.GetBaseException(), "apply");
                var msg = t.Exception?.GetBaseException().Message ?? "unknown";
                Status?.Invoke(msg, "error"); Notify("NetPaw error", msg, ToolTipIcon.Error);
            }
            else if (result.Ok)
            {
                after?.Invoke();
                var soft = result.Report?.Steps.Where(s => !s.Ok).Select(s => s.Description + ": " + s.Output).ToList() ?? [];
                var text = soft.Count == 0 ? "Done." : "Done, with warnings: " + string.Join("; ", soft);
                // G4: the structured answer says whether the service armed a window; the balloon's click is the Keep.
                if (result.Report is { ConfirmArmed: true } armed)
                {
                    StartCountdown(armed.Adapter, armed.Title, armed.ConfirmSeconds ?? 0);
                    text += $" Reverts in {armed.ConfirmSeconds} s unless you keep it — click here or use the menu.";
                    Status?.Invoke(doneText + " — " + text, "warn");
                    Notify(doneText, text, ToolTipIcon.Warning, force: true, onClick: Keep);
                }
                else if (result.Report is { ConfirmArmed: false } notArmed)
                {
                    text += " Auto-revert was NOT armed: " + notArmed.ConfirmNotArmed;
                    Status?.Invoke(doneText + " — " + text, "warn");
                    Notify(doneText, text, ToolTipIcon.Warning, force: true);
                }
                else
                {
                    Status?.Invoke(doneText + " — " + text, soft.Count == 0 ? "ok" : "warn");
                    Notify(doneText, text, soft.Count == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
                }
                LastVerifyDiffs = []; LastVerifyAdapter = null;
                if (result.Report is { VerifyDiffs.Count: > 0 } rep) SurfaceVerifyMismatch(rep);
            }
            else
            {
                var text = result.Error ?? (result.Report is { } rep ? string.Join("; ", rep.Steps.Where(s => !s.Ok).Select(s => s.Description + ": " + s.Output)) : "the change did not run");
                Status?.Invoke(title + " failed — " + text, "error");
                Notify(title + " failed", text, ToolTipIcon.Error);
            }
            RefreshState();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    public void Notify(string title, string text, ToolTipIcon icon, bool force = false, Action? onClick = null)
    {
        _balloonAction = onClick;   // a click action belongs to this balloon only; a later balloon without one falls back to the log
        _svc.Store.Log($"notify [{icon}] {title}: {text.ReplaceLineEndings(" | ")}");
        _lastStatus = $"{title}: {text.ReplaceLineEndings(" ")}";
        if (!force && icon == ToolTipIcon.Info && (!_svc.Settings.ShowNotifications || PanelShowing)) return; // the panel shows it inline
        // A balloon popping while the context menu is open steals the click and closes the menu: defer it.
        if (_menuOpen) { _deferred.Enqueue((title, text, icon)); if (_deferred.Count > 3) _deferred.Dequeue(); return; }
        _tray.ShowBalloonTip(icon == ToolTipIcon.Error ? 8000 : 3000, title, text.Length > 250 ? text[..247] + "…" : text, icon);
    }

    void FlushDeferred()
    {
        // Only the newest deferred message is worth showing after the menu closes.
        if (_deferred.Count == 0) return;
        var (title, text, icon) = _deferred.Last(); _deferred.Clear();
        _tray.ShowBalloonTip(icon == ToolTipIcon.Error ? 8000 : 3000, title, text.Length > 250 ? text[..247] + "…" : text, icon);
    }

    // ---- windows ---------------------------------------------------------------------------

    public void ShowPanel()
    {
        _panel ??= new QuickPanel(this);
        _panel.Present();
    }

    void TogglePanel() { if (_panel is { Visible: true }) _panel.Hide(); else ShowPanel(); }

    public void ShowEditor(Profile? select = null)
    {
        if (_editor is null || _editor.IsDisposed) { _editor = new ProfileEditorForm(this); _editor.FormClosed += (_, _) => { _editor = null; RegisterHotkeys(); RefreshState(); }; }
        if (_editor.WindowState == FormWindowState.Minimized) _editor.WindowState = FormWindowState.Normal;
        _editor.Show(); _editor.Activate(); Native.ForceForeground(_editor.Handle);
        if (select is not null && select.Source is not null && !select.Managed && !_svc.Profiles.Contains(select) && _svc.Allowed(Capability.UserProfiles))
        {
            // A repo profile: editing means "make my own copy".
            var copy = select.Clone(); copy.Id = Guid.NewGuid().ToString("N"); copy.Source = null;
            _svc.Profiles.Add(copy); _svc.SaveProfiles(); select = copy;
        }
        if (select is not null) _editor.Select(select);
    }

    public void ShowSettings() { using var f = new SettingsForm(this); Native.ForceForeground(f.Handle); f.ShowDialog(); }

    /// <summary>Runs the per-user autostart task through schtasks (the only meaningful runner on Windows).</summary>
    static int RunSchTasks(string args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks", args)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        if (!p.WaitForExit(10_000))
        {
            // Timed out: schtasks never reported a real exit code. Kill it and report a failure that is
            // NOT Autorun.UnknownCode — that sentinel is reserved for "this platform can't run schtasks at
            // all" (missing binary) and is deliberately treated as success on a non-Windows test host.
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            return -2;
        }
        return p.ExitCode;
    }

    /// <summary>
    /// Repair path: if the user last saved "start with Windows" on, but the task is missing (an
    /// elevated installer or a re-signout dropped/redirected it), re-create it — but only when this
    /// process is running as the interactive user, never for a mismatched account.
    /// </summary>
    void MigrateAndRepairAutorun()
    {
        if (CurrentUserMismatch is not null || !OperatingSystem.IsWindows()) return;
        var wants = _svc.Settings.StartOnLogon == true;
        // v0.14 upgrade: drop the old elevated scheduled task and move autostart to this user's HKCU Run.
        switch (Autorun.MigrateFromScheduledTask(settingWantsEnabled: wants))
        {
            case NetPaw.MigrationResult.Migrated:
                _svc.Store.Log("autorun", "migrated start-with-Windows from the elevated task to HKCU Run for this user");
                Notify("NetPaw no longer needs admin rights", "Autostart now runs in your account. The old elevated task was removed.", ToolTipIcon.Info);
                break;
            case NetPaw.MigrationResult.TaskDeleteFailed:
                // The asInvoker tray could not remove the old highest-privilege task. Do not pretend it is gone:
                // it still launches NetPaw elevated at logon. Tell the user how to finish the migration.
                _svc.Store.Error("autorun", "could not delete the old elevated 'NetPaw' scheduled task (needs admin); autostart not migrated");
                Notify("NetPaw's old autostart needs admin to remove", "NetPaw couldn't remove its old elevated start-up task. Until it's gone, autostart still uses it. Delete the 'NetPaw' task in Task Scheduler (as administrator), or run NetPaw once elevated.", ToolTipIcon.Warning, force: true);
                break;
            case NetPaw.MigrationResult.NothingToDo:
                if (wants && Autorun.RepairIfMissing(settingWantsEnabled: true))
                    _svc.Store.Log("autorun", "start-with-Windows Run entry was missing; re-created");
                break;
        }
    }

    void OpenLog()
    {
        var file = _svc.Store.LogFile;
        try
        {
            System.IO.Directory.CreateDirectory(_svc.Store.Directory);   // folder may not exist when running under a fresh account
            if (!File.Exists(file)) File.WriteAllText(file, string.Empty);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify("Cannot open log", $"{file}\n{ex.Message}", ToolTipIcon.Error, force: true); }
    }

    /// <summary>Opens a file, creating its directory first if missing; on failure shows the path and the error instead of silently doing nothing.</summary>
    void OpenFolder(string file)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file) ?? _svc.Store.Directory);
            if (!File.Exists(file)) File.WriteAllText(file, string.Empty);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify("Cannot open file", $"{file}\n{ex.Message}", ToolTipIcon.Error, force: true); }
    }

    void Quit()
    {
        _main?.ExitApp();
        _tray.Visible = false;
        _hotkeys.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tray.Dispose(); _menu.Dispose(); _refresh.Dispose(); _checkTimer.Dispose(); _confirm.Dispose(); _hotkeys.Dispose(); _toast?.Dispose(); _help?.Dispose(); }
        base.Dispose(disposing);
    }
}

static class Prompt
{
    public static string? Ask(string title, string label, string initial)
    {
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(420, 120), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false };
        var l = new Label { Text = label, AutoSize = false, Left = 14, Top = 12, Width = 392, Height = 34 };
        var t = new TextBox { Left = 14, Top = 50, Width = 392, Text = initial };
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Left = 300, Top = 84, Width = 106 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 190, Top = 84, Width = 106 };
        f.Controls.AddRange([l, t, ok, cancel]); f.AcceptButton = ok; f.CancelButton = cancel;
        Theme.Apply(f); Theme.Primary(ok); Native.Dress(f);
        t.SelectAll();
        return f.ShowDialog() == DialogResult.OK ? t.Text : null;
    }
}
