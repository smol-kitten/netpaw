<#
.SYNOPSIS
  Sets NetPaw machine policy without GPO/ADMX (Intune platform script, run as SYSTEM).
  Edit the hashtable. A missing key is removed, so the script is the single source of truth, with one
  exception: a Tier.* value is removed only when the hashtable sets it to $null. A tier that an admin set by hand
  or by GPO stays, and the script names it in its output (review of #174).
#>
$ErrorActionPreference = 'Stop'
$policy = @{
    # WorkAdapter        = 'Ethernet'
    # PanelHotkey        = 'Ctrl+Alt+N'
    ConfirmBeforeApply   = 0
    RepoUrls             = @('https://raw.githubusercontent.com/smol-kitten/netpaw/main/packs/community/index.json')
    AllowUserProfiles    = 1
    AllowUserRepos       = 1
    AllowReach           = 1
    AllowTempAddresses   = 1
    AllowDhcp            = 1
    AllowUnsignedRepos   = 1
    AllowTelemetry       = 1
    AllowAutoSwitch      = 1
    AllowScan            = 1
    AllowCapture         = 1
    AllowUpdateCheck     = 0   # managed fleets update through Intune, not a toast
    AllowIntentWatch     = 1
    AllowCatWingetUpdate = 1   # 0 = the service refuses 'Update from CatWinget'; 'Tier.InstallUpdate' = 'Admin' (default) or 'NetworkConfigOperators'
    # CommitConfirmMinSeconds = 60   # 5..600: the service reverts an apply/DHCP/reach/revert the user does not keep within N s; unset = off
    # Per-intent tiers (docs/policy.md): 'StandardUser' | 'NetworkConfigOperators' | 'Admin'. Not listed = left as it is
    # on the device; $null = removed (back to the default tier).
    # 'Tier.ApplyProfile' = 'NetworkConfigOperators'
    # 'Tier.Dhcp' = 'NetworkConfigOperators'
    # 'Tier.Reach' = 'NetworkConfigOperators'
    # 'Tier.Renew' = 'NetworkConfigOperators'
    # 'Tier.ClearTemp' = 'NetworkConfigOperators'
    # 'Tier.DeleteRoute' = 'NetworkConfigOperators'
    # 'Tier.ResetAdapter' = 'NetworkConfigOperators'
    # 'Tier.Release' = 'NetworkConfigOperators'
    # 'Tier.Prefer' = 'NetworkConfigOperators'
    # 'Tier.SetMtu' = 'NetworkConfigOperators'
    # 'Tier.VirtualUnlock' = 'NetworkConfigOperators'
    # 'Tier.Capture' = 'NetworkConfigOperators'
    # 'Tier.RevertLastApply' = 'NetworkConfigOperators'
    # 'Tier.ConfirmApply' = 'NetworkConfigOperators'
}
$key = 'HKLM:\SOFTWARE\Policies\NetPaw'
$kept = @()
New-Item -Path $key -Force | Out-Null
foreach ($name in 'WorkAdapter','PanelHotkey','ConfirmBeforeApply','RepoUrls','AllowUserProfiles','AllowUserRepos','AllowReach','AllowTempAddresses','AllowDhcp','AllowUnsignedRepos','AllowTelemetry','AllowAutoSwitch','AllowScan','AllowCapture','AllowUpdateCheck','AllowIntentWatch','AllowCatWingetUpdate','CommitConfirmMinSeconds','Tier.ApplyProfile','Tier.Dhcp','Tier.Reach','Tier.Renew','Tier.ClearTemp','Tier.DeleteRoute','Tier.ResetAdapter','Tier.Release','Tier.Prefer','Tier.SetMtu','Tier.VirtualUnlock','Tier.InstallUpdate','Tier.Capture','Tier.RevertLastApply','Tier.ConfirmApply') {
    if ($policy.ContainsKey($name) -and $null -eq $policy[$name]) {
        Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue
    } elseif ($policy.ContainsKey($name)) {
        $v = $policy[$name]
        $type = if ($v -is [array]) { 'MultiString' } elseif ($v -is [int]) { 'DWord' } else { 'String' }
        New-ItemProperty -Path $key -Name $name -Value $v -PropertyType $type -Force | Out-Null
    } elseif ($name -like 'Tier.*') {
        if ($null -ne (Get-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue)) { $kept += $name }
    } else {
        Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue
    }
}
Write-Output "NetPaw policy set: $($policy.Keys -join ', ')"
if ($kept.Count -gt 0) { Write-Output "NetPaw tiers not in this script, left as they are: $($kept -join ', ') (set a tier to `$null to remove it)" }
