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
        public (IReadOnlyDictionary<PolicyIntent, Tier>, bool, string?) Read() => (Overrides, true, null);
    }

    static (IntentHandler Handler, MutableSource Source, List<string> Log, Func<long, long> Advance) Make()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(dir, "service"));
        var svc = new NetPawService(new JsonStore(Path.Combine(dir, "service")), new FakeAdapters(Fx.Adapter(gw: "192.168.1.1")), new FakeVlan(false), new FakeRunner(),
            new MachineStore(Path.Combine(dir, "profiles.d")), () => PolicyReader.Read(new DictionaryPolicySource([])));
        var log = new List<string>();
        var source = new MutableSource();
        var policy = new PolicyTiers(source, Path.Combine(dir, "service", "policy.cache.json"), log.Add);
        long mono = 5_000_000;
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
}
