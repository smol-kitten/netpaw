using NetPaw.Connectivity;
using NetPaw.Ipc;
using NetPaw.Model;
using NetPaw.Presets;
using NetPaw.Reach;
using NetPaw.Scan;
using NetPaw.Store;
using Xunit;

namespace NetPaw.Tests;

/// <summary>Regression tests for the tray and CLI review of 2027-01-01 (the parts that live in Core).</summary>
public class ClientReviewTests
{
    [Fact]
    public void A_reach_request_says_what_the_user_was_shown()
    {
        var nic = Fx.Adapter(gw: "192.168.1.1");
        var office = Fx.Static("Office", "10.1.2.1", "10.1.2.50/24");
        var byProfile = ServiceChange.For(ReachResolver.Resolve("10.1.2.3", nic, [office], []), nic, false);
        Assert.Equal(RequestKind.ApplyProfile, byProfile.Kind); Assert.Same(office, byProfile.Profile);   // the service does not know this profile
        var managed = office.Clone(); managed.Managed = true; managed.Id = "m-a-office";
        Assert.Equal("m-a-office", ServiceChange.For(ReachResolver.Resolve("10.1.2.3", nic, [managed], []), nic, false).ProfileId);
        var explicitPrefix = ServiceChange.For(ReachResolver.Resolve("10.20.30.1/28", nic, [], []), nic, true);
        Assert.Equal(("10.20.30.1/28", (bool?)true), (explicitPrefix.Target, explicitPrefix.ReplacePrimary));
        var preset = new Preset { Vendor = "V", Model = "M", Ip = "10.9.9.1", Prefix = 16 };
        var byPreset = ServiceChange.For(ReachResolver.Resolve("10.9.9.1", nic, [], [preset]), nic, false);
        Assert.Equal(("10.9.9.1/16", (bool?)false), (byPreset.Target, byPreset.ReplacePrimary));
        Assert.Equal(nic.Id, byPreset.AdapterId);
    }

    [Fact]
    public void A_managed_only_machine_can_snapshot_but_not_capture()
    {
        var dir = Directory.CreateTempSubdirectory().FullName; var nic = Fx.Adapter(gw: "192.168.1.1");
        var svc = new NetPawService(new JsonStore(dir), new FakeAdapters(nic), new FakeVlan(false), new FakeRunner(), new MachineStore(Path.Combine(dir, "profiles.d")),
            () => PolicyReader.Read(new DictionaryPolicySource(new Dictionary<string, object> { ["AllowUserProfiles"] = false })));
        Assert.Equal("192.168.1.1", svc.Snapshot("x", nic).Gateway);
        Assert.Throws<DeniedByPolicyException>(() => svc.Capture("x", nic));
    }

    [Fact]
    public async Task A_candidate_that_could_not_be_applied_is_never_the_best()
    {
        var good = new Snapshot(DateTimeOffset.Now, Fx.Adapter(), true, true, true, [new("g", true, 1, "")], [], null, true);
        var r = await new NetworkScanner((p, _) => Task.FromResult(p.Name == "bad" ? Snapshot.NotApplied(Fx.Adapter()) : good)).Run([Fx.Static("bad"), Fx.Static("ok")], ScanMode.FirstWorking);
        Assert.Equal("ok", r[0].Candidate.Name); Assert.Equal("not applied", r[1].Verdict); Assert.False(r[1].Working);
    }

    [Fact]
    public void A_policy_refusal_is_told_apart_from_other_refusals()
    {
        Assert.True(new ChangeResult(false, "denied by policy: x", null).DeniedByPolicy);
        Assert.False(new ChangeResult(false, "Dhcp needs tier Admin", null).DeniedByPolicy);
        Assert.False(new ChangeResult(true, null, null).DeniedByPolicy);
    }
}
