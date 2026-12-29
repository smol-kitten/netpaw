# DESIGN-G11 upgrade/rollback phase, run inside a harness clone (one clone per path, never reused). Prints RESULT|key|value
# lines; exit 0 only when every check of the phase passed. A failed value starts with FAIL. Each call is one phase:
#
#   -Phase old      -Msi <old.msi>                 install the old MSI, write the fixture, record it in C:\harness\fixture.json
#   -Phase upgrade  -Msi <rc.msi>                  install the rc over it (MSI major upgrade), compare with the fixture
#   -Phase rollback -Msi <rc.msi> -OldMsi <old>    uninstall the rc, install the old MSI again, compare with the fixture
#
# The fixture is one user profile (profiles.json in %APPDATA%\NetPaw of the ssh user) and one managed profile
# (C:\ProgramData\NetPaw\profiles.d\harness-upgrade.json, owned by Administrators). PLAN-v1.0: the data schema does not
# change, so the two profile files must keep their SHA-256 and both profiles must still be listed. settings.json is
# compared too, but a change there is reported, not failed: the service may write defaults at first start.
# This script applies nothing to a NIC.
param([Parameter(Mandatory)][ValidateSet('old', 'upgrade', 'rollback')][string]$Phase,
      [Parameter(Mandatory)][string]$Msi, [string]$OldMsi, [string]$Label = $Phase)
$ErrorActionPreference = 'Continue'; $fail = 0
function R($k, $v) { "RESULT|$k|$v" }
function Bad($k, $v) { R $k "FAIL $v"; $script:fail++ }
$dir = 'C:\Program Files\NetPaw'; $cli = Join-Path $dir 'netpaw-cli.exe'
$userFile = Join-Path $env:APPDATA 'NetPaw\profiles.json'; $settings = Join-Path $env:APPDATA 'NetPaw\settings.json'
$managed = 'C:\ProgramData\NetPaw\profiles.d\harness-upgrade.json'; $fx = 'C:\harness\fixture.json'
function Hash($f) { if (Test-Path $f) { (Get-FileHash $f -Algorithm SHA256).Hash } else { 'missing' } }
function Msiexec($verb, $file, $log) {
  (Start-Process msiexec.exe -ArgumentList "$verb `"$file`" /qn /norestart /l*v C:\harness\$log" -Wait -PassThru).ExitCode }
function Service-Up($k) {
  for ($i = 0; $i -lt 15; $i++) { $s = Get-Service netpaw-svc -ErrorAction SilentlyContinue; if ($s.Status -eq 'Running') { break }; Start-Sleep 2 }
  if ($s.Status -eq 'Running') { R $k 'running' } else { Bad $k "status=$($s.Status)" } }

if (-not (Test-Path $Msi)) { Bad "$Label-msi" "missing $Msi"; R 'summary' "fail=$fail"; exit 1 }

if ($Phase -eq 'old') {
  $rc = Msiexec '/i' $Msi "$Label-install.log"
  if ($rc -ne 0) { Bad "$Label-install" "msiexec exit $rc"; R 'summary' "fail=$fail"; exit 1 }
  R "$Label-install" 'msiexec exit 0'; Service-Up "$Label-service"
  R "$Label-version" ((& $cli --version 2>&1) -join ' ')
  $p = @(@{ Name = 'harness-upgrade-user'; Dhcp = $true })
  $p | ConvertTo-Json -Depth 5 | Set-Content C:\harness\upgrade-profile.json -Encoding UTF8
  $imp = & $cli import C:\harness\upgrade-profile.json 2>&1
  if ($LASTEXITCODE -eq 0) { R "$Label-import" 'rc=0' } else { Bad "$Label-import" "rc=$LASTEXITCODE $($imp -join ' ')" }
  New-Item -ItemType Directory -Force (Split-Path $managed) | Out-Null
  '[{ "name": "harness-upgrade-managed", "addresses": [{ "address": "192.0.2.60", "prefixLength": 24 }] }]' | Set-Content $managed -Encoding UTF8
  $acl = Get-Acl $managed; $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544'))); Set-Acl $managed $acl
  $list = (& $cli list 2>&1) -join ' '
  foreach ($n in 'harness-upgrade-user', 'harness-upgrade-managed') {
    if ($list -match [regex]::Escape($n)) { R "$Label-listed" "$n" } else { Bad "$Label-listed" "$n not in: $list" } }
  [ordered]@{ user = Hash $userFile; managed = Hash $managed; settings = Hash $settings; version = ((& $cli --version 2>&1) -join ' ') } |
    ConvertTo-Json | Set-Content $fx -Encoding UTF8
  $short = { param($h) if ($h.Length -gt 8) { $h.Substring(0, 8) } else { $h } }
  $fu = Hash $userFile; $fm = Hash $managed
  if ($fu -eq 'missing' -or $fm -eq 'missing') { Bad "$Label-fixture" "user=$fu managed=$fm" }
  else { R "$Label-fixture" "user=$(& $short $fu) managed=$(& $short $fm) settings=$(& $short (Hash $settings))" }
} else {
  if (-not (Test-Path $fx)) { Bad "$Label-fixture" "missing $fx (run -Phase old first on this clone)"; R 'summary' "fail=$fail"; exit 1 }
  $want = Get-Content $fx -Raw | ConvertFrom-Json
  if ($Phase -eq 'upgrade') {
    $rc = Msiexec '/i' $Msi "$Label-install.log"
    if ($rc -eq 0) { R "$Label-install" 'msiexec exit 0' } else { Bad "$Label-install" "msiexec exit $rc" }
  } else {
    if (-not $OldMsi -or -not (Test-Path $OldMsi)) { Bad "$Label-msi" "-OldMsi missing: $OldMsi"; R 'summary' "fail=$fail"; exit 1 }
    $rc = Msiexec '/x' $Msi "$Label-uninstall.log"
    if ($rc -eq 0 -and -not (Get-Service netpaw-svc -ErrorAction SilentlyContinue)) { R "$Label-uninstall" 'msiexec exit 0, service gone' }
    else { Bad "$Label-uninstall" "msiexec exit $rc" }
    foreach ($f in $userFile, $managed) { if (Test-Path $f) { R "$Label-kept" (Split-Path $f -Leaf) } else { Bad "$Label-kept" "$f removed by uninstall" } }
    $rc = Msiexec '/i' $OldMsi "$Label-install.log"
    if ($rc -eq 0) { R "$Label-install" 'msiexec exit 0 (old MSI)' } else { Bad "$Label-install" "msiexec exit $rc (old MSI)" }
  }
  Service-Up "$Label-service"
  $ver = (& $cli --version 2>&1) -join ' '
  if ($Phase -eq 'upgrade' -and $ver -eq $want.version) { Bad "$Label-version" "still $ver" }
  elseif ($Phase -eq 'rollback' -and $ver -ne $want.version) { Bad "$Label-version" "$ver, expected $($want.version)" }
  else { R "$Label-version" $ver }
  foreach ($k in 'user', 'managed') {
    $now = Hash $(if ($k -eq 'user') { $userFile } else { $managed })
    if ($now -eq $want.$k) { R "$Label-$k" 'same sha256' } else { Bad "$Label-$k" "sha256 was $($want.$k) now $now" } }
  $s = Hash $settings; R "$Label-settings" $(if ($s -eq $want.settings) { 'same sha256' } else { "changed (was $($want.settings) now $s; reported, not failed)" })
  $list = (& $cli list 2>&1) -join ' '
  foreach ($n in 'harness-upgrade-user', 'harness-upgrade-managed') {
    if ($list -match [regex]::Escape($n)) { R "$Label-listed" "$n" } else { Bad "$Label-listed" "$n not in: $list" } }
}
R 'summary' "fail=$fail"
if ($fail -gt 0) { exit 1 } else { exit 0 }
