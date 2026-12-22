# Release package: NetPaw 0.16.0 (for the operator)

Prepared 2026-12-22 by the netpaw session. Nothing here is tagged or published. Each tag push and each
install on a real PC needs the operator. This page lists the gates, the exact commands, what to check and
the release text.

Base: `main` after #167 (`79b27bf`), that is `main` at `a7c240c` or later; agree the exact commit before the
tag. 0.15.0 is at `a5cf4aa`. Between 0.15.0 and `e506c16` (#164): 84 commits; #166 (this page) and #167 add two.

## Why an rc first

Three changes cannot be proven without a signed tag build on a real Windows machine:

- The move to **.NET 11** (#160). The MSI now refuses to install without the .NET 11 Desktop Runtime.
  Users of 0.15.0 have .NET 10. The update path (tray "Update", CatWinget, winget) is untested with a signed
  MSI (task t-be82a7).
- **Situation-aware balloons** (#162, #164). Only unit tests so far; the real-PC test is
  `OPERATOR-TEST-162.md` (8 steps).
- **G4 / G5** (commit-confirm, adapter identity). Their VM exits in PLAN-v1.0 M3 are not measured.

So: tag `v0.16.0-rc.1`, run the gates on it, then tag `v0.16.0` on the same commit (or on a fix commit).

## Gates

| # | Gate | Who | Blocks |
|---|------|-----|--------|
| 1 | CI green on the commit to tag (all jobs; release skipped on main) | netpaw | rc.1 |
| 2 | Operator OK for the rc.1 tag push | operator | rc.1 |
| 3 | rc.1 run green incl. `verify-signed` and `verify-windows`, 11 assets | netpaw reads | final |
| 4 | t-be82a7 on a VM with the rc.1 MSI: (a) .NET 10 only → install refused by the launch condition, old service keeps running; (b) install .NET 11 Desktop Runtime → update works, service Running, UpdateTrust accepts the signed MSI; (c) clean winget install pulls the .NET 11 runtime | operator / VM slot | final |
| 5 | CatWinget mirrors `Microsoft.DotNet.DesktopRuntime.11` (task t-246c5a). **Measured 2026-12-22: it does not** (only `DesktopRuntime.10/10.0.12`). winget resolves dependencies only inside the package's own source, so a CatWinget install of 0.16.0 fails until it is mirrored. | catwinget owner | final |
| 6 | `TEST-0.16-balloons.md` on a real PC with rc.1 | operator | final |
| 7 | Optional: secret `RELEASE_DISPATCH_TOKEN` (site rebuild on release). Not set today: the site then needs the manual promote below. | operator | nothing |

## Gate status (2026-12-22 18:10Z)

| # | Status |
|---|--------|
| 1 | Done for `9bb657c` (main after #168): CI green (push run). Recheck on the exact commit before the tag; commits merged with `[skip ci]` after this get one full run first. |
| 2 | Open: operator. The earlier tag was refused (q-a51d, "no tag now"); the orchestrator asks again only when gate 5 is closed. |
| 3 | Not possible before gate 2: it reads the rc.1 tag run. |
| 4 | Not possible before gate 3: it needs the signed rc.1 MSI and a VM slot (task t-be82a7). |
| 5 | Draft PR polo-nyan/catwinget#36 (DesktopRuntime.11 11.0.1, hashes checked by download). Its merge redeploys winget.goes.moe: orchestrator's call. |
| 6 | Not possible before gate 3. The test list is ready: `TEST-0.16-balloons.md`. |
| 7 | Optional, operator: the secret is not set; the manual site promote stays in "After the final release". |

## Commands (operator)

`<sha>` = `main` after #167 (`a7c240c` or a later agreed commit). rc.1, from a clean checkout:

```sh
git fetch origin && git checkout <sha>
git tag -a v0.16.0-rc.1 -m "NetPaw 0.16.0-rc.1"
git push origin v0.16.0-rc.1
```

Final, after gates 3–6 (same commit unless a fix landed):

```sh
git tag -a v0.16.0 -m "NetPaw 0.16.0 — .NET 11, quieter balloons, safer applies" <sha>
git push origin v0.16.0
```

Do not retag a pushed tag. A fix after rc.1 gets `v0.16.0-rc.2`.

## What to check after each tag run

- The run for the tag: `build`, `sign-bin`, `msi`, `sign-pkg`, `verify-signed`, `verify-windows`, `release` all
  green. A red job that built fine but failed at `upload-artifact` is the artifact quota (ignore, rerun).
- The release has 11 assets, as 0.15.0: both MSIs (standard, telemetry), `NetPaw-<ver>.winget.json`, both zips
  with `.p7s` + `.p7s.tsr`, `r0.crt`, `SIGNATURES.md`.
- `NetPaw-<ver>.winget.json` names the dependency `Microsoft.DotNet.DesktopRuntime.11`.
- rc: marked pre-release, the site and CatWinget do not take it (prerelease rule). Final: "Latest".

## After the final release

1. Site: if `RELEASE_DISPATCH_TOKEN` is not set, dispatch `netpaw-site` `build.yml`, then
   `netpaw-site-deploy` `rebuild.yml` (as for 0.15.0).
2. CatWinget: `netpaw-sync.yml` picks the release up on its 6 h schedule, or by workflow_dispatch. Check that
   `winget upgrade smol-kitten.NetPaw` on a .NET 10 machine pulls the .NET 11 runtime first.
3. Apply the release text below as the release body.

## Rollback

- A bad rc: delete the pre-release and its tag on GitHub; nothing else took it.
- A bad final: mark the release as pre-release (the site and CatWinget then keep 0.15.0), and publish a fix
  as 0.16.1. To go back, uninstall 0.16.0 and install the 0.15.0 MSI (it needs the .NET 10 runtime). Not tested:
  whether 0.15.0 reads every profile that 0.16.0 saved (G5 adds adapter identity). Check this on the VM before a
  rollback is needed (gate 4 is a good moment).

## Release text (draft)

```markdown
## NetPaw 0.16.0 — .NET 11, quieter balloons, safer applies

**Requires the .NET 11 Desktop Runtime (x64).** The MSI refuses to install without it and the installed
version keeps running. winget and CatWinget install the runtime as a dependency. The standalone zip
carries its own runtime. .NET 11 is an STS release: shorter support than an LTS release.

### Quieter, situation-aware balloons (#162, #164, #167)
- While the link, the gateway or the internet is down you get one balloon for the cause and one when it is
  back (with the duration), not one per program. Held-back alerts are in the log.
- A program that fails before the connection check notices is held back up to 20 s and then judged against the
  cause that held when it got stuck, so no "cannot reach" balloon arrives right after "Internet is back".
- With connectivity checks off (the default), several programs failing on internet addresses give one
  "Internet may be down" balloon per outage, also shown in the panel. "Internet seems back" comes only when a
  new internet connection succeeds; with no such evidence the state ends quietly after 10 minutes.
- A flapping line stays quiet after the first drop. Several stuck targets at once give one grouped balloon.
- An internet or carrier-NAT address never gets "reach <ip>" or a temporary-address suggestion.

### Safer applies
- **Revert to pre-apply (G13, #105)**: every apply snapshots the adapter first; `netpaw-cli revert` and the
  tray restore it.
- **Commit-confirmed apply (G4, #153, #154)**: off by default. With it on (setting or policy), the service
  reverts by itself if the apply is not confirmed in time; `netpaw-cli apply --confirm <seconds>`, `netpaw-cli confirm`,
  a countdown with Keep in the tray.
- **Adapter identity (G5, #150–#152, #159)**: adapters are targeted by identity (GUID, MAC cross-check), not
  by alias; protocol v2 (v1 still readable); netsh steps by interface index; an apply is refused when another
  adapter's alias is the target's index.
- A DHCP apply on an adapter already on DHCP is a no-op, not a failed step (#145).

### Visibility and policy
- The tray and CLI show the effective tier and point refusals at the audit line (G12, #103).
- Non-blocking warnings on profile save: duplicate IP, twin profile, gateway equal to own address (#104).
- Manual route deletion needs Admin by default; profile routes stay with ApplyProfile (#134).
- Diagnose: a per-source reachability ladder with a verdict (CLI + tray) (#131).
- Intent watcher: reports after 3 unanswered samples by default, with ignore lists for targets and programs
  (#132). A failed TCP table read skips the sample; a long run of failed reads restarts the count (#164, #167).

### Updates
- **Update from CatWinget** (#118–#125): tray button, prerelease setting, `netpaw-cli update --source catwinget`;
  the service resolves, downloads, verifies twice and installs. ADMX/ADML + Intune sample for
  `AllowCatWingetUpdate` and `Tier.InstallUpdate` (#122).
- An installer name with a directory part is refused (#146).

### Fixes
- LLDP/CDP capture through the service for the unelevated tray and CLI (#133).
- The service checks and fixes ownership of the `%ProgramData%\NetPaw` data root at start (#135).
- Only the host's vEthernet on an *external* Hyper-V switch counts as host-facing (t-dd3d27, #102).
- Tray: per-monitor DPI scaling, the log view keeps its place, route delete keeps the map open (#130).

### Docs
- What uninstall keeps (G16) and a GPO/Intune root-distribution recipe with a SmartScreen note (G10) (#144).

### Known limitations
- The pipe DACL's NETWORK deny is still not verified from a second host (t-1db04a, needs the VM harness).
- G4 and G5 are unit-tested; their VM measurements (PLAN-v1.0 M3 exit) are open.
- The website picks up a release on its schedule unless the dispatch token is set (t-b34fd9).

Signed assets: the MSIs, zips, `SIGNATURES.md`, `.p7s`/`.tsr` and `r0.crt` as for 0.15.0.
```
