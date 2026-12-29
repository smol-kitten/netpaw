# Support policy

This page tells you which Windows builds NetPaw supports, which runtime it needs, and what happens when the
tray, the CLI and the service are not the same version. It is the "support policy" item of the 1.0 bar
(`docs/PLAN-v1.0.md`, M5).

**Status:** the build list comes from the 1.0 plan. The two deprecation windows and the .NET move were accepted
in the review of #173 (2026-12-29).

## Supported Windows builds

| Build | Status |
|---|---|
| Windows 11 23H2 and later | supported |
| Windows Server 2022 and later | supported |
| Windows 10 | not tested and not supported. Microsoft ended support on 2025-10-14. Nothing blocks the install |

LLDP/CDP discovery uses the built-in `pktmon`. NetPaw finds the converter verb (`etl2pcap` or `pcapng`)
from `pktmon help` and does not guess it.

## Runtime

NetPaw targets **.NET 11** (`net11.0`, the tray `net11.0-windows`). It moved from .NET 10 LTS to .NET 11 in
December 2026. .NET 11 is a Standard Term Support (STS) release. Microsoft publishes its end-of-support date on
the [.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) page. NetPaw moves to a
supported .NET release before that date.

The MSI needs the .NET 11 Desktop Runtime. The winget package declares it as a dependency
(`Microsoft.DotNet.DesktopRuntime.11`).

## Mixed versions: tray, CLI and service

The tray and `netpaw-cli` talk to the NetPaw service over the named pipe `NetPaw`, one JSON line per message
(`src/NetPaw.Core/Ipc/ServiceProtocol.cs`). Each request carries a protocol version `v`.

| Client speaks | The service does |
|---|---|
| the current version (v2) | answers every request |
| the previous version (v1, NetPaw 0.16 and older) | answers **Status** only, so the old client can say "upgrade". Every change is refused: `protocol v1 is no longer accepted for changes: upgrade the client (service speaks v2)` |
| any other version | refuses: `protocol version N is not supported (service speaks 2)` |

`netpaw-cli service status` prints the service version and its protocol version.

**Deprecation window.** When the protocol version goes up, the service keeps the previous version for Status
for at least one minor release. Changes through the previous version are refused at once. A change that the
service cannot address by adapter identity must never reach it (G5, `docs/DESIGN-G5-adapter-identity.md`).

## Machine policy schema

Policy lives under `HKLM\Software\Policies\NetPaw` (`docs/policy.md`, `docs/ENTERPRISE.md`). The string value
`PolicySchemaVersion` names the schema the policy was written for.

- This build understands `1`. A missing value counts as `1`, so a policy written before the marker existed
  stays valid.
- Any other value makes the **whole** policy invalid. The service then uses the last policy that read cleanly
  (its last-known-good cache), or the default tier table when there is none, and writes an audit line. A newer
  policy is never half-applied.

**Deprecation window.** A new schema version is accepted next to the old one for at least one minor release
before the old one is refused. This needs code when schema 2 comes: today the service accepts exactly one value
(`PolicyTiers.SchemaSupported`).

## Data on disk

The goal for 1.0 is that profiles, settings and the service store keep a format that the previous release can
still read, so you can roll back by uninstalling and installing the previous MSI. This is not verified yet: G5
adds the adapter identity to profiles (`docs/PLAN-v1.0.md`), and the rollback test on the G11 harness is still
open. What stays on disk after an uninstall: `docs/ENTERPRISE.md`, "What uninstall keeps". A profile pack
(`docs/PACK-FORMAT.md`) carries its own `"version"` field.

## Security fixes

Report a vulnerability as described in `SECURITY.md`. Its "Supported versions" table says which releases get security fixes, and "Fix targets" says how fast.
