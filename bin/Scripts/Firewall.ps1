# Runtime asset: kept directly under bin, used by the tray app with or without UAC.
param(
    [Parameter(Mandatory)][ValidateRange(1, 65535)][int]$Port,
    [Parameter(Mandatory)][ValidatePattern('^JeekPhoto(?: \(Debug [0-9a-f]{12}\))?$')][string]$RuleName,
    [switch]$Repair
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$appPath = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $PSScriptRoot) 'JeekPhoto.exe'))
$managedName = "$RuleName HTTPS"

function Test-Port($Ports) {
    foreach ($value in $Ports) {
        foreach ($part in ([string]$value -split ',')) {
            if ($part -eq 'Any' -or $part -eq [string]$Port) { return $true }
            if ($part -match '^(\d+)-(\d+)$' -and $Port -ge [int]$Matches[1] -and $Port -le [int]$Matches[2]) { return $true }
        }
    }
    return $false
}

function Inspect {
    $appRules = @(Get-NetFirewallApplicationFilter -PolicyStore ActiveStore | Where-Object {
        $_.Program -and [Environment]::ExpandEnvironmentVariables($_.Program) -eq $appPath
    } | Get-NetFirewallRule)
    $automatic = @()
    $custom = @()
    foreach ($rule in $appRules) {
        if ($rule.Direction -ne 'Inbound' -or $rule.Enabled -ne 'True' -or $rule.Action -ne 'Block') { continue }
        $filter = $rule | Get-NetFirewallPortFilter
        if ([string]$filter.Protocol -notin @('TCP', '6', 'Any', '256') -or !(Test-Port $filter.LocalPort)) { continue }
        if ($rule.Name -match '^TCP Query User\{[0-9A-Fa-f-]+\}' -and $rule.PolicyStoreSourceType -eq 'Local') {
            $automatic += $rule
        } else { $custom += $rule }
    }
    $managed = Get-NetFirewallRule -Name $managedName -ErrorAction SilentlyContinue
    $correct = $false
    if ($managed) {
        $application = $managed | Get-NetFirewallApplicationFilter
        if ([Environment]::ExpandEnvironmentVariables($application.Program) -ne $appPath) {
            throw 'The managed rule belongs to another executable; it was left unchanged.'
        }
        $filter = $managed | Get-NetFirewallPortFilter
        $addresses = $managed | Get-NetFirewallAddressFilter
        $correct = $managed.Enabled -eq 'True' -and $managed.Direction -eq 'Inbound' -and
            $managed.Action -eq 'Allow' -and [string]$managed.Profile -eq 'Any' -and
            [string]$filter.Protocol -in @('TCP', '6') -and @($filter.LocalPort).Count -eq 1 -and
            [string]$filter.LocalPort -eq [string]$Port -and [string]$addresses.RemoteAddress -eq 'Any' -and
            [string]$addresses.LocalAddress -eq 'Any'
    }
    [pscustomobject]@{ Managed = $managed; Correct = $correct; Automatic = $automatic; Custom = $custom }
}

# Some Windows installations restrict the NetSecurity CIM provider to administrators.
# COM allows a read-only check without prompting again when the managed rule is already right.
function Inspect-Com {
    $policy = New-Object -ComObject HNetCfg.FwPolicy2
    $correct = $false
    $blocked = $false
    foreach ($rule in $policy.Rules) {
        if (!$rule.ApplicationName -or [Environment]::ExpandEnvironmentVariables($rule.ApplicationName) -ne $appPath) { continue }
        if ($rule.Enabled -and $rule.Direction -eq 1 -and $rule.Action -eq 0 -and
            $rule.Protocol -in @(6, 256) -and (Test-Port ($rule.LocalPorts -replace '\*', 'Any'))) { $blocked = $true }
        if ($rule.Name -eq $managedName -and $rule.Enabled -and $rule.Direction -eq 1 -and
            $rule.Action -eq 1 -and $rule.Protocol -eq 6 -and $rule.LocalPorts -eq [string]$Port -and
            ($rule.Profiles -band 7) -eq 7 -and $rule.RemoteAddresses -in @('*', 'Any') -and
            $rule.LocalAddresses -in @('*', 'Any')) { $correct = $true }
    }
    $ready = $correct -and !$blocked
    [pscustomobject]@{
        state = $(if ($ready) { 'ready' } else { 'repair_needed' }); port = $Port; ready = $ready
        ruleName = $managedName; error = ''; automaticBlockCount = 0; customBlockCount = 0
    }
}

try {
    try { $inspection = Inspect }
    catch {
        if (!$Repair) { Inspect-Com | ConvertTo-Json -Compress; exit 0 }
        throw
    }
    if ($Repair -and $inspection.Custom.Count -eq 0) {
        if (!$inspection.Correct) {
            if ($inspection.Managed) {
                Set-NetFirewallRule -Name $managedName -Enabled True -Direction Inbound -Action Allow -Profile Any `
                    -Program $appPath -Protocol TCP -LocalPort $Port -LocalAddress Any -RemoteAddress Any | Out-Null
            } else {
                New-NetFirewallRule -Name $managedName -DisplayName $managedName -Enabled True -Direction Inbound `
                    -Action Allow -Profile Any -Program $appPath -Protocol TCP -LocalPort $Port | Out-Null
            }
        }
        foreach ($rule in $inspection.Automatic) { Remove-NetFirewallRule -Name $rule.Name }
        $inspection = Inspect
    }
    $ready = $inspection.Correct -and $inspection.Automatic.Count -eq 0 -and $inspection.Custom.Count -eq 0
    $state = if ($ready) { 'ready' } elseif ($inspection.Custom.Count) { 'blocked' } else { 'repair_needed' }
    $message = if ($inspection.Custom.Count) { 'Blocked by custom or policy rules: ' + (($inspection.Custom | Select-Object -ExpandProperty DisplayName) -join ', ') } else { '' }
    [pscustomobject]@{
        state = $state; port = $Port; ready = $ready; ruleName = $managedName; error = $message
        automaticBlockCount = $inspection.Automatic.Count; customBlockCount = $inspection.Custom.Count
    } | ConvertTo-Json -Compress
} catch {
    [pscustomobject]@{ state = 'error'; port = $Port; ready = $false; ruleName = $managedName; error = $_.Exception.Message } | ConvertTo-Json -Compress
    exit 1
}
