# NetPaw in the enterprise

Three building blocks, each optional:

| block | what | where |
|---|---|---|
| **Install** | per-machine MSI | `NetPaw-<version>.msi` from Releases |
| **Managed profiles** | read-only profiles every user sees | `%ProgramData%\NetPaw\profiles.d\*.json` |
| **Policy** | pin settings, deny features, pre-set repositories | `HKLM\SOFTWARE\Policies\NetPaw` (ADMX / Intune / script) |

Users can still have their own profiles next to managed ones unless `AllowUserProfiles` is disabled.
Managed profiles show a *managed* badge and cannot be edited or deleted; *Copy* makes a private editable copy.

## 1. Install

### Intune (line-of-business app)
1. *Apps → Windows → Add → Line-of-business app*, upload `NetPaw-<version>.msi`.
2. Install behaviour **System**. Intune reads product code and version from the MSI; no detection rule needed.
3. Command lines, if you prefer a Win32 app (`.intunewin`):
   - install: `msiexec /i NetPaw-<version>.msi /qn`
   - uninstall: `msiexec /x NetPaw-<version>.msi /qn`
   - detection: file `%ProgramFiles%\NetPaw\NetPaw.exe` exists

### GPO
*Computer Configuration → Policies → Software Settings → Software installation → New → Package*, pick the MSI from a share. Assigned, per machine.

### What the MSI does
Installs `NetPaw.exe`, `netpaw-cli.exe` and `netpaw-svc.exe` to `%ProgramFiles%\NetPaw`, adds the folder to the system `PATH`, creates `%ProgramData%\NetPaw\profiles.d\` (SYSTEM/Administrators write, Users read), registers and starts the **NetPaw service** (LocalSystem, automatic; standard MSI ServiceInstall/ServiceControl tables, no custom actions), and adds a Start-menu shortcut. Upgrades in place (major-upgrade table; downgrades are refused — uninstall first). Users start NetPaw themselves or via *Settings → start with Windows*, which is a per-user `HKCU\…\Run` entry: no scheduled task and no elevation (the tray is `asInvoker`; every change goes through the service).

### What uninstall keeps
`msiexec /x` removes the program folder, the `PATH` entry, the shortcut, the service registration and the
`HKLM\SOFTWARE\NetPaw` pointer. The MSI only removes folders it created **and that are empty**, so these stay
behind on purpose (data is never deleted by an uninstall) and are yours to clean when a machine is retired:

| Location | Content | Remove with |
|---|---|---|
| `%ProgramData%\NetPaw\profiles.d\` | managed profiles you deployed | delete the folder (admin) |
| `%ProgramData%\NetPaw\service\`, `…\capture\` | the service's own store (last-known-good policy, interrupted-apply marker, verified update installers, captures taken for users) | delete `%ProgramData%\NetPaw` (admin) |
| `%APPDATA%\NetPaw\` (per user) | settings, the user's own profiles, revert state | delete per user |
| `%LOCALAPPDATA%\NetPaw\updates\` (per user) | installers the tray downloaded and verified | delete per user |
| `HKCU\…\CurrentVersion\Run\NetPaw` (per user) | *start with Windows*, if the user enabled it | turn the setting off before uninstalling, or delete the value |
| Event Log source `NetPaw` (Application log) | the service's audit entries and the registered source | leave it (entries age out) or `Remove-EventLog -Source NetPaw` |
| `HKLM\Software\Policies\NetPaw` | your GPO/Intune policy; NetPaw never writes it | your policy tooling |

Reinstalling finds the folders again with their ACLs re-applied; a reparse point or a foreign owner on
`%ProgramData%\NetPaw` is refused at service start (see `docs/threat-model.md`), so a machine that was tampered
with between uninstall and reinstall does not silently come back with the planted state.

### Portable
The zip needs no install. Managed profiles and policy work exactly the same.

## 2. Managed profiles

Author on a reference PC, then deploy the file:

```
netpaw-cli capture "Company LAN"            # or build them in the editor
netpaw-cli export 10-company-base.json --managed
```

`--managed` strips ids and hotkeys (users bind their own). The file is a JSON list of profiles
(schema: see README). Files load in name order, so `10-…` before `20-…`; a managed name wins over
a user profile with the same name.

**Adapter binding (0.17):** a managed profile binds by `adapterMac` and/or `adapter` (the alias). It
carries no `adapterId`: that id (`NetCfgInstanceId`) differs on every machine, so a fleet file cannot
know it; an `adapterId` in a managed file is ignored and logged. User profiles saved from the editor
bind by id, which is why the editor's lint warns only on user profiles that name an alias alone.

Deploy options:

- **Intune platform script**: `deploy/intune/Deploy-NetPawProfiles.ps1` (run as SYSTEM). Paste the
  JSON into the script or set `-SourceUrl` to an HTTPS file. The script also locks the folder to
  read-only for users.
- **Intune Win32 app**: package the JSON with a one-line install `cmd /c copy 10-company-base.json "%ProgramData%\NetPaw\profiles.d\"`, detection = that file exists.
- **GPO**: *Computer Configuration → Preferences → Windows Settings → Files*, source share → `%CommonAppDataDir%\NetPaw\profiles.d\10-company-base.json`.

NetPaw re-reads `profiles.d` at start and on every *Manage profiles* open. Broken files are skipped and logged, never fatal.

## 3. Policy

Registry: `HKLM\SOFTWARE\Policies\NetPaw`. Values:

| value | type | effect |
|---|---|---|
| `WorkAdapter` | REG_SZ | pin the adapter; the settings field is greyed |
| `PanelHotkey` | REG_SZ | pin the panel hotkey |
| `ConfirmBeforeApply` | DWORD 0/1 | force the plan preview on/off |
| `RepoUrls` | REG_MULTI_SZ | repositories every user gets; `url|keyId:base64key` pins a signing key |
| `AllowUserProfiles` | DWORD | 0 = only managed profiles; the user's file is ignored |
| `AllowUserRepos` | DWORD | 0 = users cannot add repositories |
| `AllowReach` | DWORD | 0 = no reach mode (panel + CLI) |
| `AllowTempAddresses` | DWORD | 0 = reach may only switch to saved profiles; presets hidden |
| `AllowDhcp` | DWORD | 0 = no DHCP button/command |
| `AllowUnsignedRepos` | DWORD | 0 = repositories need a valid signature and a pinned key |
| `AllowTelemetry` | DWORD | 0 = the telemetry build sends nothing (the standard build has no telemetry code) |
| `AllowAutoSwitch` | DWORD | 0 = profiles never apply themselves on link-up |
| `AllowScan` | DWORD | 0 = no scan dialog / find-routers (they apply profiles and borrow addresses) |
| `AllowCapture` | DWORD | 0 = no pktmon capture (LLDP/CDP discovery) |
| `AllowIntentWatch` | DWORD | 0 = never read the local TCP table for unanswered connections; no "X cannot reach Y — profile Z covers it" advice |
| `AllowCatWingetUpdate` | DWORD | 0 = the service refuses "Update from CatWinget" (tray button, CLI `update --source catwinget`); nothing is downloaded. Default 1. The caller tier is `Tier.InstallUpdate` (string: `Admin` default, `NetworkConfigOperators` floor) |
| `CommitConfirmMinSeconds` | DWORD | 0 = off (default). Else the minimum commit-confirm window in seconds (5..600; 1–4 count as 5): an apply, DHCP switch, reach or revert that asks for less, or for none, gets this window, and the service reverts it unless the user keeps it. GPO: "Minimum commit-confirm window"; Intune: `Set-NetPawPolicy.ps1` |
| `AllowUpdateCheck` | DWORD | 0 = never contact api.github.com for the daily "newer release" toast and never show the first-start opt-in question (recommended for managed fleets) |

Every `Allow*` defaults to allowed. Denied actions disappear from the panel and menu; `netpaw-cli` exits with code **4**. `netpaw-cli policy` prints the effective policy on a device.

### GPO (ADMX)
Copy `deploy/gpo/NetPaw.admx` to `%SystemRoot%\PolicyDefinitions\` (or the central store) and
`deploy/gpo/en-US/NetPaw.adml` to `…\PolicyDefinitions\en-US\`. Policies appear under
*Computer Configuration → Administrative Templates → NetPaw*.

### Intune (ADMX ingestion)
1. *Devices → Configuration → Create → Templates → Imported Administrative templates*, import `NetPaw.admx` + `NetPaw.adml`.
2. Create a profile from *Settings catalog / Imported ADMX*; the NetPaw policies are listed by name.
3. Manual OMA-URI alternative: ingest with
   `./Device/Vendor/MSFT/Policy/ConfigOperations/ADMXInstall/NetPaw/Policy/NetPawAdmx` (value = ADMX file content), then set e.g.
   `./Device/Vendor/MSFT/Policy/Config/NetPaw~Policy~NetPaw/AllowReach` to `<disabled/>`.

### Script (no ADMX)
`deploy/intune/Set-NetPawPolicy.ps1` writes the registry values directly; edit the hashtable, deploy as an Intune platform script (SYSTEM). Same for any RMM.
A key that is not in the hashtable is removed, so the script is the single source of truth. **Tiers are the
exception**: a `Tier.*` value is removed only when the hashtable sets it to `$null`. A tier set by
hand or by GPO stays, and the script lists it in its output.

## Checklist for a locked-down fleet

```
AllowUserProfiles = 0      # only IT's profiles
AllowReach        = 0      # no ad-hoc addressing
AllowDhcp         = 1      # but DHCP is always fine
RepoUrls          = https://intranet.example/netpaw/index.json|kid1:BASE64KEY
AllowUserRepos    = 0
AllowUnsignedRepos= 0
```

## 4. Audit log

The NetPaw service writes its audit lines to the Windows **Application** event log, source **`NetPaw`**. Normal
lines are *Information*. A service start that cannot use its store, a pipe server failure, or a failed service
recovery setting is *Error* or *Warning*. Filter with
`Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='NetPaw'}` or forward the source with your
SIEM agent. The tray and the CLI write nothing here.

One line per event. The lines you search for most:

| Line starts with | When |
|---|---|
| `<Kind> from <user> (session <N>): ok` or `: <error>` | every request on the pipe, after it is answered. `invalid from ...` = the line was not a valid request (for example a refused protocol version) |
| `tier decision: user=<who> tier=<caller tier> intent=<intent> required=<tier> via=<source> -> allow` or `-> DENY` | every change request. `via=` is `policy`, `cache` (last-known-good), `default` or `floor(<source> asked <tier>)` (`docs/policy.md`) |
| `<plan title> on <adapter> for <caller>: ok` or `: FAILED` | a change ran. ` (verify: ...)` lists what differs after the apply |
| `request refused: ` | no complete request within 10 s, or a read error on the pipe |
| `remote client refused: ` | a pipe client from another machine |
| `revert to the pre-apply state for <caller>: undoing '<title>' on <adapter>` | Revert last apply |
| `armed commit-confirm: <N> s on <adapter> for <caller>` | a commit-confirm window started |
| `commit-confirm confirmed by <caller>: '<title>' on <adapter> stays` | the change was kept |
| `commit-confirm <reason>: reverting '<title>' on <adapter>` then `... reverted` | the service reverted on its own. `<reason>` is `timeout`, `liveness` or `interrupted` |
| `commit-confirm <reason>: revert of '<title>' on <adapter> FAILED` | the automatic revert failed (it retries, then gives up and keeps the snapshot) |
| `re-armed commit-confirm: <N> s left on <adapter>` | the service restarted inside a window |
| `interrupted apply found at start: <title> on <adapter> by <caller>; kept as interrupted-<time>.json` | the service stopped during a change (`docs/RECOVERY.md`) |
| `policy loaded: {...}`, `policy changed: {old} -> {new}` | the first request that sees a new or changed policy |
| `policy invalid: <reason>`, `policy unreadable or invalid; using the last-known-good cached policy` | a bad or unreadable policy |
| `listen: <N> s on <adapter> for <caller>` | an LLDP/CDP capture through the service |
| `update: requested by <caller>` | Update from CatWinget |

The exact text can change between releases. A script that parses the lines should match the start of the line
and the `key=value` fields, not the whole sentence.
