using NetPaw.Model;
using NetPaw.Store;
using Xunit;

namespace NetPaw.Tests;

public class MachineStoreTests
{
    static string TempDir() => Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void LoadsManagedProfilesAndSkipsBrokenFiles()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "10-base.json"), """[{"name":"HQ LAN","addresses":[{"address":"10.1.0.20","prefixLength":16}],"gateway":"10.1.0.1"}]""");
        File.WriteAllText(Path.Combine(dir, "20-broken.json"), "{not json");
        var ms = new MachineStore(dir);
        var list = ms.Load();
        var p = Assert.Single(list);
        Assert.True(p.Managed); Assert.Equal("managed", p.Source); Assert.StartsWith("m-10-base-", p.Id);
        Assert.Single(ms.Errors);
        Assert.Empty(new MachineStore(Path.Combine(dir, "missing")).Load());
    }

    [Fact]
    public void MergeManagedWinsOnNameClash()
    {
        var managed = new Profile { Name = "Lab", Managed = true, Gateway = "10.0.0.1" };
        var user1 = new Profile { Name = "lab", Gateway = "192.168.1.1" };
        var user2 = new Profile { Name = "Home" };
        var merged = MachineStore.Merge([managed], [user1, user2]);
        Assert.Equal(["Lab", "Home"], merged.Select(p => p.Name));
        Assert.True(merged[0].Managed);
    }
}

public class PolicyTests
{
    [Fact]
    public void UnsetPolicyIsAllAllowed()
    {
        var p = PolicyReader.Read(new DictionaryPolicySource(new Dictionary<string, object>()));
        Assert.False(p.Any); Assert.True(p.AllowReach); Assert.Null(p.PanelHotkey); Assert.Empty(p.RepoUrls);
    }

    [Fact]
    public void ReadsValuesAndTracksWhichAreSet()
    {
        var p = PolicyReader.Read(new DictionaryPolicySource(new Dictionary<string, object>
        {
            ["PanelHotkey"] = "Ctrl+Alt+P", ["AllowReach"] = 0, ["AllowDhcp"] = 1, ["ConfirmBeforeApply"] = 1,
            ["RepoUrls"] = new[] { "https://intranet/netpaw/index.json", "" },
        }));
        Assert.Equal("Ctrl+Alt+P", p.PanelHotkey); Assert.False(p.AllowReach); Assert.True(p.AllowDhcp); Assert.True(p.ConfirmBeforeApply);
        Assert.Single(p.RepoUrls);
        Assert.True(p.IsSet("PanelHotkey")); Assert.True(p.IsSet("AllowReach")); Assert.False(p.IsSet("WorkAdapter"));
        Assert.True(p.AllowUserProfiles);
    }
}

public class PolicyEnforcementTests
{
    static NetPawService Make(Dictionary<string, object> policy, string? machineDir = null)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var store = new JsonStore(dir);
        store.SaveProfiles([Fx.Static("mine")]);
        store.SaveSettings(new Settings { PanelHotkey = "Ctrl+Alt+N", WorkAdapter = "Wi-Fi" });
        return new NetPawService(store, new FakeAdapters(Fx.Adapter(gw: "192.168.1.1")), new FakeVlan(false), new FakeRunner(),
            new MachineStore(machineDir ?? Path.Combine(dir, "profiles.d")), () => PolicyReader.Read(new DictionaryPolicySource(policy)));
    }

    [Fact]
    public void PolicyOverridesSettings()
    {
        var svc = Make(new() { ["PanelHotkey"] = "Ctrl+Alt+P", ["WorkAdapter"] = "Ethernet" });
        Assert.Equal("Ctrl+Alt+P", svc.Settings.PanelHotkey);
        Assert.Equal("Ethernet", svc.Settings.WorkAdapter);
        Assert.Equal("Ethernet", svc.WorkAdapter()!.Name);
    }

    [Fact]
    public void DeniedCapabilitiesThrow()
    {
        var svc = Make(new() { ["AllowReach"] = 0, ["AllowDhcp"] = 0, ["AllowUserProfiles"] = 0 });
        Assert.Throws<DeniedByPolicyException>(() => svc.ResolveReach("10.0.0.1"));
        Assert.Throws<DeniedByPolicyException>(() => svc.ApplyDhcp());
        Assert.Throws<DeniedByPolicyException>(() => svc.SaveProfiles());
        Assert.Throws<DeniedByPolicyException>(() => svc.Capture("x", svc.WorkAdapter()!));
        Assert.Empty(svc.UserProfiles); // user file is not even loaded
        var ok = Make(new() { ["AllowTempAddresses"] = 0 });
        Assert.Throws<DeniedByPolicyException>(() => ok.Reach(ok.ResolveReach("172.20.5.1")));
        var (_, outcome) = ok.Reach(ok.ResolveReach("192.168.1.99")); // covered by the adapter? no: 192.168.1.10/24 covers it → AlreadyReachable, no temp needed
        Assert.Null(outcome);
    }

    [Fact]
    public void ManagedProfilesLoadAndSurviveSave()
    {
        var mdir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(mdir, "base.json"), """[{"name":"HQ","dhcp":true}]""");
        var svc = Make(new(), mdir);
        Assert.Equal(["HQ", "mine"], svc.Profiles.Select(p => p.Name));
        Assert.True(svc.FindProfile("HQ")!.Managed);
        svc.Profiles.Add(Fx.Static("another"));
        svc.SaveProfiles();
        svc.Reload();
        Assert.Equal(["HQ", "mine", "another"], svc.Profiles.Select(p => p.Name));
        var userFile = File.ReadAllText(svc.Store.ProfilesFile);
        Assert.DoesNotContain("HQ", userFile);
        Assert.DoesNotContain("managed", userFile); // JsonIgnore on Managed/Source
    }

    /// <summary>t-a959f7, t-79eef6: every <see cref="Policy.Keys"/> value and every <c>Tier.&lt;Intent&gt;</c> value (all
    /// intents but Status) can be set from the GPO template and the Intune script, and every ADMX policy has its ADML
    /// text. A new key or intent added to the code alone fails here.</summary>
    [Fact]
    public void Every_policy_key_is_in_the_admx_the_adml_and_the_intune_script()
    {
        string? root = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "deploy", "gpo", "NetPaw.admx"))) { root = d.FullName; break; }
        Assert.True(root is not null, $"deploy/gpo/NetPaw.admx not found above {AppContext.BaseDirectory}");
        var admx = File.ReadAllText(Path.Combine(root, "deploy", "gpo", "NetPaw.admx"));
        var adml = File.ReadAllText(Path.Combine(root, "deploy", "gpo", "en-US", "NetPaw.adml"));
        var intune = File.ReadAllText(Path.Combine(root, "deploy", "intune", "Set-NetPawPolicy.ps1"));
        // The names the script really sets or removes: its foreach list, not the commented examples (review of #174).
        var loop = System.Text.RegularExpressions.Regex.Match(intune, @"foreach \(\$name in ([^)]*)\)");
        Assert.True(loop.Success, "no 'foreach ($name in ...)' list in Set-NetPawPolicy.ps1");
        var names = System.Text.RegularExpressions.Regex.Matches(loop.Groups[1].Value, "'([^']+)'").Select(x => x.Groups[1].Value).ToHashSet();
        var tierKeys = Enum.GetValues<NetPaw.Ipc.PolicyIntent>().Where(i => i != NetPaw.Ipc.PolicyIntent.Status).Select(i => "Tier." + i);
        foreach (var key in Policy.Keys.Concat(tierKeys))
        {
            Assert.True(admx.Contains($"valueName=\"{key}\""), $"{key} is not in NetPaw.admx");
            Assert.True(names.Contains(key), $"{key} is not in the name list of Set-NetPawPolicy.ps1");
        }
        var policies = System.Text.RegularExpressions.Regex.Matches(admx, "<policy ([^>]*)>");
        Assert.True(policies.Count >= Policy.Keys.Length, $"only {policies.Count} policies found in NetPaw.admx");
        foreach (System.Text.RegularExpressions.Match m in policies)
        {
            var attrs = m.Groups[1].Value;
            var name = System.Text.RegularExpressions.Regex.Match(attrs, "name=\"([^\"]+)\"").Groups[1].Value;
            Assert.True(adml.Contains($"<string id=\"{name}\">"), $"{name} has no display string in NetPaw.adml");
            Assert.True(adml.Contains($"<string id=\"{name}_Help\">"), $"{name} has no help text in NetPaw.adml");
            var pres = System.Text.RegularExpressions.Regex.Match(attrs, "presentation=\"\\$\\(presentation\\.([^)]+)\\)\"");
            if (pres.Success) Assert.True(adml.Contains($"<presentation id=\"{pres.Groups[1].Value}\">"), $"{name} has no presentation in NetPaw.adml");
        }
    }
}
