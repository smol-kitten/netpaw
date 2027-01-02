# Security policy

## Reporting a vulnerability

Use GitHub's private vulnerability reporting on this repository (Security → Report a vulnerability).
Do not open a public issue for a security problem. You get an acknowledgement within 3 working days.

## Supported versions

| Version | Supported |
|---|---|
| 0.15.x | Yes |
| 0.14.x | Security fixes until 0.16.0 ships |
| 0.13.3 | No |
| < 0.13.3 | No — removed from the releases page; a local user could gain administrator rights through a planted profile. Update. |

## Fix targets

Critical (local privilege escalation, code execution as the service): a fixed release within 7 days.
High (bypass of a policy tier, a signature check or the pipe ACL): within 30 days. Others: the next
release.

## What a release guarantees

Every release is Authenticode-signed with an RFC 3161 timestamp and comes with `SIGNATURES.md`
(SHA-256 of each asset) and a verification recipe (`docs/signed-release.md`). The winget manifest
refers to the exact signed bytes. The threat model is in `docs/threat-model.md`.

## Build pipeline actions

The CI workflows call the fleet's shared actions (`workcollection/fleet-actions`) by an exact release tag, for
example `@v2.4.0`, not by a commit SHA. Those tags cannot change: the fleet-actions repository has an active
ruleset for `refs/tags/v*` (no deletion, no update, no non-fast-forward, no bypass actor). Dependabot raises the
tag. Code scanning flags these calls as `actions/unpinned-tag`; the alerts are dismissed as "won't fix" with
this reason (decision 2026-12-22). Third-party actions from `actions/*` are used by major tag.
