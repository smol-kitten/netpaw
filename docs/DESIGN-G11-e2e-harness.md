# Design: G11 — disposable-VM end-to-end harness

Task t-d31af0 (PLAN-v1.0 M5, G11). This page builds on [PLAN-G11a.md](PLAN-G11a.md). That page holds the spike, the
gates, the pve changes and the review rounds. This page says what G11 adds, what runs where, and what the operator
must give. Nothing on this page needs a VM to write. Every step that touches pve or a VM waits for the operator.

## Goal

One run on a fresh Windows 11 VM shows four things:

1. A bad apply on the test NIC is seen and reverted, and the management NIC keeps working.
2. Each security case of PLAN-v1.0 passes as code, on a real install, with a second host on the wire.
3. An upgrade from 0.13.3 and from 0.14.0 to the rc keeps settings and profiles.
4. A rollback (uninstall, then the previous MSI) keeps settings and profiles.

The 1.0 exit list needs "verify-windows and the G11 harness are green on the 1.0 rc".

## State on main (2026-12-29)

| part | state |
|---|---|
| pve: bridge `vmbr-nptest`, pool `netpaw-harness`, token `harness@pve!n4`, peer CT 9169 | applied 2026-10-29 (G11a step 2) |
| template VM 9160 (`tools/harness/*`) | code merged; **not built**. Slot 2 was void (2026-11-01). The build needs a typed operator OK that names `run-template-build.sh` |
| driver `tools/vm-harness.sh` (check, `--gates`, `--sweep`, `--run`) | merged (#129). It refuses `--run` with `refused:no-template` |
| verify script `tools/harness/vm-verify.ps1` | merged. Smoke checks, data-root cases, pktmon measurements |
| G11a Step 0 numbers (clone time, load, disk growth) | not measured: no template |
| CI `verify-windows` on windows-latest | green on main. Holds pipe DACL, squat, SMB-loopback, planted profile |
| CI oversize, junction and filtered-token admin cases (t-00072e 1–3) | local commits on `ci/security-pipe-junction`, waiting for a push slot |
| driver result file and judge; `vm-upgrade.ps1` and the driver's `--upgrade-from` | local commits on `harness/result-judge` and `harness/upgrade-phase`, waiting for a push slot |

## NIC model

Each clone has two NICs. The template sets the layout, and the clones inherit it. The driver changes no VM config.

| NIC | bridge | role | who touches it |
|---|---|---|---|
| net0, "Ethernet" | `vmbr0` | management. The driver reaches the clone by ssh here | nobody. The verify script reads it before and after each apply |
| net1, "Ethernet 2" | `vmbr-nptest`, no uplink | test. NetPaw applies here only, named by MAC | NetPaw, the verify script |

The peer CT 9169 (10.99.0.1/24) is the only other host on `vmbr-nptest`. It gives DHCP, DNS and a gateway
address to net1. It is the second host for the remote-pipe case.

### Why a bad apply is visible and recoverable

- **Seen from inside.** Before any apply, `vm-verify.ps1` stores net0's addresses, routes and DNS. After each
  apply and each revert it compares them again (`RESULT|mgmt-untouched|…`). A change fails the run.
- **Seen from outside.** The driver talks to the clone over net0 only. If net0 breaks, the ssh session drops and
  the driver prints `RESULT|mgmt|lost`. That is a failed run, not a hung run: the ssh call has a timeout.
- **Recovered by NetPaw.** Each apply case ends with a revert. The revert must restore DHCP on net1
  (`RESULT|revert|…`). The commit-confirm case does not confirm, and it expects the service to revert by itself
  after the timeout (G4).
- **Recovered without the guest.** Stop and destroy go through the pve API, not through the guest network.
  A clone with broken networking is still destroyed. The next run starts from the template, so a bad state
  cannot carry over.
- **Wrong bridge.** If net1 is not on the peer subnet, or net0 is on it, the verify script stops before any apply
  (`RESULT|guard|wrong-bridge`).

## What runs where

| host | runs | when |
|---|---|---|
| claude box | `make-unattend-iso.sh`, `run-template-build.sh` (template build driver, stages the ssh key) | once, then monthly. Operator OK each time |
| pve | `build-template.sh` (over ssh from the claude box), the clones, CT 9169 | inside the gates |
| claude box (where the vault is) | `vm-harness.sh`: gates, sweep, clone, copy, run, collect, destroy | nightly or weekly, 02:30–07:00 Berlin |
| clone | `vm-verify.ps1` (one call per phase: install, cases, upgrade, rollback) | per run |
| peer CT 9169 | `smbclient` against the clone's net1, DHCP/DNS for net1 | started and stopped by the driver |
| GitHub windows-latest | `verify-windows` in ci.yml | each push and PR |

The rule for the split: a case that needs no second host, no reboot and no older install runs in CI, on every
push. The harness runs only what CI cannot run. It does not repeat the CI cases.

## Case catalogue

| case (PLAN-v1.0) | where | how | pass |
|---|---|---|---|
| pipe DACL | CI (done) + harness (`pipe-dacl`, done) | read the SDDL of `\\.\pipe\NetPaw` | exactly the expected ACEs |
| squat | CI (done) | an impostor pipe while the service is stopped; a standard user adds an instance while it runs | client refuses the impostor; `SQUAT_DENIED` |
| oversized JSON | CI (t-00072e 1, local) | a 70 KB line over the pipe | no `"ok":true`, service still answers, Event Log line |
| junction in profiles.d | CI (t-00072e 2, local) + harness (`root-junction`, done) | profiles.d replaced by a junction to a folder with a profile | profile not listed |
| filtered-token admin | CI (t-00072e 3, local) when the runner gives a filtered token; else **harness, new** | see below | the request gets the standard-user tier |
| remote pipe | **harness, new** (t-1db04a) | see below | open refused before the service reads a byte |
| bad apply on the test NIC | harness (`apply`, `revert`, `mgmt-untouched`, done) + commit-confirm, new | apply a bad gateway, DNS to nowhere, a metric-1 route on net1 | net0 unchanged; revert restores DHCP |
| upgrade 0.13.3 → rc, 0.14.0 → rc | **harness, new** (`vm-upgrade.ps1`, local) | install old MSI, write one user and one managed profile, install rc | same profile files (SHA-256) and both listed; service runs; version changed |
| rollback | **harness, new** (`vm-upgrade.ps1`, local) | from the rc: uninstall, install the old MSI again | profile files kept by the uninstall and unchanged; service runs; old version |

### Filtered-token admin

A local admin with UAC on gets a filtered token in a normal logon. NetPaw must decide on that token, not on group
membership (threat model, "Who may do what"). OpenSSH on Windows gives an admin a full token, so ssh alone cannot
test this.

CI tries it first: verify-windows starts a probe and the CLI as a new local admin in a normal logon, and checks the
tier when the probe reports a filtered token (`WindowsPrincipal.IsInRole` is false). If the runner has UAC off, the
summary says the case cannot be measured there. In the harness: the verify script creates a second local admin `npadmin` with a random password that only the
script knows. It then starts the CLI as that user with a filtered token (`CreateProcessWithLogonW`, then
`runas /trustlevel:0x20000` as the fallback). Step 0 of G11 measures which of the two gives a token with
Administrators as deny-only. The result is `RESULT|filtered-admin|<tier the service logged>`. Pass is
`StandardUser` for an intent whose tier is Admin, and the Event Log refusal line. The script deletes the user at the end.

### Remote pipe

The CI case uses an SMB loopback open, which is a NETWORK logon on the same host. The harness case opens the pipe
from a different host, so it also covers the firewall and the SMB server path.

1. The verify script allows inbound SMB (TCP 445) on net1 only, for this run.
2. The driver runs, on the peer: `smbclient //<clone net1 address>/IPC$` with the `harness` user. This must
   connect (`RESULT|remote-ipc|ok`). If it does not connect, the case is `skip`, not `pass`: a closed port
   proves nothing about the pipe.
3. The driver opens `\pipe\NetPaw` over that session (`rpcclient` or `smbclient` with a named-pipe open).
   Pass is an access-denied status (`RESULT|remote-pipe|denied`). The service log must show no request from
   that open.

**Open: how the driver runs a command on the peer.** CT 9169 is on `vmbr-nptest` only. It holds no harness key, and
`pve-harness-setup.sh` installs only dnsmasq, smbclient and samba-common-bin (not measured: whether its Debian template has an sshd). The token
cannot run a command in a container (the pve API has no exec call for LXC). The driver uses root ssh for reads only.

| option | needs | against |
|---|---|---|
| 1. sshd and the harness public key on CT 9169; the driver reaches it with `ssh -J harness@<clone>` (recommended) | a one-time change in CT 9169 (operator OK) | the clone becomes a jump host for the run |
| 2. `pct exec 9169 -- smbclient …` over root ssh | nothing new | breaks the rule that root ssh only reads |
| 3. a second Windows clone opens `\\<clone>\pipe\NetPaw` | nothing new on the peer | two clones at a time: double load on pve |

The driver code for this case waits for the operator's choice.

### Upgrade and rollback

The driver downloads the old MSIs from the GitHub releases and checks them with `tools/verify-release.sh`
(Authenticode, and each SHA-256 against the release's `SIGNATURES.md`). A release that does not verify stops the run. No MSI is kept in the repo. Each phase is one call of
`vm-verify.ps1`. The call with no `-Msi` and no `-Build` checks an install that is already there:

1. `-Msi NetPaw-0.13.3.msi` → install, then write the fixture (one setting, one user profile, one managed profile).
2. `-Msi NetPaw-<rc>.msi` → upgrade, then compare with the fixture (`RESULT|upgrade-0.13.3|…`).
3. A fresh clone does the same from 0.14.0.
4. On the rc: uninstall, then `-Msi NetPaw-0.15.x.msi`, then compare (`RESULT|rollback|…`).

A clone is used once. A second upgrade path gets a second clone. One run with all paths uses 3 clones, one at a
time, never in parallel.

## Evidence

- Each line is `RESULT|key|value`. The value of a failed check starts with `FAIL`. A skipped case says `skip` and why.
- The driver writes all lines of a run to `/var/lib/netpaw-harness/<run>/result.txt` on the host that runs it. It also writes the
  head commit, the MSI hashes, the template build date and the gate readings.
- The run passes only if the verify script exits 0, no line is `FAIL`, and every required key has a line. A missing
  line is a fail. The driver prints its verdict as `RESULT|judge|pass` or `RESULT|judge|fail` (list `REQUIRED` in
  `tools/vm-harness.sh`; each new case adds its key there).
- The orchestrator reads the result file for the rc. A copy of the lines goes into the PR or the release notes
  that claim the result. That follows the PLAN-v1.0 rule: VM evidence is the printed lines, not a summary.

## Schedule

G11a planned the driver on n4. The merged driver runs on the claude box: it reads `pve.harness_token` and
`pve.harness_ssh_key` through the vault there. Two options for the nightly start:

| option | for | against |
|---|---|---|
| A. systemd timer on the claude box (recommended) | no code moves; the pve token and the ssh keys stay in the vault, out of GitHub | results are not in the GitHub UI; the driver mails a one-line result to the bus |
| B. scheduled workflow on an n4 runner label | results in the job summary | the runner pods need the token and the keys; the ARC pods are shared with other repos |

Recommendation: A. The window is 02:30–07:00 Berlin, after PawCheck's 00:30–02:30 window. The gates refuse a run
on high load, and that is expected: G11a measured pve load1 at 26–40. If the gates refuse most nights, the timer
moves to weekly.

## What the operator must give

1. **Template build.** A typed OK in the running session for `run-template-build.sh all` (it calls
   `make-unattend-iso.sh` and `build-template.sh` on pve), inside 02:30–07:00 Berlin, with pve load1 < 20.
   It stages the harness ssh key on pve for the build and removes it after (three ways, see G11a).
2. **First run.** An OK for the first `vm-harness.sh --run --msi <0.16 msi>` and the G11a Step 0 measurements.
   After it passes, the two `/etc/network/interfaces` backups on pve can go (G11a step 2 note).
3. **Schedule.** Option A or B above, and an OK that the destroy path runs unattended at night.
4. **Peer access for the remote-pipe case.** Option 1, 2 or 3 in "Remote pipe". Option 1 needs an OK for the
   change in CT 9169.
5. **Template refresh.** A standing OK, or one OK each time, for a monthly template rebuild (Windows updates).
6. **Template change for `npadmin`.** None. The verify script creates and deletes that user in each clone.

The operator does not need to give a licence (q-ef7c: clones may run unactivated) or new pve objects (q-6364:
the bridge, pool, token and peer are applied).

## Order of work

1. Code without a VM, each as its own PR: the remote-pipe steps in the driver, the filtered-admin and
   upgrade/rollback phases in the verify script, the result file and the missing-line rule. Every new step gets a
   `--selftest` path in the driver that runs without pve.
2. Template build (operator item 1).
3. First run and Step 0 numbers into PLAN-G11a (operator item 2).
4. The new cases on the VM, one at a time. Any measured deviation goes into this page.
5. Schedule (operator item 3). Then the harness is green on the rc, as the 1.0 exit list needs.

## Risks

- **pve load.** The gate may refuse most nights. The result file records each refusal, so a missing run is
  visible.
- **Filtered token.** If no headless mechanism gives a filtered token in a clone, the case stays a manual check in
  the rc pass, and this page records the reason.
- **SMB on net1.** The run opens TCP 445 on the isolated bridge only. The clone is destroyed after the run. The
  firewall rule names net1's interface, and the verify script checks that net0 has no new rule.
- **Old MSIs.** An old MSI can use an older pipe protocol. The upgrade case checks the data on disk, not an old client
  against the new service.
- **Shared password.** Clones share the template's admin password (m-8466). This is acceptable only while net1 is
  on the isolated bridge. The wrong-bridge guard enforces that.

## Not in scope

- Windows 10 (not a supported build, PLAN-v1.0).
- A dedicated management bridge for net0 (not part of q-6364; the guard is the control).
- Running the harness on GitHub-hosted runners (no nested virtualization, no second host).
