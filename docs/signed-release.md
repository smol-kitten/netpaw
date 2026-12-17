# Signed releases

From v0.13.1, every NetPaw release file is signed by the catboy.systems PKI. This page explains how the
signing chain works, how to check a download yourself, what the staging root means for Windows, and how
to go back.

## The chain

```
Marc Schneider Root CA R0 (Staging)          sha256 ed5eaa1b7a66e154e8c82a3d45f65ddd36a3fbbad1f41a68d2bf4334ccc2d375
├── catboy.systems CA CB0 (Staging)
│   └── per-runner issuer → 1-hour leaf "smol-kitten/netpaw"   signs the files
└── catboy.systems Timestamp CA T0 (Staging) → TSA             RFC 3161 timestamp on every signature
```

The release workflow (`.github/workflows/ci.yml`) uses the fleet workflow
`workcollection/fleet-actions/.github/workflows/catboy-sign.yml@v2.1.5`:

1. **build** (Linux runner): tests, then the framework-dependent, standalone and (optional) telemetry
   builds.
2. **sign-bin**: Authenticode on `NetPaw.exe` and `netpaw-cli.exe`. The GitHub OIDC token of the run logs
   in to the CA. The CA issues a leaf that lives for one hour. Each signature gets a timestamp, so it
   stays valid after the leaf expires.
3. **msi** (hosted Windows runner, because WiX cannot build on Linux): packs the **signed** binaries into
   the MSI and the zips. What you install or unzip is therefore signed too.
4. **sign-pkg**: Authenticode on the MSI(s). Each zip gets a detached CMS signature `<zip>.p7s` and an
   RFC 3161 token `<zip>.p7s.tsr`.
5. **verify-signed** (Linux): `tools/verify-release.sh` checks every file against R0 and checks the hashes
   in `SIGNATURES.md`. It also runs NetPaw's own update check (`netpaw-cli update verify`) on the MSI.
6. **verify-windows** (hosted Windows): `Get-AuthenticodeSignature` before and after R0 is imported, then
   install, run and uninstall the signed MSI. The installed files must have the same hashes as the signed
   files.
7. **release**: publishes the signed files, `SIGNATURES.md` (both passes), `r0.crt` and the winget facts.
   The winget `installerSha256` is the hash of the **signed** MSI.
   With the `RELEASE_DISPATCH_TOKEN` secret set it then sends a `netpaw-release` dispatch to
   `polo-nyan/catwinget` (the package source) and `smol-kitten/netpaw-site` (the download page, which tells
   `smol-kitten/netpaw-site-deploy` once its image is pushed). With only the older `CATWINGET_DISPATCH_TOKEN`
   it dispatches to catwinget alone. With neither secret the step is skipped. A repo that gets no dispatch
   picks the release up on its hourly schedule.

Signing happens on `v*` tags only. Branch and PR runs pass the same files through unsigned (gate 1), and a
tag that does not sign fails (`strict`).

## Check a download

Each release contains `SIGNATURES.md` (file, sha256, signature type) and `r0.crt`. **Check the root
first.** Its SHA-256 must be `ed5eaa1b7a66e154e8c82a3d45f65ddd36a3fbbad1f41a68d2bf4334ccc2d375`. The same
value is in this page, in `deploy/pki/r0.crt` in the repository, and in NetPaw itself
(`UpdateTrust.R0Sha256`).

### Linux (or WSL)

```sh
git clone https://github.com/smol-kitten/netpaw && cd netpaw
mkdir dl && cd dl && gh release download v0.13.1 -R smol-kitten/netpaw && cd ..
tools/verify-release.sh dl          # needs osslsigncode and openssl; exit 0 = everything verified
```

The script runs the recipe from the fleet-actions README. To check the exes inside a zip as well, unzip
it next to `SIGNATURES.md` and run the script on that folder: each exe is listed there by its path. To check a single file by hand:

```sh
cat deploy/pki/r0.crt deploy/pki/cb0.crt deploy/pki/t0.crt > tsa-ca.pem
osslsigncode verify -in NetPaw-0.13.1.msi -CAfile deploy/pki/r0.crt -TSA-CAfile tsa-ca.pem
```

### Windows

```powershell
Get-AuthenticodeSignature .\NetPaw-0.13.1.msi | Format-List Status, StatusMessage, SignerCertificate, TimeStamperCertificate
(Get-FileHash .\NetPaw-0.13.1.msi -Algorithm SHA256).Hash    # compare with SIGNATURES.md
```

With the staging root, `Status` is **UnknownError** or **NotTrusted** ("terminated in a root certificate
which is not trusted"). This is expected. Check that the signer is `smol-kitten/netpaw`, that a
timestamp signer is present and that the sha256 is in `SIGNATURES.md`. To see **Valid**, trust R0 on a
test machine (next section).

NetPaw can check an installer the same way it checks its own updates:
`netpaw-cli update verify NetPaw-0.13.1.msi SIGNATURES.md` (exit 0 = verified).

## Staging caveat: "unknown publisher"

R0 is a **staging** root. Windows does not trust it, so SmartScreen and UAC still show "Unknown
publisher" when you run a signed file. That stays until a production root exists and is trusted by the
machine (for a managed fleet: distributed by GPO or Intune). NetPaw's own update check does not depend on
the Windows store: it trusts only the roots built into it (R0 now, with a slot for the production root).

To trust R0 on a **test** machine (elevated PowerShell):

```powershell
Import-Certificate -FilePath .\r0.crt -CertStoreLocation Cert:\LocalMachine\Root
# remove it again:
Get-ChildItem Cert:\LocalMachine\Root | Where-Object Thumbprint -eq (Get-PfxCertificate .\r0.crt).Thumbprint | Remove-Item
```

Do not import a staging root on machines that you do not use for testing.

### Distributing a root to a managed fleet

When a production root exists (or for a test fleet, R0), put it in the machine **Trusted Root Certification
Authorities** store on every machine. Then SmartScreen and UAC show the publisher instead of "Unknown
publisher", and `Get-AuthenticodeSignature` reports `Valid`. The update check inside NetPaw is unaffected
either way: it pins its own roots.

- **GPO**: *Computer Configuration → Policies → Windows Settings → Security Settings → Public Key Policies →
  Trusted Root Certification Authorities → Import*, pick the `.crt`. Applies at the next policy refresh
  (`gpupdate /force` to hurry it).
- **Intune**: *Devices → Configuration → Create profile → Windows 10 and later → Templates → Trusted
  certificate*, destination store **Computer certificate store – Root**, upload the `.crt`, assign to the
  device group.
- **Check on a machine** (any user):
  ```powershell
  Get-ChildItem Cert:\LocalMachine\Root | Where-Object Thumbprint -eq (Get-PfxCertificate .\r0.crt).Thumbprint
  Get-AuthenticodeSignature "$env:ProgramFiles\NetPaw\NetPaw.exe" | Select-Object Status, StatusMessage
  ```
  `Status` is `Valid` once the root is trusted; before that it is `UnknownError` with "A certificate chain
  processed, but terminated in a root certificate which is not trusted".

SmartScreen keeps a reputation score per publisher certificate on top of trust. A freshly trusted root
stops the "Unknown publisher" line immediately; the "Windows protected your PC" interstitial can still
appear for the first downloads until the certificate has reputation, and does not appear at all for a
GPO/Intune-deployed MSI (no Mark-of-the-Web on the file).

## The update check

When the update check is on (Settings → Updates; policy `AllowUpdateCheck`), NetPaw downloads the
installer of a newer release for its own variant (`NetPaw-<v>.msi` or `NetPaw-<v>-telemetry.msi`) and
the release's `SIGNATURES.md`. It accepts only downloads from `github.com/smol-kitten/netpaw/releases`.
It offers *Install* only when all of these checks pass:

- the sha256 of the file is listed in `SIGNATURES.md`;
- the Authenticode digest of the MSI matches the signature, and the signature verifies;
- an RFC 3161 timestamp is present and covers that signature;
- the signer and the timestamp authority chain to a **pinned** root, valid at the timestamp time.

If a check fails, the balloon says **NOT verified** with the reason, and a click opens the release page.
The file is not written to disk, so nothing can run it. A verified file is checked again just before
`msiexec` starts. Releases before v0.13.1 have no `SIGNATURES.md`, so for those the balloon says "NOT
verified (unsigned release)".

VirusTotal is not part of this check: it is a one-time report per release (below), not a runtime gate.

## Rollback

The previous releases stay on the releases page (v0.13.3 is the last 0.13; releases before v0.13.3 were
removed as insecure). The MSI refuses a downgrade (major-upgrade table), so **uninstall first**: uninstall NetPaw and
install the older MSI, or unzip the older zip. The settings in `%APPDATA%\NetPaw` stay in place. The
older version does not install updates; it only links to the release page.

If a signed release itself is bad, publish a fixed one under a new tag. Never replace the assets of a
published release: the winget manifest and `SIGNATURES.md` refer to the exact bytes.

## Release record

| release | verify-signed | verify-windows | VirusTotal |
|---|---|---|---|
| v0.13.0-rc.3 (prerelease, [run 36892929504](https://github.com/smol-kitten/netpaw/actions/runs/36892929504)) | 20 verified, 0 failed (osslsigncode 2.8); `update verify` ok on both MSIs | UnknownError → R0 imported → Valid; signed MSI installs; installed hashes = signed | not scanned (prerelease) |
| v0.13.0 (tag only, **not released**, [run 36895030867](https://github.com/smol-kitten/netpaw/actions/runs/36895030867)) | failed by the artifact guard: the pkg pass signed and uploaded files a previous non-tag run left on the runner (`NetPaw-0.0.0.msi` + six exes) | passed | — |
| [v0.13.1](https://github.com/smol-kitten/netpaw/releases/tag/v0.13.1) ([run 36908662312](https://github.com/smol-kitten/netpaw/actions/runs/36908662312)) | 20 verified, 0 failed; artifact guard clean with both signing passes on one runner (catboy-sign v2.1.6); `update verify` ok | passed | 0 detections, table below |

### VirusTotal, v0.13.1

Scanned once after the release with `tools/vt-scan.py` (2026-10-01). The installed `NetPaw.exe` and
`netpaw-cli.exe` have the same bytes as the files below; the verify-windows job checks this.

| file | sha256 | VirusTotal | detections |
|---|---|---|---|
| `NetPaw-0.13.1.msi` | `ef8a240bf9de1134bd8a5fbfd645d66f91a7977a7db1427fba8c18b8da960df1` | [report](https://www.virustotal.com/gui/file/ef8a240bf9de1134bd8a5fbfd645d66f91a7977a7db1427fba8c18b8da960df1) | 0/63 |
| `NetPaw-0.13.1-telemetry.msi` | `b98493c5916c532ee87b3e04f70e332c8e9c95426207061c3a89a45e351b9af1` | [report](https://www.virustotal.com/gui/file/b98493c5916c532ee87b3e04f70e332c8e9c95426207061c3a89a45e351b9af1) | 0/63 |
| `NetPaw.exe` | `a49943aff8a9422b80062db8d9ea533e1797f14dad666ce19741ed4a555ef815` | [report](https://www.virustotal.com/gui/file/a49943aff8a9422b80062db8d9ea533e1797f14dad666ce19741ed4a555ef815) | 0/71 |
| `netpaw-cli.exe` | `6db4b5119ed6bdf24e5d4da3e25353bd3b4b89a9b7e2e31b8a5feb47f365216e` | [report](https://www.virustotal.com/gui/file/6db4b5119ed6bdf24e5d4da3e25353bd3b4b89a9b7e2e31b8a5feb47f365216e) | 0/71 |

If a later scan flags a file, report it as a false positive to the vendor that flagged it (for example
Microsoft: https://www.microsoft.com/wdsi/filesubmission). Include the release URL and `SIGNATURES.md`.

Notes from the release candidates:

- rc.1: signing worked, including the MSI. Verification failed because the R0/CB0/T0 files were DER, not
  PEM, and because osslsigncode's own CRL downloads failed intermittently. Fixed in #65.
- rc.2: both signing passes ran on the same runner. The second signed artifact then also held the
  first pass's files, because catboy-sign v2.1.5 does not clean its `dist/` folder. Since #66 the release
  fails when a signed artifact holds a file that did not go in. One runner had no osslsigncode, so the
  job now installs it.
- v0.13.0: the pkg pass ran on a runner that still held a `dist/` from an earlier non-tag run. Those
  files were signed with the release identity, and the guard from #66 failed the release. The signed
  artifact was deleted. catboy-sign v2.1.6 empties `dist/` first; v0.13.1 is the first release built with it.
- None of these was published. The release job runs only after both verify jobs pass.
