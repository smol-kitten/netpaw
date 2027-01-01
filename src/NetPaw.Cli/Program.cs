using NetPaw;
using NetPaw.Adapters;
using NetPaw.Ipc;
using NetPaw.Model;
using NetPaw.Planning;
using NetPaw.Presets;
using NetPaw.Reach;
using NetPaw.Repos;
using NetPaw.Store;

const string ConfirmNeedsService = "--confirm needs the NetPaw service (install the MSI); without it nothing would revert the change";
const string Usage = """
    netpaw-cli — static-IP profiles for Windows admins (CLI twin of the NetPaw tray)

      netpaw-cli adapters                         list adapters, current config, VLAN capability
      netpaw-cli list                             list profiles (* = matches the adapter right now)
      netpaw-cli show <profile>                   profile details
      netpaw-cli apply <profile> [-a X] [-n] [--confirm N]   apply a profile (-n = dry run, print the plan)
      netpaw-cli dhcp [-a X] [-n] [--confirm N]   switch the adapter to DHCP
      netpaw-cli confirm [-a X]                   keep a change applied with --confirm N (else the service reverts it when N s are up or the link is lost)
      netpaw-cli renew [-a X] [-n]                ipconfig /renew on the adapter (DHCP only)
      netpaw-cli release [-a X] [-n]              ipconfig /release on the adapter (the dock's old NIC still holding the address)
      netpaw-cli reset [-a X] [-n]                disable → enable the adapter (cures 'static applied but still shows DHCP / two gateways')
      netpaw-cli prefer [-a X] [-n]               pin interface metrics so this adapter carries the default route
      netpaw-cli verify <profile> [-a X]          compare the live adapter against a profile (what did Windows not take?)
      netpaw-cli advise [-a X]                    DHCP/static configuration advisory (what is missing, what a renew would fix)
      netpaw-cli scan [--all] [--repos] [--no-dhcp] [-a X]  try DHCP + your profiles (--repos: community/repo profiles too) until one works; --all ranks; restores unless --keep
      netpaw-cli arp [--check|--sweep] [-a X]     ARP neighbours bundled per network (passive); --check re-ARPs them; --sweep asks the whole subnet
      netpaw-cli switch [--seconds N] [-a X]      which switch/port am I on? LLDP/CDP via pktmon (passive, default 35 s)
      netpaw-cli find-routers [-a X] [--force]    borrow an address in each common subnet, ARP the usual gateways, report who answers (--force: ok to drop a DHCP lease)
      netpaw-cli incidents [-n 30]                show the incident log (enable it in settings: repair.incidentLog)
      netpaw-cli reach <ip[/prefix]> [--replace] [-a X] [-n] [--confirm N]
      netpaw-cli stuck                              programs waiting on an unanswered connection, why, and the profile that covers the target (rc 1 when any)
      netpaw-cli diag [file.zip]                    diagnostics bundle (ipconfig, routes, arp, log, incidents, redacted settings)
      netpaw-cli wake <mac> [subnet/prefix]         Wake-on-LAN magic packet (global + subnet broadcast)
      netpaw-cli routes                             IPv4 route table with interface names
      netpaw-cli trace <host> [--max N]             traceroute (ICMP TTL, no elevation); rc 1 when the target never answers
      netpaw-cli diagnose <ip[:port]> [-a X] [--via <router far-side ip>]   why can one address on this cable reach it and another not? route → gateway → hop 1 → far side → target, per source, with a verdict
      netpaw-cli check <host:port> [--timeout ms]   one TCP connect: open / refused / timeout (rc 0/1/2, 3 = unresolved)
                                              make <ip> reachable: pick a covering profile, else a preset,
                                              else add a temporary secondary in the assumed /24
      netpaw-cli preset [query]                   list presets (factory default addresses of gear)
      netpaw-cli preset apply <vendor/model|query> [--replace] [-a X] [-n] [--confirm N]
      netpaw-cli capture <name> [-a X]            save the adapter's live config as a profile
      netpaw-cli temp                             list temporary addresses NetPaw added
      netpaw-cli clear-temp                       remove them again
      netpaw-cli revert [--confirm N]             put the adapter of the last apply back to its pre-apply state (service only)
      netpaw-cli vlan <adapter> [id]              query / set the driver VLAN id (0 = untagged)
      netpaw-cli where                            print the config directory (profiles.json etc.)
      netpaw-cli update verify <msi> [SIGNATURES.md] [--root <crt>]
                                                  verify an installer the way the tray does (pinned root unless --root)
      netpaw-cli update --source catwinget [--check] [--channel prerelease] [--allow-downgrade]
                                                  the NetPaw service installs the newest NetPaw from https://winget.goes.moe
                                                  (verified twice); --check only shows current vs available
      netpaw-cli --version                        print the version
      netpaw-cli export <file> [--managed]        write profiles as JSON (--managed: only for a profiles.d deployment file)
      netpaw-cli import <file>                    add profiles from a JSON file (same name = replace)
      netpaw-cli policy                           show the effective machine policy (HKLM\SOFTWARE\Policies\NetPaw)
      netpaw-cli service status                   ask the NetPaw service whether it runs and who it sees calling
      netpaw-cli repo                             list repositories (trust, entry count, last sync)
      netpaw-cli repo add <url[|keyId:pubkey]> | remove <url> | sync | search <query>
      netpaw-cli pack keygen <dir>                create a signing key pair (private.pem + public.txt)
      netpaw-cli pack sign <index.json> <private.pem>
      netpaw-cli pack verify <index.json> [pubkey-base64]
      netpaw-cli pack build <presets.json> <index.json> [--name N]   turn a presets list into a pack

    --confirm N (5..600, service only): the service reverts the change on its own after N seconds, or sooner when the gateway and DNS
    stop answering, unless 'netpaw-cli confirm' arrives first; a policy minimum may lengthen N. The reply says what was armed.

    Exit codes: 0 ok · 1 a step failed (or --confirm asked and not armed) · 2 usage/unknown · 3 not VLAN capable · 4 denied by policy · 5 service not reachable

    Profiles live in %APPDATA%\NetPaw\profiles.json (override with NETPAW_HOME).
    """;

var argv = args.ToList();
/// <summary>Consumes a boolean flag from argv (any of the names). True when it was present.</summary>
bool Flag(params string[] names) { var i = argv.FindIndex(a => names.Contains(a)); if (i < 0) return false; argv.RemoveAt(i); return true; }
/// <summary>Consumes an option and its value from argv (any of the names). Null when absent; without a value the program ends with exit code 2.</summary>
string? Opt(params string[] names)
{
    var i = argv.FindIndex(a => names.Contains(a)); if (i < 0) return null;
    // Never ignored: "apply office --confirm" without the seconds would change the adapter with no automatic revert.
    if (i + 1 >= argv.Count) { Console.Error.WriteLine($"netpaw: {argv[i]} needs a value"); Environment.Exit(2); }
    var v = argv[i + 1]; argv.RemoveRange(i, 2); return v;
}

var dryRun = argv.FirstOrDefault() == "incidents" ? Flag("--dry-run") : Flag("-n", "--dry-run");   // incidents has its own "-n N"
var asJson = Flag("--json");
var replace = Flag("--replace");
var adapterArg = Opt("-a", "--adapter");
var confirmOpt = Opt("--confirm");
int? confirmSeconds = null;   // G4: validated here for a clear message; the service validates again
if (confirmOpt is not null)
{
    if (!int.TryParse(confirmOpt, out var cs) || cs < NetPaw.Ipc.IntentHandler.MinConfirmSeconds || cs > NetPaw.Ipc.IntentHandler.MaxConfirmSeconds)
        return Fail($"--confirm takes {NetPaw.Ipc.IntentHandler.MinConfirmSeconds}..{NetPaw.Ipc.IntentHandler.MaxConfirmSeconds} seconds");
    confirmSeconds = cs;
}
var timeoutOpt = Opt("--timeout");
var source = Opt("--source");
var channelOpt = Opt("--channel");
var checkOnly = argv.FirstOrDefault() != "arp" && Flag("--check");   // arp has its own --check
var allowDowngrade = Flag("--allow-downgrade");
if (argv.Count == 0 || argv[0] is "-h" or "--help" or "help") { Console.WriteLine(Usage); return 0; }
if (argv[0] is "--version" or "version")
{
    var info = typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0";
    Console.WriteLine(info.Split('+')[0]);
    return 0;
}

// `service status` talks only to the service: no profile store, so it works for any user (and from a
// process whose %APPDATA% points at another account, as with runas).
if (argv.Count > 0 && argv[0] == "service")
{
    if (argv.Count < 2 || argv[1] != "status") return Fail("usage: netpaw-cli service status");
    var (resp, err) = NetPaw.Ipc.ServiceClient.Send(new(NetPaw.Ipc.ServiceProtocol.Version, NetPaw.Ipc.RequestKind.Status)).GetAwaiter().GetResult();
    if (resp is null) { Console.Error.WriteLine("netpaw: " + err); return 5; }
    if (!resp.Ok || resp.Status is null)
    {
        Console.Error.WriteLine("netpaw: service refused: " + (string.IsNullOrEmpty(resp.Error) ? "(no reason) " + System.Text.Json.JsonSerializer.Serialize(resp, NetPaw.Ipc.ServiceProtocol.Json) : resp.Error));
        return 5;
    }
    Console.WriteLine($"service   running, version {resp.Status.Version} (protocol {resp.Status.ProtocolVersion})");
    Console.WriteLine($"caller    {resp.Status.Caller} (session {resp.Status.CallerSession})");
    Console.WriteLine($"tier      {resp.Status.Tier ?? "unknown (service older than 0.16)"}");
    Console.WriteLine($"last apply {resp.Status.LastApply ?? "none recorded (nothing to revert)"}");
    Console.WriteLine(resp.Status.PendingConfirm is { } pc
        ? $"pending   commit-confirm on {pc.Adapter}: {pc.SecondsLeft} s left, armed by {pc.Caller}{(pc.Reason is "policy" ? " (policy minimum)" : "")} — keep it with: netpaw-cli confirm"
        : "pending   no commit-confirm window armed");
    if (resp.Status.LastConfirm is { } lc) Console.WriteLine($"last window {lc.Outcome} ('{lc.Title}' on {lc.Adapter}, {lc.Reason}, by {lc.By}, {lc.At:HH:mm:ss})");
    return 0;
}

var svc = NetPawService.CreateDefault();
// 18b: "-a" is an alias, an interface index, a {GUID} or a MAC, resolved here against the live list to the adapter's name; each
// command below re-resolves that name to the live AdapterInfo, and ServiceChange.On() puts its id and MAC into the request.
string? adapterName = null;
if (adapterArg is not null)
{
    try
    {
        var hit = NetPaw.Adapters.AdapterSelector.Find(adapterArg, svc.GetAdapters());
        if (hit is null) return Fail($"Adapter '{adapterArg}' not found (alias, index, GUID or MAC); see 'adapters'.");
        adapterName = hit.Name;
    }
    catch (InvalidOperationException ex) { return Fail(ex.Message); }   // a MAC on two adapters: a message and exit 2, not a stack trace
}
try
{
    switch (argv[0].ToLowerInvariant())
    {
        case "adapters":
        {
            if (asJson)   // 18b: the only place the id is shown; "-a" takes it
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(svc.GetAdapters().Select(a => new { a.Name, a.Id, a.Index, a.Mac, a.Up, a.Dhcp, a.IsPhysical,
                    Addresses = a.Addresses.Select(x => x.ToString()), a.Gateways, a.Dns, a.Description }), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            foreach (var a in svc.GetAdapters())
            {
                var v = svc.Vlan.Query(a.Name);
                var vlan = v.Capable ? $"vlan-capable{(v.VlanId is { } id ? $" (id {id})" : "")}" : "no vlan";
                Console.WriteLine($"{(a.Up ? "up  " : "down")} {a.Name,-24} {a.Summary(),-48} {vlan}  [{a.Description}]");
            }
            var work = svc.WorkAdapter();
            Console.WriteLine($"\nwork adapter: {work?.Name ?? "(none)"}{(svc.Settings.WorkAdapter is null ? " (auto)" : "")}");
            return 0;
        }
        case "list":
        {
            var work = svc.WorkAdapter();
            if (svc.Profiles.Count == 0) { Console.WriteLine("no profiles yet — try: netpaw capture \"office\""); return 0; }
            foreach (var p in svc.Profiles)
            {
                var cur = work is not null && ApplyPlanner.Matches(p, work) ? "*" : " ";
                Console.WriteLine($"{cur} {p.Name,-24} {p.Summary(),-48}{(p.Hotkey is null ? "" : "  [" + p.Hotkey + "]")}{(p.Temporary ? "  (temp)" : "")}");
            }
            return 0;
        }
        case "show":
        {
            var p = Need(svc, argv, 1);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(p, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        case "apply":
        {
            var p = Need(svc, argv, 1);
            var adapter = adapterName is not null ? svc.ResolveAdapter(adapterName) : svc.AdapterFor(p);
            var plan = svc.PlanProfile(p, adapter);
            var request = p.Managed ? ServiceChange.Managed(p.Id, adapter) : ServiceChange.Profile(p, adapter);
            return Run(svc, request.WithConfirm(confirmSeconds), plan, dryRun);
        }
        case "dhcp": { var a = svc.ResolveAdapter(adapterName); svc.Require(Capability.Dhcp); return Run(svc, ServiceChange.Dhcp(a).WithConfirm(confirmSeconds), ApplyPlanner.PlanDhcp(a), dryRun); }
        case "revert":
        {
            // The pre-apply snapshot lives in the service's store; there is no in-process equivalent.
            if (!(OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())) return Fail("revert needs the NetPaw service (install the MSI); the pre-apply snapshot is kept by the service");
            return ReportChange(ServiceChange.Send(ServiceChange.RevertLastApply().WithConfirm(confirmSeconds)));
        }
        case "confirm":
        {
            // G4: closes the window the service armed for an apply with --confirm (or by policy); the adapter is only needed when two are armed.
            if (!(OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())) return Fail("confirm needs the NetPaw service; it keeps the commit-confirm window");
            var req = adapterName is not null ? ServiceChange.Confirm(svc.ResolveAdapter(adapterName)) : ServiceChange.Confirm();
            var res = ServiceChange.Send(req);
            if (res.Report is not { } kept) return Fail(res.Error ?? "the NetPaw service did not answer");
            Console.WriteLine($"kept: {kept.Title} on {kept.Adapter} stays; the service will not revert it");
            return 0;
        }
        case "renew": { var a = svc.ResolveAdapter(adapterName); svc.Require(Capability.Dhcp); return Run(svc, ServiceChange.Renew(a), NetPaw.Connectivity.Advisor.PlanRenew(a), dryRun); }
        case "release": { var a = svc.ResolveAdapter(adapterName); return Run(svc, ServiceChange.Release(a), NetPaw.Connectivity.Advisor.PlanRelease(a), dryRun); }
        case "reset": { var a = svc.ResolveAdapter(adapterName); return Run(svc, ServiceChange.ResetAdapter(a), ApplyPlanner.PlanResetAdapter(a), dryRun); }
        case "prefer": { var all = svc.GetAdapters(); var a = svc.ResolveAdapter(adapterName, all); return Run(svc, ServiceChange.Prefer(a), NetPaw.Connectivity.Advisor.PlanPrefer(a, all), dryRun); }
        case "verify":
        {
            var p = Need(svc, argv, 1);
            var live = adapterName is not null ? svc.ResolveAdapter(adapterName) : svc.AdapterFor(p);
            var diffs = ApplyVerifier.Compare(p, live);
            Console.WriteLine(diffs.Count == 0 ? $"{live.Name} matches '{p.Name}'" : string.Join("\n", diffs.Select(d => "- " + d)));
            return diffs.Count == 0 ? 0 : 1;
        }
        case "advise":
        {
            var adapter = svc.ResolveAdapter(adapterName);
            var snap = new NetPaw.Connectivity.ConnectivityChecker(new NetPaw.Connectivity.NetworkProbe()).Check(adapter, svc.Settings.Checks).GetAwaiter().GetResult();
            Console.WriteLine($"{adapter.Name}: {NetPaw.Connectivity.Snapshot.Describe(snap.State)}");
            var adv = NetPaw.Connectivity.Advisor.Analyze(snap, svc.GetAdapters());
            if (adv.Count == 0) { Console.WriteLine("no findings"); return 0; }
            foreach (var x in adv) Console.WriteLine($"[{x.Severity}] {x.Title} — {x.Text}{(x.CanRenew ? "  (a DHCP renew may fix this: netpaw-cli renew)" : "")}{(x.Repair != NetPaw.Connectivity.RepairKind.None ? $"  (fix: netpaw-cli {x.Repair.ToString().ToLowerInvariant()} -a \"{x.RepairAdapter}\")" : "")}");
            return adv.Any(x => x.Severity == NetPaw.Connectivity.AdvisorySeverity.Error) ? 1 : 0;
        }
        case "check":
        {
            if (argv.Count < 2 || !NetPaw.Connectivity.PortCheck.TryParse(argv[1], out var host, out var port)) return Fail("check needs host:port, e.g. 10.0.0.5:443 or nas.corp:22");
            var r = NetPaw.Connectivity.PortCheck.Run(new NetPaw.Connectivity.NetworkProbe(), host, port, int.TryParse(timeoutOpt, out var t) ? t : 2000).GetAwaiter().GetResult();
            Console.WriteLine(r.Text);
            return r.ExitCode;
        }
        case "diag":
        {
            var now = DateTimeOffset.Now;
            var path = argv.Count > 1 ? argv[1] : Path.Combine(Environment.CurrentDirectory, NetPaw.Diagnostics.Bundle.DefaultName(Environment.MachineName, now));
            var entries = NetPaw.Diagnostics.Bundle.Write(path, svc.Runner, svc.Store, svc.GetAdapters(), svc.Settings, typeof(NetPawService).Assembly.GetName().Version?.ToString(3) ?? "0", Environment.MachineName, now);
            Console.WriteLine($"{path}\n  {string.Join("\n  ", entries)}");
            return 0;
        }
        case "stuck":
        {
            svc.Require(Capability.IntentWatch);
            var table = OperatingSystem.IsWindows() ? new NetPaw.Net.IpHelperTcpTable() : (NetPaw.Net.ITcpTable)new NetPaw.Net.NullTcpTable();
            var watcher = new NetPaw.Connectivity.IntentWatcher(Environment.ProcessId, pid => { try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch (Exception) { return null; } });
            var first = table.SynSent();
            if (Flag("--raw")) { Console.WriteLine($"{first.Count} syn_sent row(s):"); foreach (var r in first) Console.WriteLine($"  {r.Local}:{r.LocalPort} -> {r.Remote}:{r.Port} pid {r.Pid}"); }
            watcher.Sample(first, DateTimeOffset.Now); Thread.Sleep(2000);
            var now = DateTimeOffset.Now; var stuck = watcher.Sample(table.SynSent(), now);
            if (stuck.Count == 0) { Console.WriteLine("nothing is waiting on an unanswered connection right now"); return 0; }
            var work = svc.ResolveAdapter(adapterName); var arp = new NetPaw.Arp.WindowsArpProvider().ReadCache();
            foreach (var (e, since) in stuck)
            {
                var t = watcher.Describe(e, since, work, arp, svc.Profiles, svc.Presets, svc.Settings.ReachDefaultPrefix);
                var adv = NetPaw.Connectivity.Advisor.FromStuck(t, now);
                Console.WriteLine($"{adv.Title}\n  {adv.Text}{(adv.Repair == NetPaw.Connectivity.RepairKind.Reach ? $"\n  try: netpaw-cli reach {t.Remote}" : "")}");
            }
            return 1;
        }
        case "wake":
        {
            if (argv.Count < 2 || !NetPaw.Net.WakeOnLan.TryParseMac(argv[1], out _)) return Fail("wake needs a MAC address, e.g. wake 02:00:00:2f:f7:33 [10.0.0.0/24]");
            NetPaw.Model.IpAddr? subnet = argv.Count > 2 && NetPaw.Net.IpMath.TryParseCidr(argv[2], out var sn) ? sn : null;
            NetPaw.Net.WakeOnLan.Wake(new NetPaw.Net.UdpWol(), argv[1], subnet).GetAwaiter().GetResult();
            Console.WriteLine($"magic packet sent to {argv[1]} via {string.Join(", ", NetPaw.Net.WakeOnLan.Targets(subnet))} (same segment only)");
            return 0;
        }
        case "routes":
        {
            var all = svc.GetAdapters();
            foreach (var r in NetPaw.Planning.RouteTable.ReadAll(svc.Runner).OrderBy(r => r.Prefix == "0.0.0.0/0" ? 0 : 1).ThenBy(r => r.Prefix))
                Console.WriteLine($"{r.Prefix,-20} {r.Gateway ?? "on-link",-16} {all.FirstOrDefault(a => a.Index == r.InterfaceIndex)?.Name ?? r.InterfaceName,-24} {r.Metric,5}  {r.Type}");
            return 0;
        }
        case "diagnose":
        {
            if (argv.Count < 2) return Fail("diagnose needs an IPv4 target, e.g. 192.168.0.20 or 192.168.0.20:445");
            var via = Opt("--via");
            var spec = argv[1]; int? port = null; var host = spec;
            if (NetPaw.Connectivity.PortCheck.TryParse(spec, out var h2, out var p2)) { host = h2; port = p2; }
            if (!NetPaw.Net.IpMath.IsIPv4(host)) return Fail("diagnose takes an IPv4 address (resolve names first: the question is the path, not DNS)");
            if (via is not null && !NetPaw.Net.IpMath.IsIPv4(via)) return Fail("--via takes the router's IPv4 address in the target's network");
            var adapter = svc.ResolveAdapter(adapterName);
            var sources = adapter.Addresses.Where(a => !a.Address.StartsWith("169.254.")).ToList();
            if (sources.Count == 0) return Fail($"{adapter.Name} has no IPv4 address");
            Console.Error.WriteLine($"diagnosing {host}{(port is { } pp ? ":" + pp : "")} from {sources.Count} address(es) on {adapter.Name}{(via is null ? " (no --via: router policy and target return path cannot be told apart)" : $", far side {via}")}…");
            var routes = NetPaw.Planning.RouteTable.ReadAll(svc.Runner);
            var prober = new NetPaw.Connectivity.WindowsSourceProber(new NetPaw.Arp.WindowsArpProvider());
            var progress = new Progress<NetPaw.Connectivity.DiagStep>(st => Console.WriteLine($"{st.Source,-16} {st.Check,-13} {(st.Ok switch { true => "ok  ", false => "FAIL", _ => "-   " })} {st.Detail}"));
            var rep = NetPaw.Connectivity.PathDiagnosis.Run(host, port, adapter, sources, routes, via, prober, progress: progress).GetAwaiter().GetResult();
            Console.WriteLine();
            foreach (var l in rep.Conclusions) Console.WriteLine(l);
            return rep.AnyReachable && rep.Sources.All(x => x.Verdict is NetPaw.Connectivity.DiagVerdict.Reachable or NetPaw.Connectivity.DiagVerdict.IcmpFiltered) ? 0 : 1;
        }
        case "trace":
        {
            if (argv.Count < 2) return Fail("trace needs a host or address");
            var max = int.TryParse(Opt("--max"), out var m) ? m : 30;
            var r = NetPaw.Connectivity.Trace.Run(new NetPaw.Connectivity.NetworkProbe(), argv[1], max,
                progress: new Progress<NetPaw.Connectivity.Hop>(h => Console.WriteLine($"{h.Ttl,3}  {h.Address ?? "*",-18} {h.MsText}"))).GetAwaiter().GetResult();
            Console.WriteLine(r.Summary);
            return r.Reached ? 0 : 1;
        }
        case "reach":
        {
            if (argv.Count < 2) return Fail("reach needs an address");
            var adapter = svc.ResolveAdapter(adapterName);
            var d = svc.ResolveReach(argv[1], adapter);
            Console.WriteLine(d.Explanation);
            if (d.Kind is ReachKind.Invalid) return 2;
            if (d.Kind is ReachKind.AlreadyReachable) return 0;
            if (!dryRun && OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())
                return ReportChange(ServiceChange.Send(ServiceChange.For(d, adapter, replace || !svc.Settings.ReachAsSecondary).WithConfirm(confirmSeconds)));
            if (!dryRun && confirmSeconds is > 0) return Fail(ConfirmNeedsService);
            var (plan, outcome) = svc.Reach(d, adapter, dryRun, replace ? true : null);
            return Report(plan, outcome, dryRun);
        }
        case "preset":
        {
            if (argv.Count >= 3 && argv[1] == "apply")
            {
                var q = argv[2];
                var hit = svc.Presets.FirstOrDefault(p => string.Equals(p.Key, q, StringComparison.OrdinalIgnoreCase)) ?? PresetLibrary.Search(svc.Presets, q).ToList() switch
                {
                    [var one] => one,
                    [] => null,
                    var many => throw new InvalidOperationException("ambiguous, matches: " + string.Join(", ", many.Select(p => p.Key))),
                };
                if (hit is null) return Fail($"no preset matches '{q}'");
                var adapter = svc.ResolveAdapter(adapterName);
                var d = svc.ResolvePreset(hit, adapter);
                Console.WriteLine(d.Explanation);
                if (d.Kind is ReachKind.AlreadyReachable) return 0;
                if (!dryRun && OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())
                    return ReportChange(ServiceChange.Send(ServiceChange.For(d, adapter, replace || !svc.Settings.ReachAsSecondary).WithConfirm(confirmSeconds)));
                if (!dryRun && confirmSeconds is > 0) return Fail(ConfirmNeedsService);
                var (plan, outcome) = svc.ApplyPreset(hit, adapter, dryRun, replace ? true : null);
                return Report(plan, outcome, dryRun);
            }
            foreach (var p in PresetLibrary.Search(svc.Presets, argv.Count > 1 ? argv[1] : ""))
                Console.WriteLine($"{p.Key,-48} {p.Ip}/{p.Prefix,-18} {p.Note}");
            return 0;
        }
        case "capture":
        {
            if (argv.Count < 2) return Fail("capture needs a profile name");
            var adapter = svc.ResolveAdapter(adapterName);
            var p = svc.Capture(argv[1], adapter);
            var existing = svc.Profiles.FindIndex(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) { p.Id = svc.Profiles[existing].Id; svc.Profiles[existing] = p; } else svc.Profiles.Add(p);
            svc.SaveProfiles();
            Console.WriteLine($"saved '{p.Name}': {p.Summary()} on {adapter.Name}");
            return 0;
        }
        case "temp":
            foreach (var t in svc.TempAddresses) Console.WriteLine($"{t.Adapter,-20} {t.Address,-20} {t.Reason,-30} {t.AddedAt:HH:mm}");
            return 0;
        case "clear-temp":
        {
            // The service keeps its own list (a reach through it); this process keeps the one of an elevated or portable run. Clear both.
            var viaService = 0;
            if (OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())
            {
                viaService = ReportChange(ServiceChange.Send(ServiceChange.ClearTemp()));
                if (svc.TempAddresses.Count == 0 || viaService != 0) return viaService;
            }
            var o = svc.ClearTemp();
            Console.WriteLine(o is null ? "nothing to clear" : o.Success ? "cleared" : "some removals failed — see log");
            return o is null || o.Success ? 0 : 1;
        }
        case "vlan":
        {
            if (argv.Count < 2) return Fail("vlan needs an adapter name");
            var adapter = svc.ResolveAdapter(argv[1]);
            var v = svc.Vlan.Query(adapter.Name);
            if (argv.Count == 2) { Console.WriteLine(v.Capable ? $"{adapter.Name}: VLAN id {v.VlanId?.ToString() ?? "?"} (driver exposes VlanID)" : $"{adapter.Name}: driver exposes no VlanID property — cannot tag from the OS side{(v.Source is null ? "" : "; " + v.Source)}"); return v.Capable ? 0 : 3; }
            if (!v.Capable) { Fail($"{adapter.Name} is not VLAN capable"); return 3; }
            if (!int.TryParse(argv[2], out var id) || id is < 0 or > 4094) return Fail("VLAN id must be 0..4094");
            var plan = new ApplyPlan { Title = $"vlan {id}", Adapter = adapter.Name };
            plan.Steps.Add(ApplyPlanner.VlanStep(adapter.Name, id));
            return RunLocal(svc, plan, dryRun);
        }
        case "repo":
        {
            var sub = argv.Count > 1 ? argv[1].ToLowerInvariant() : "list";
            switch (sub)
            {
                case "list":
                    if (svc.RepoStates.Count == 0) { Console.WriteLine("no repositories configured — try: netpaw-cli repo add https://raw.githubusercontent.com/smol-kitten/netpaw/main/packs/community/index.json"); return 0; }
                    foreach (var st in svc.RepoStates)
                        Console.WriteLine($"{st.Repo.Url}\n    {st.Name,-20} {st.Trust,-13} {st.Count,4} entries  {(st.Fetched is { } f ? "synced " + f.ToString("yyyy-MM-dd HH:mm") : "never synced")}{(st.Repo.FromPolicy ? "  [policy]" : "")}{(st.Repo.Pinned ? "  key " + st.Repo.KeyId : "")}{(st.Error is null ? "" : "\n    ! " + st.Error)}");
                    return 0;
                case "add": if (argv.Count < 3) return Fail("repo add needs a URL"); svc.AddRepo(argv[2]); Console.WriteLine("added; run: netpaw-cli repo sync"); return 0;
                case "remove": if (argv.Count < 3) return Fail("repo remove needs a URL"); svc.RemoveRepo(argv[2]); Console.WriteLine("removed"); return 0;
                case "sync":
                {
                    var states = svc.SyncRepos().GetAwaiter().GetResult();
                    foreach (var st in states) Console.WriteLine($"{(st.Pack is null ? "FAIL" : "ok  ")} {st.Name,-20} {st.Trust,-13} {st.Count,4} entries{(st.Error is null ? "" : "  — " + st.Error)}");
                    return states.All(s => s.Pack is not null) ? 0 : 1;
                }
                case "search":
                {
                    var q = argv.Count > 2 ? argv[2] : "";
                    foreach (var pr in PresetLibrary.Search(svc.Presets, q).Where(p => p.Source is not null)) Console.WriteLine($"preset   {pr.Key,-44} {pr.Ip}/{pr.Prefix,-16} [{pr.Source}]");
                    foreach (var p in svc.RepoProfiles.Where(p => q.Length == 0 || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))) Console.WriteLine($"profile  {p.Name,-44} {p.Summary(),-20} [{p.Source}]");
                    return 0;
                }
                default: return Fail("repo: list | add | remove | sync | search");
            }
        }
        case "pack":
        {
            if (argv.Count < 3) return Fail("pack: keygen <dir> | sign <index.json> <private.pem> | verify <index.json> [pubkey] | build <presets.json> <index.json>");
            switch (argv[1].ToLowerInvariant())
            {
                case "keygen":
                {
                    var key = PackSigner.Generate();
                    Directory.CreateDirectory(argv[2]);
                    File.WriteAllText(Path.Combine(argv[2], "private.pem"), key.PrivateKeyPem);
                    File.WriteAllText(Path.Combine(argv[2], "public.txt"), key.PublicKeyBase64);
                    Console.WriteLine($"keyId {key.KeyId}\npublic {key.PublicKeyBase64}\nprivate.pem written to {argv[2]} — keep it out of the repo");
                    return 0;
                }
                case "sign":
                {
                    if (argv.Count < 4) return Fail("pack sign <index.json> <private.pem>");
                    var pack = PackJson.Parse(File.ReadAllText(argv[2]));
                    pack.Updated = DateTime.UtcNow.ToString("yyyy-MM-dd");
                    PackSigner.Sign(pack, File.ReadAllText(argv[3]));
                    File.WriteAllText(argv[2], PackJson.Serialize(pack) + "\n");
                    Console.WriteLine($"signed {pack.Entries.Count} entries with key {pack.Signature!.KeyId}");
                    return 0;
                }
                case "verify":
                {
                    var pack = PackJson.Parse(File.ReadAllText(argv[2]));
                    var bad = PackJson.VerifyHashes(pack);
                    var invalid = pack.Entries.Where(e => string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Vendor) || (e.Kind == "preset" && !NetPaw.Net.IpMath.IsIPv4(e.Ip)) || (e.Kind == "profile" && (e.Profile is null || e.Profile.Validate().Count > 0))).Select(e => e.Id).ToList();
                    var dup = pack.Entries.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                    Console.WriteLine($"{pack.Name}: {pack.Entries.Count} entries, {pack.Entries.Count(e => e.Sha256 is not null)} hashed, {(pack.Signature is null ? "unsigned" : "signed by " + pack.Signature.KeyId)}");
                    if (bad.Count > 0) Console.WriteLine("hash mismatch: " + string.Join(", ", bad));
                    if (invalid.Count > 0) Console.WriteLine("invalid entries: " + string.Join(", ", invalid));
                    if (dup.Count > 0) Console.WriteLine("duplicate ids: " + string.Join(", ", dup));
                    var sigOk = argv.Count > 3 ? PackSigner.Verify(pack, argv[3]) : (bool?)null;
                    if (sigOk is { } so) Console.WriteLine(so ? "signature OK" : "signature INVALID");
                    return bad.Count == 0 && invalid.Count == 0 && dup.Count == 0 && sigOk != false ? 0 : 1;
                }
                case "build":
                {
                    if (argv.Count < 4) return Fail("pack build <presets.json> <index.json> [--name N]");
                    var name = Opt("--name") ?? "pack";
                    var presets = System.Text.Json.JsonSerializer.Deserialize<List<Preset>>(File.ReadAllText(argv[2]), new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? [];
                    var pack = File.Exists(argv[3]) ? PackJson.Parse(File.ReadAllText(argv[3])) : new Pack { Name = name };
                    foreach (var pr in presets)
                    {
                        var id = (pr.Vendor + "-" + pr.Model).ToLowerInvariant().Replace(" ", "-").Replace("/", "-");
                        pack.Entries.RemoveAll(e => e.Id == id);
                        pack.Entries.Add(new PackEntry { Id = id, Vendor = pr.Vendor, Model = pr.Model, Kind = "preset", Ip = pr.Ip, Prefix = pr.Prefix, HostIp = pr.HostIp, Note = pr.Note, Url = pr.Url });
                    }
                    pack.Entries = pack.Entries.OrderBy(e => e.Kind == "profile").ThenBy(e => e.Vendor).ThenBy(e => e.Model).ToList();
                    pack.RawEntries = null; // the model is now the source of truth; hashes and the later signature cover what Serialize writes
                    PackJson.StampHashes(pack); pack.Signature = null;
                    File.WriteAllText(argv[3], PackJson.Serialize(pack) + "\n");
                    Console.WriteLine($"{argv[3]}: {pack.Entries.Count} entries (unsigned — run pack sign)");
                    return 0;
                }
                default: return Fail("pack: keygen | sign | verify | build");
            }
        }
        case "telemetry":
        {
            // Operator tool: mints the project ingest token once. The token is a CI secret; end users never adopt.
            if (argv.Count < 2 || argv[1] != "adopt") return Fail("telemetry adopt [--endpoint URL] [--project netpaw]");
            var endpoint = Opt("--endpoint"); if (endpoint is null) return Fail("telemetry adopt needs --endpoint <https://hub>");
            var project = Opt("--project") ?? "netpaw";
            var version = typeof(NetPawService).Assembly.GetName().Version?.ToString(3) ?? "0";
            var req = NetPaw.Telemetry.TelemetryClient.RequestAdoption(endpoint, project, version).GetAwaiter().GetResult();
            Console.WriteLine($"Confirm code  {req.Code}  in Workflow Manager → Adoptions (repo smol-kitten/netpaw) within 10 minutes. Waiting…");
            var token = NetPaw.Telemetry.TelemetryClient.WaitForToken(endpoint, req, st => Console.Error.WriteLine("  " + st)).GetAwaiter().GetResult();
            if (token is null) return Fail("not confirmed (rejected or expired) — run again");
            Console.WriteLine(token);
            Console.WriteLine("Store it as the GitHub secret NETPAW_TELEMETRY_TOKEN; the next tag build then ships NetPaw-<ver>-telemetry.msi.");
            return 0;
        }
        case "scan":
        {
            var all = Flag("--all"); var keep = Flag("--keep"); var noDhcp = Flag("--no-dhcp"); var repos = Flag("--repos");
            var adapter = svc.ResolveAdapter(adapterName);
            svc.Require(Capability.Scan);
            if (!IsElevated()) return Fail("scan applies profiles; run from an elevated prompt");
            var original = svc.Snapshot("scan-original", adapter);
            var checks = new NetPaw.Connectivity.CheckSettings { Enabled = true, InternetTargets = svc.Settings.Checks.InternetTargets, DnsCheckHost = svc.Settings.Checks.DnsCheckHost };
            var checker = new NetPaw.Connectivity.ConnectivityChecker(new NetPaw.Connectivity.NetworkProbe());
            var scanner = new NetPaw.Scan.NetworkScanner(async (p, ct) =>
            {
                if (!svc.Apply(svc.PlanProfile(p, adapter)).Success) return NetPaw.Connectivity.Snapshot.NotApplied(adapter);   // not applied: nothing to measure
                var deadline = DateTime.UtcNow.AddSeconds(p.Dhcp ? 12 : 2); NetPaw.Adapters.AdapterInfo live;
                do { await Task.Delay(1000, ct); live = svc.GetAdapters().First(a => a.Name == adapter.Name); }
                while (DateTime.UtcNow < deadline && (!live.Up || live.Addresses.All(a => a.Address.StartsWith("169.254."))));
                return await checker.Check(live, checks, ct);
            });
            var cands = NetPaw.Scan.NetworkScanner.Candidates(svc.Profiles, adapter, !noDhcp && svc.Allowed(Capability.Dhcp), repos ? svc.RepoProfiles : null);
            Console.WriteLine($"{cands.Count} candidate(s) on {adapter.Name}");
            var progress = new Progress<NetPaw.Scan.ScanProgress>(pr => { if (pr.Result is { } r) Console.WriteLine($"  {r.Candidate.Name,-28} {r.Verdict,-22} score {r.Score,2}"); else Console.Write($"  trying {pr.Candidate.Name}…\r"); });
            var results = scanner.Run(cands, all ? NetPaw.Scan.ScanMode.RankAll : NetPaw.Scan.ScanMode.FirstWorking, progress).GetAwaiter().GetResult();
            Console.WriteLine("\nranking:");
            foreach (var r in results) Console.WriteLine($"  {r.Score,2}  {r.Candidate.Name,-28} {r.Verdict}");
            var best = results.FirstOrDefault(r => r.Working);
            var live = svc.GetAdapters().First(a => a.Name == adapter.Name);
            if (keep && best is not null) { svc.Apply(svc.PlanProfile(best.Candidate, live)); Console.WriteLine($"kept '{best.Candidate.Name}'"); }
            else { svc.Apply(svc.PlanProfile(original, live)); Console.WriteLine(best is null ? "nothing worked; previous configuration restored" : $"best: '{best.Candidate.Name}' — previous configuration restored (use --keep to apply the winner)"); }
            return best is null ? 1 : 0;
        }
        case "arp":
        {
            var check = Flag("--check"); var sweep = Flag("--sweep");
            var adapter = svc.ResolveAdapter(adapterName);
            var arp = new NetPaw.Arp.WindowsArpProvider();
            var adapters = svc.GetAdapters();
            var bundles = NetPaw.Arp.ArpTable.Bundle(arp.ReadCache(), adapters);
            if (check || sweep)
            {
                var own = adapter.Addresses.FirstOrDefault(a => !a.Address.StartsWith("169.254.")) ?? throw new InvalidOperationException("adapter has no usable address");
                var targets = sweep ? NetPaw.Arp.ArpTable.SweepTargets(own).ToList() : bundles.SelectMany(b => b.Hosts.Select(h => h.Ip)).Distinct().ToList();
                Console.Error.WriteLine($"{(sweep ? "sweeping" : "re-checking")} {targets.Count} address(es) on {own.Network}/{own.PrefixLength}…");
                var alive = NetPaw.Arp.ArpReachability.Check(arp, targets, own.Address).GetAwaiter().GetResult();
                bundles = NetPaw.Arp.ArpTable.Bundle(alive, [adapter]);
            }
            foreach (var b in bundles)
            {
                Console.WriteLine($"{b.Cidr}  ({b.Adapter ?? "-"}{(b.OwnAddress is null ? "" : ", you are " + b.OwnAddress)})");
                foreach (var h in b.Hosts) Console.WriteLine($"  {h.Ip,-16} {h.Mac,-18} {h.Kind,-8} {(h.Alive is null ? "" : h.Alive == true ? $"alive {h.Ms} ms" : "silent")}");
            }
            return 0;
        }
        case "switch":
        {
            var secs = int.TryParse(Opt("--seconds"), out var sec) ? sec : 35;
            var adapter = svc.ResolveAdapter(adapterName);
            svc.Require(Capability.Capture);
            Console.Error.WriteLine($"listening for LLDP/CDP on {adapter.Name} for {secs} s{(IsElevated() ? "" : " (through the NetPaw service)")}…");
            var (found, err) = NetPaw.Discovery.SwitchListen.Run(adapter.Name, adapter.Mac, secs, IsElevated(), null, svc.Store.Log).GetAwaiter().GetResult();
            if (err is not null) return Fail(err);
            if (found.Count == 0) { Console.WriteLine("no LLDP/CDP announcement seen"); return 1; }
            foreach (var n in found)
            {
                Console.WriteLine($"{n.Protocol}: {n.Headline}");
                foreach (var (k, v) in new[] { ("port description", n.PortDescription), ("management", n.ManagementAddress), ("system", n.SystemDescription), ("capabilities", string.Join(", ", n.Capabilities)), ("chassis", n.ChassisId) })
                    if (!string.IsNullOrEmpty(v)) Console.WriteLine($"  {k,-18} {v}");
            }
            return 0;
        }
        case "find-routers":
        {
            var adapter = svc.ResolveAdapter(adapterName);
            svc.Require(Capability.TempAddresses); svc.Require(Capability.Scan);
            if (!IsElevated()) return Fail("find-routers adds temporary addresses; run from an elevated prompt");
            var arp = new NetPaw.Arp.WindowsArpProvider();
            var force = Flag("--force");
            if (NetPawService.BorrowDropsLease(adapter) && !force) return Fail($"{adapter.Name} has a working DHCP lease; probing replaces it per subnet (connection drops). Apply a static profile first, or pass --force to accept the disruption.");
            var (add, remove) = svc.Borrower(adapter, force);
            var finder = new NetPaw.Arp.RouterFinder(add, remove, arp);
            var cands = NetPaw.Arp.RouterFinder.Candidates(svc.Presets);
            Console.Error.WriteLine($"probing {cands.Count} common subnets on {adapter.Name}…");
            var prog = new Progress<(int Index, int Total, NetPaw.Arp.RouterCandidate Candidate, NetPaw.Arp.RouterHit? Hit)>(p => { if (p.Hit is { } h) Console.WriteLine($"  {h.Candidate.Cidr,-18} {h.Ip,-16} {h.Mac,-18} {h.Ms,4} ms  {string.Join(", ", h.Vendors)}"); });
            var hits = finder.Find(cands, svc.GetAdapters(), adapter.Name, prog).GetAwaiter().GetResult();
            Console.WriteLine(hits.Count == 0 ? "no router answered in the common subnets" : $"{hits.Count} responder(s)");
            return hits.Count == 0 ? 1 : 0;
        }
        case "incidents":
        {
            var n = int.TryParse(Opt("-n"), out var k) ? k : 30;
            var log = new NetPaw.Connectivity.IncidentLog(svc.Store.IncidentsFile);
            var items = log.Read(n);
            if (items.Count == 0) { Console.WriteLine(svc.Settings.Repair.IncidentLog ? "no incidents recorded" : "incident log is off (Settings → Incident log)"); return 0; }
            foreach (var i in items) Console.WriteLine(i);
            return 0;
        }
        case "update" when source is not null:
        {
            if (!string.Equals(source, "catwinget", StringComparison.OrdinalIgnoreCase)) return Fail("the only update source is catwinget");
            var channel = string.Equals(channelOpt, "prerelease", StringComparison.OrdinalIgnoreCase) ? NetPaw.Updates.CatWingetSource.PrereleaseChannel : NetPaw.Updates.CatWingetSource.StableChannel;
            var current = typeof(Program).Assembly.GetName().Version is { } cv ? new Version(cv.Major, Math.Max(0, cv.Minor), Math.Max(0, cv.Build)) : new Version(0, 0, 0);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
            var manifest = NetPaw.Updates.CatWingetSource.Download(NetPaw.Updates.CatWingetSource.ManifestUrl(NetPaw.Updates.CatWingetSource.PackageId), async (url, ct) =>
            {
                using var resp = await http.GetAsync(url, ct);
                var status = (int)resp.StatusCode;
                return new NetPaw.Updates.HttpAnswer(status, resp.Headers.Location?.ToString(), status == 200 ? await resp.Content.ReadAsByteArrayAsync(ct) : []);
            }, 4 * 1024 * 1024).GetAwaiter().GetResult();
            if (manifest.Result is null) return Fail("source unreachable: " + manifest.Reason);
            var r = NetPaw.Updates.CatWingetSource.Resolve(System.Text.Encoding.UTF8.GetString(manifest.Result.Body), current, channel, allowDowngrade);
            Console.WriteLine($"installed  {current.ToString(3)}");
            if (!r.Ok) { Console.WriteLine($"available  none ({r.Reason})"); return checkOnly ? 0 : 3; }
            Console.WriteLine($"available  {r.Update!.Version.ToString(3)} ({channel})  {r.Update.ReleaseNotesUrl}");
            if (checkOnly) return 0;
            if (!(OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())) return Fail("installing needs the NetPaw service (install the MSI); the service resolves, verifies and installs the file itself");
            Console.Error.WriteLine("asking the NetPaw service to install (it downloads and verifies the file itself; this process sends only the channel and the version shown)…");
            return ReportChange(ServiceChange.Send(ServiceChange.InstallUpdate(r.Update.Version.ToString(3), channel, allowDowngrade), 30_000));
        }
        case "update" when argv.Count >= 3 && argv[1] == "verify":
        {
            // The tray's gate, from the command line: CI runs it on the real signed MSI (the fixtures only cover a
            // tiny one), and anyone can check a download with it. Exit 0 = verified, 1 = not.
            var rootFile = Opt("--root");
            var roots = rootFile is null ? NetPaw.Updates.UpdateTrust.PinnedRoots
                : [System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(rootFile)];
            var bytes = File.ReadAllBytes(argv[2]);
            var check = argv.Count >= 4
                ? NetPaw.Updates.UpdateTrust.Verify(bytes, Path.GetFileName(argv[2]), File.ReadAllText(argv[3]), roots)
                : NetPaw.Updates.MsiAuthenticode.Verify(bytes, roots, NetPaw.Updates.UpdateTrust.Intermediates);
            Console.WriteLine(check.Ok ? $"verified: signed by {check.Signer}, timestamp {check.Timestamp:u}" : $"NOT verified: {check.Reason}");
            return check.Ok ? 0 : 1;
        }
        case "where":
            Console.WriteLine(svc.Store.Directory);
            Console.WriteLine(svc.Machine.Directory + "  (managed, read-only)");
            return 0;
        case "export":
        {
            if (argv.Count < 2) return Fail("export needs a file name");
            var managedOnly = Flag("--managed");
            var list = (managedOnly ? svc.Profiles : svc.UserProfiles).Where(p => !p.Temporary).Select(p => { var c = p.Clone(); if (managedOnly) { c.Id = ""; c.Hotkey = null; } return c; }).ToList();
            File.WriteAllText(argv[1], System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            Console.WriteLine($"wrote {list.Count} profile(s) to {argv[1]}{(managedOnly ? " — drop it into " + svc.Machine.Directory + " on target machines" : "")}");
            return 0;
        }
        case "import":
        {
            if (argv.Count < 2) return Fail("import needs a file name");
            var incoming = System.Text.Json.JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(argv[1]), new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            var n = 0;
            foreach (var p in incoming)
            {
                var errs = p.Validate(); if (errs.Count > 0) { Console.Error.WriteLine($"skip '{p.Name}': {string.Join("; ", errs)}"); continue; }
                var i = svc.Profiles.FindIndex(x => !x.Managed && string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) { p.Id = svc.Profiles[i].Id; svc.Profiles[i] = p; } else svc.Profiles.Add(p);
                n++;
            }
            svc.SaveProfiles();
            Console.WriteLine($"imported {n} profile(s)");
            return 0;
        }
        case "policy":
        {
            var pol = svc.Policy;
            if (!pol.Any) { Console.WriteLine("no machine policy set"); return 0; }
            foreach (var k in Policy.Keys)
            {
                var v = k switch
                {
                    "WorkAdapter" => pol.WorkAdapter, "PanelHotkey" => pol.PanelHotkey, "ConfirmBeforeApply" => pol.ConfirmBeforeApply?.ToString(),
                    "RepoUrls" => string.Join(" ", pol.RepoUrls), "AllowUserProfiles" => pol.AllowUserProfiles.ToString(), "AllowUserRepos" => pol.AllowUserRepos.ToString(),
                    "AllowReach" => pol.AllowReach.ToString(), "AllowTempAddresses" => pol.AllowTempAddresses.ToString(), "AllowDhcp" => pol.AllowDhcp.ToString(), "AllowUnsignedRepos" => pol.AllowUnsignedRepos.ToString(),
                    "AllowTelemetry" => pol.AllowTelemetry.ToString(), "AllowAutoSwitch" => pol.AllowAutoSwitch.ToString(), "AllowScan" => pol.AllowScan.ToString(), "AllowCapture" => pol.AllowCapture.ToString(), "AllowUpdateCheck" => pol.AllowUpdateCheck.ToString(), "AllowCatWingetUpdate" => pol.AllowCatWingetUpdate.ToString(),
                    "CommitConfirmMinSeconds" => pol.CommitConfirmMinSeconds?.ToString(), _ => pol.AllowIntentWatch.ToString(),
                };
                Console.WriteLine($"{k,-20} {v,-40} {(pol.IsSet(k) ? "(policy)" : "(default)")}");
            }
            return 0;
        }
        default:
            return Fail($"unknown command '{argv[0]}'\n\n{Usage}");
    }
}
catch (DeniedByPolicyException ex) { Console.Error.WriteLine("netpaw: " + ex.Message); return 4; }
catch (InvalidOperationException ex) { return Fail(ex.Message); }

/// <summary>The profile named at argv[i], or an InvalidOperationException that lists the known profiles.</summary>
static Profile Need(NetPawService svc, List<string> argv, int i)
{
    if (argv.Count <= i) throw new InvalidOperationException("profile name required");
    return svc.FindProfile(argv[i]) ?? throw new InvalidOperationException($"no profile '{argv[i]}'. Known: {string.Join(", ", svc.Profiles.Select(p => p.Name))}");
}

/// <summary>Prints "netpaw: &lt;msg&gt;" to stderr and returns exit code 2 (usage or precondition error).</summary>
static int Fail(string msg) { Console.Error.WriteLine("netpaw: " + msg); return 2; }

// From v0.14 a change goes to the NetPaw service when one answers the pipe (the service re-plans from the
// intent and applies); otherwise it runs in-process, which needs an elevated prompt. A dry run only prints the
// local plan either way.
/// <summary>Runs one change: dry run prints the plan; a running service gets the intent; else in-process, which needs an elevated prompt.</summary>
static int Run(NetPawService svc, ServiceRequest request, ApplyPlan plan, bool dryRun)
{
    if (dryRun || plan.IsEmpty) return Report(plan, null, dryRun);
    if (OperatingSystem.IsWindows() && ServiceChange.ServiceAnswers())
        return ReportChange(ServiceChange.Send(request));
    // G4: the window lives in the service; an in-process apply could not revert on its own, so it is refused rather than silently unguarded.
    if (request.ConfirmSeconds is > 0) return Fail(ConfirmNeedsService);
    if (OperatingSystem.IsWindows() && !IsElevated())
        return Fail("changing adapter settings needs the NetPaw service (install the MSI) or an elevated prompt (run as Administrator)");
    return Report(plan, svc.ApplyAndVerify(plan), dryRun);
}

// VLAN tagging has no service intent (niche, driver-specific), so it stays an in-process, elevated change.
/// <summary>Runs a change that has no service intent (VLAN) in-process; refuses without elevation unless it is a dry run.</summary>
static int RunLocal(NetPawService svc, ApplyPlan plan, bool dryRun)
{
    if (!dryRun && !plan.IsEmpty && OperatingSystem.IsWindows() && !IsElevated())
        return Fail("changing adapter settings needs an elevated prompt (run as Administrator)");
    return Report(plan, dryRun ? null : svc.ApplyAndVerify(plan), dryRun);
}

/// <summary>Print a change the service applied, matching <see cref="Report"/>'s format and exit codes.</summary>
/// <summary>Prints a service-side ChangeResult (warnings, steps, verify diffs) and maps it to the exit code.</summary>
static int ReportChange(ChangeResult result)
{
    if (result.Report is not { } rep) { var code = Fail(result.Error ?? "the NetPaw service did not answer"); return result.DeniedByPolicy ? 4 : code; }
    foreach (var w in rep.Warnings) Console.WriteLine("warn: " + w);
    if (rep.Steps.Count == 0) { Console.WriteLine("(nothing to do)"); return 0; }
    foreach (var s in rep.Steps)
        Console.WriteLine($"[{(s.Ok ? "ok" : "FAIL")}] {s.Description}{(s.Ok || string.IsNullOrEmpty(s.Output) ? "" : " — " + s.Output.ReplaceLineEndings(" "))}");
    Console.WriteLine(rep.Success ? $"applied '{rep.Title}' on {rep.Adapter}" : "FAILED" + (rep.Aborted ? " (aborted at first critical step)" : ""));
    if (rep.VerifyDiffs.Count > 0) { Console.WriteLine("verify: Windows did not fully take the change — " + string.Join("; ", rep.VerifyDiffs) + "\n        try: netpaw-cli reset -a \"" + rep.Adapter + "\""); return 1; }
    // G4: the structured answer, not the warning text, says whether a safety net is in place.
    if (rep.ConfirmArmed == true) Console.WriteLine($"commit-confirm: the service reverts this in {rep.ConfirmSeconds} s, or sooner if the gateway and DNS stop answering, unless you run: netpaw-cli confirm -a \"{rep.Adapter}\"");
    if (rep.ConfirmArmed == false) { Console.WriteLine("commit-confirm: NOT armed — " + rep.ConfirmNotArmed); return 1; }
    return rep.Success ? 0 : 1;
}

/// <summary>Prints a plan and its in-process outcome (or the plan alone for a dry run) and maps it to the exit code.</summary>
static int Report(ApplyPlan plan, ApplyOutcome? outcome, bool dryRun)
{
    foreach (var w in plan.Warnings) Console.WriteLine("warn: " + w);
    if (dryRun || outcome is null)
    {
        Console.WriteLine(plan.IsEmpty ? "(nothing to do)" : $"plan '{plan.Title}' on '{plan.Adapter}':\n{plan}");
        return 0;
    }
    if (outcome.Results.Count == 0) { Console.WriteLine("(nothing to do)"); return 0; }
    foreach (var r in outcome.Results)
        Console.WriteLine($"[{(r.Ok ? "ok" : "FAIL")}] {r.Step.Description}{(r.Ok || string.IsNullOrEmpty(r.Output) ? "" : " — " + r.Output.ReplaceLineEndings(" "))}");
    Console.WriteLine(outcome.Success ? $"applied '{plan.Title}' on {plan.Adapter}" : "FAILED" + (outcome.Aborted ? " (aborted at first critical step)" : ""));
    if (outcome.VerifyDiffs.Count > 0) { Console.WriteLine("verify: Windows did not fully take the change — " + string.Join("; ", outcome.VerifyDiffs) + "\n        try: netpaw-cli reset -a \"" + plan.Adapter + "\""); return 1; }
    return outcome.Success ? 0 : 1;
}

/// <summary>True when the process token is in the Administrators role; always true off Windows (nothing to elevate).</summary>
static bool IsElevated()
{
    if (!OperatingSystem.IsWindows()) return true;
    using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}
