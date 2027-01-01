using NetPaw.Adapters;
using NetPaw.Ipc;
using NetPaw.Store;
using Xunit;

namespace NetPaw.Tests;

/// <summary>G9 (t-e38207): the service timer re-reads the tier policy every <see cref="IntentHandler.PolicyCheckPeriod"/>,
/// so a policy change is logged within 30 s even when no request comes.</summary>
public class PolicyCheckTests
{
    sealed class MutableSource : ITierPolicySource
    {
        public IReadOnlyDictionary<PolicyIntent, Tier> Overrides = new Dictionary<PolicyIntent, Tier>();
        public bool Valid = true;
        public string? Throw;
        public (IReadOnlyDictionary<PolicyIntent, Tier>, bool, string?) Read()
        {
            if (Throw is not null) throw new InvalidOperationException(Throw);
            if (!Valid) return (new Dictionary<PolicyIntent, Tier>(), false, "Tier.Dhcp = 'x' is not a tier name");
            return (Overrides, true, null);
        }
    }

    static (IntentHandler Handler, MutableSource Source, List<string> Log, Func<long, long> Advance) Make()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(dir, "service"));
        var svc = new NetPawService(new JsonStore(Path.Combine(dir, "service")), new FakeAdapters(Fx.Adapter(gw: "192.168.1.1")), new FakeVlan(false), new FakeRunner(),
            new MachineStore(Path.Combine(dir, "profiles.d")), () => PolicyReader.Read(new DictionaryPolicySource(new Dictionary<string, object>())));
        var log = new List<string>();
        var source = new MutableSource();
        long mono = 5_000_000;
        var policy = new PolicyTiers(source, Path.Combine(dir, "service", "policy.cache.json"), log.Add) { Monotonic = () => mono };
        var handler = new IntentHandler(svc, Path.Combine(dir, "service"), log.Add, settleMs: 0, policy: policy) { Monotonic = () => mono };
        return (handler, source, log, ms => mono += ms);
    }

    [Fact]
    public void A_policy_change_is_logged_by_the_tick_within_30_s_without_a_request()
    {
        var (h, src, log, advance) = Make();
        h.Tick();                                                            // first tick reads the policy: none, nothing logged
        Assert.DoesNotContain(log, l => l.StartsWith("policy "));
        src.Overrides = new Dictionary<PolicyIntent, Tier> { [PolicyIntent.Dhcp] = Tier.Admin };
        advance(10_000); h.Tick();                                           // 10 s: not due yet
        Assert.DoesNotContain(log, l => l.StartsWith("policy "));
        advance(21_000); h.Tick();                                           // 31 s after the first check: due
        Assert.Single(log, l => l.StartsWith("policy loaded: ") && l.Contains("\"Dhcp\":\"Admin\""));
        advance(2_000); h.Tick();                                            // the next tick reads nothing new
        advance(30_000); h.Tick();                                           // the next check: unchanged, logs nothing
        Assert.Single(log, l => l.StartsWith("policy "));
        src.Overrides = new Dictionary<PolicyIntent, Tier> { [PolicyIntent.Dhcp] = Tier.NetworkConfigOperators };
        advance(30_000); h.Tick();
        Assert.Single(log, l => l.StartsWith("policy changed: "));
    }

    [Fact]
    public void A_policy_that_stays_invalid_is_logged_once_not_once_per_check()
    {
        var (h, src, log, advance) = Make();
        src.Valid = false;
        for (var i = 0; i < 5; i++) { h.Tick(); advance(31_000); }          // five checks, 2.5 min
        Assert.Single(log, l => l.StartsWith("policy invalid: "));
        Assert.Single(log, l => l.Contains("no cache; using the default tier table"));
        src.Valid = true; src.Overrides = new Dictionary<PolicyIntent, Tier> { [PolicyIntent.Dhcp] = Tier.Admin };
        h.Tick(); advance(31_000);                                           // valid again: loaded, the cache is written
        src.Valid = false;
        for (var i = 0; i < 5; i++) { h.Tick(); advance(31_000); }          // broken again: now the cache applies
        Assert.Equal(2, log.Count(l => l.StartsWith("policy invalid: ")));   // once per broken spell
        Assert.Single(log, l => l.Contains("using the last-known-good cached policy"));
    }

    [Fact]
    public void A_policy_that_stays_invalid_gets_one_reminder_per_hour()
    {
        var (h, src, log, advance) = Make();
        src.Valid = false;
        h.Tick();                                                            // first check: reason + fallback
        for (var i = 0; i < 100; i++) { advance(31_000); h.Tick(); }        // 51 min: no reminder yet
        Assert.DoesNotContain(log, l => l.StartsWith("policy still "));
        for (var i = 0; i < 30; i++) { advance(31_000); h.Tick(); }         // past 1 h: one reminder
        var r = Assert.Single(log, l => l.StartsWith("policy still "));
        Assert.Contains("Tier.Dhcp", r);
        Assert.Contains("default tier table", r);
        Assert.Single(log, l => l.StartsWith("policy invalid: "));
        Assert.Equal(3, log.Count(l => l.StartsWith("policy ")));           // reason, fallback, one reminder
    }

    [Fact]
    public void A_check_that_keeps_throwing_is_logged_once_per_error()
    {
        var (h, src, log, advance) = Make();
        src.Throw = "registry gone";
        for (var i = 0; i < 4; i++) { h.Tick(); advance(31_000); }
        Assert.Single(log, l => l == "policy check failed: registry gone");
        src.Throw = "access denied";
        h.Tick(); advance(31_000);
        Assert.Single(log, l => l == "policy check failed: access denied");
        src.Throw = null; h.Tick(); advance(31_000);                         // recovers
        src.Throw = "registry gone"; h.Tick();                               // a new failure after a success logs again
        Assert.Equal(2, log.Count(l => l == "policy check failed: registry gone"));
        for (var i = 0; i < 120; i++) { advance(31_000); h.Tick(); }        // 62 min of the same error: one reminder
        Assert.Equal(3, log.Count(l => l == "policy check failed: registry gone"));
    }
}
