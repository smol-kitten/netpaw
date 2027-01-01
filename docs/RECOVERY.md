# Recovery and rollback runbook

What to do when a network change from NetPaw went wrong, when the service stopped during a change, and how to go
back to an older NetPaw release. It is the "rollback/recovery runbook" item of the 1.0 bar (`docs/PLAN-v1.0.md`,
M5). Commands are for an elevated or a standard-user prompt as noted. `-a X` names the adapter.

## 1. A change went wrong, and you can still use the machine

Undo the last apply:

- Tray: **Revert last apply**.
- CLI: `netpaw-cli revert`

The service puts the adapter of the last apply back to the state from before it: DHCP on or off, the IPv4
addresses, the first gateway and the DNS servers. It reads this from `last-apply.json`, which it writes before the
first command of every apply. Revert needs the NetPaw service (the MSI install); a portable copy cannot revert.

A revert is an apply too. It writes its own snapshot first, so a second revert undoes the first one.

## 2. You change the network you are connected through (RDP, remote shell)

Use a commit-confirm window, so the service reverts on its own if you lose the connection:

1. Apply with a window: `netpaw-cli apply <profile> --confirm 60` (also `dhcp` and `revert`). In the tray, set the
   window in Settings. An admin can force a minimum with the policy `CommitConfirmMinSeconds` (`docs/ENTERPRISE.md`).
2. If the connection still works, keep the change: `netpaw-cli confirm` (with `-a X` when two windows are armed).
3. If you do not confirm, the service reverts when the window ends. It also reverts early when the gateway and the
   DNS server stop answering (after a short settle time, on three checks in a row).

`netpaw-cli service status` shows an armed window and the seconds left. Details: `docs/DESIGN-G4-commit-confirm.md`.

## 3. Get an adapter back by hand

When NetPaw itself cannot help (no service, a broken install), set the adapter back to DHCP with Windows' own
tools, from an elevated prompt:

```
netsh interface ipv4 set address name="X" source=dhcp
netsh interface ipv4 set dnsservers name="X" source=dhcp
```

With NetPaw working, `netpaw-cli dhcp -a X` does the same through the service. If the adapter still shows the old
address or two gateways, `netpaw-cli reset -a X` disables and enables it.

## 4. The service stopped during a change

A change runs under a journal (`inflight.json` in `%ProgramData%\NetPaw\service\`). If the service stops in the
middle (crash, power loss), it finds the journal at the next start. It renames the file to
`interrupted-<UTC time>.json` in the same folder, so you can read it, and writes an audit line. A commit-confirm
window that was armed is settled at start too: one past its deadline, or one that was being reverted, is reverted
now. Any other window gets its remaining time again, with a fresh settle time.

The adapter can be half changed. Check it with `netpaw-cli service status` and the tray, then use
`netpaw-cli revert` (section 1): `last-apply.json` was written before the first command, so it still holds the
state from before the interrupted change.

## 5. A policy change locks users out

The service reads `HKLM\Software\Policies\NetPaw` on every request. If the policy is unreadable or invalid, the
service uses the last policy that read cleanly, or the default tiers when there is none. It never falls back to
"deny all" (`docs/policy.md`). To undo a policy, remove the value through your GPO or Intune tooling
(`docs/ENTERPRISE.md`). The next request reads the new policy, and its audit line names the change.

## 6. Go back to an older NetPaw release

1. Uninstall: `msiexec /x` with the product, or *Settings → Apps*.
2. Install the previous MSI from the releases page.

An uninstall keeps your profiles, settings and the service store (`docs/ENTERPRISE.md`, "What uninstall keeps").
That an older release can still read them is a goal for 1.0, and it is not verified yet (the rollback test on the
G11 harness is open). So keep a copy of `%ProgramData%\NetPaw\profiles.d\` and `%APPDATA%\NetPaw\` before you roll back.
