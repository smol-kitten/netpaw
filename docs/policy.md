# Policy tiers (v0.14, PR 4)

The NetPaw service gates every change request on a **minimum caller tier**. A caller is one of, lowest to
highest: **StandardUser** → **NetworkConfigOperators** (the Windows *Network Configuration Operators* group) →
**Admin** (the *Administrators* group). The tier comes from the caller's access token read over the pipe (a
UAC-filtered admin reads as StandardUser), never from the request.

## Defaults (equal to pre-v0.14 behaviour)

| Intent | Default min tier | What it does |
|---|---|---|
| ApplyProfile | StandardUser | apply a profile |
| Dhcp | StandardUser | switch an adapter to DHCP |
| Reach | StandardUser | reach mode (temporary address) |
| Renew | StandardUser | renew a DHCP lease |
| ClearTemp | NetworkConfigOperators | remove temporary addresses |
| DeleteRoute | Admin (floor NetworkConfigOperators) | delete one route by hand (map tab / CLI). Routes that are part of a profile are applied and removed under ApplyProfile, so standard users keep their profiles |
| ResetAdapter | NetworkConfigOperators | reset (disable/enable) an adapter |
| Release | NetworkConfigOperators | release a DHCP lease |
| Prefer | NetworkConfigOperators | prefer an adapter (interface metric) |
| SetMtu | NetworkConfigOperators | set an adapter MTU |
| VirtualUnlock | NetworkConfigOperators | target a virtual (non-host-facing) adapter via `appliesTo` |
| InstallUpdate | Admin (floor NetworkConfigOperators) | update from CatWinget: the service resolves, downloads, verifies (sha256 and Authenticode) and installs its own file (0.17); capability `AllowCatWingetUpdate` turns the feature off for everyone |
| Capture | StandardUser | passive LLDP/CDP listen on behalf of the unelevated tray/CLI (0.17): fixed filter (ethertype 0x88CC + the LLDP/CDP multicast MACs), 10–120 s, nothing sent; capability `AllowCapture` still gates it |
| ConfirmApply | StandardUser | keep a change that was applied under a commit-confirm window (`netpaw-cli confirm`, tray *Keep*). The service also requires the tier the original apply needed, so a lower tier cannot keep a change it could not make |
| RevertLastApply | StandardUser | put the adapter of the last apply back to the state the service snapshotted just before it (0.16). Restores DHCP on/off, IPv4 addresses, the first gateway and DNS only — not metrics, DNS suffix, VLAN, routes, IPv6 or a "DHCP address + static DNS" mix. A non-host-facing adapter needs the `VirtualUnlock` tier; a static pre-state needs `AllowUserProfiles` |

`Status` is not tier-gated (it only reports that the service is present). Capability policies
(`AllowUserProfiles`, `AllowDhcp`, `AllowReach`, …) are **orthogonal**: they turn a feature on or off for
everyone; tiers decide **who**. A call must satisfy both.

## Overriding with policy

Set per-intent overrides under `HKLM\Software\Policies\NetPaw`, one string value per intent named
`Tier.<Intent>` = `StandardUser` | `NetworkConfigOperators` | `Admin`. The service reads `Tier.<Intent>` for
every intent. The ADMX in `deploy/gpo/` and `deploy/intune/Set-NetPawPolicy.ps1` have a setting for every
intent except `Tier.Status` (status is never refused). `Tier.ConfirmApply` decides who may keep a change in a
commit-confirm window: set it to NetworkConfigOperators, and a standard user may still apply, but the change is
reverted when the window ends unless an operator or an administrator keeps it.
An override may **tighten or loosen** an intent, within a hard floor:

- **Dhcp and Reach pass the same virtual-adapter gate as ApplyProfile.** They carry no `appliesTo`, so a caller needs the
  VirtualUnlock tier to change a virtual adapter. A reach that uses a managed profile also obeys that profile's `appliesTo`.
- **VirtualUnlock floor = NetworkConfigOperators.** A policy may raise it to Admin but never lower it below NCO.
  (A managed, admin-defined profile may always target a virtual adapter it lists, independent of this.)
- Every other intent has an implicit floor of StandardUser.

## Schema version

An optional string value `PolicySchemaVersion` under the same key names the schema the policy was written
for. This build understands `1`. A missing value is treated as `1` — a deliberate compatibility exception, so
policies written before the marker existed stay valid. Any other value makes the whole policy invalid, so the
last-known-good policy (or, with none, the defaults) applies — a newer policy is never half-applied.

## Fail-closed behaviour

An `Allow*` value that is present but not a number counts as `0` (not allowed), and NetPaw logs its name.

The last policy that read cleanly is cached to a SYSTEM/Administrators-only file in the service store. If the
policy later becomes unreadable or invalid (access denied, a bad tier value), the service uses that
**last-known-good** cache — so a tightening an admin applied is not silently lost — and writes a warn audit line.
The reason and the fallback are each logged once per change, not on every read: the service re-reads the policy
every 30 s, and a policy that stays broken writes only one reminder line per hour (`policy still unreadable or
invalid (<reason>); still using …`) until it changes or reads cleanly again.
On a first run with no cache, it falls back to the default table. This fallback never collapses to a blanket
deny — it reverts to the last-known-good or default tiers. (An administrator may still deliberately tighten an
intent, including Renew, up to Admin via policy; "never deny-all" is about the unreadable-policy fallback, not a
promise that any intent stays available once policy raises it.)

Every decision writes one audit line to the service log: caller user + tier, intent, required tier, allow/deny. The line also names where
the required tier came from: `via=policy` (the live machine policy), `via=cache` (the last-known-good copy, because
the policy is unreadable or invalid now), `via=default` (no override for this intent), or `via=floor(... asked X)`
(an override below the intent's floor, raised to the floor). The first request that sees a new or changed policy
logs it once: `policy loaded: {...}` or `policy changed: {old} -> {new}`. No policy (no `Tier.*` value) logs
nothing, and the first policy with a value after that logs `policy loaded`. Every request reads the policy, so
a change applies at once. The service also re-reads it every 30 s, so the change is logged even when no request
comes.
The apply line names the adapter by alias and interface index (0.17, G5), the id is in the request and the
journal, never on a command line:

```
corp-lab on Ethernet 2 (#7) for PC\anna (session 2): ok
```

A request without an adapter id (a client older than 0.17, or a name-only command) is marked in its own line:
`adapter 'Ethernet 2' resolved by alias: the request carried no adapter id (…)`.
