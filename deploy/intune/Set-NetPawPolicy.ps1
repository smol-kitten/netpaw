<#
.SYNOPSIS
  Sets NetPaw machine policy without GPO/ADMX (Intune platform script, run as SYSTEM).
  Edit the hashtable. Missing keys are removed so the script is the single source of truth.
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
}
$key = 'HKLM:\SOFTWARE\Policies\NetPaw'
New-Item -Path $key -Force | Out-Null
foreach ($name in 'WorkAdapter','PanelHotkey','ConfirmBeforeApply','RepoUrls','AllowUserProfiles','AllowUserRepos','AllowReach','AllowTempAddresses','AllowDhcp','AllowUnsignedRepos','AllowTelemetry','AllowAutoSwitch','AllowScan','AllowCapture','AllowUpdateCheck','AllowIntentWatch','AllowCatWingetUpdate','CommitConfirmMinSeconds','Tier.InstallUpdate') {
    if ($policy.ContainsKey($name)) {
        $v = $policy[$name]
        $type = if ($v -is [array]) { 'MultiString' } elseif ($v -is [int]) { 'DWord' } else { 'String' }
        New-ItemProperty -Path $key -Name $name -Value $v -PropertyType $type -Force | Out-Null
    } else {
        Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue
    }
}
Write-Output "NetPaw policy set: $($policy.Keys -join ', ')"
