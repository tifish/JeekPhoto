# Integration test against real Windows firewall rules, scoped to disposable application paths.
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$id = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$fixture = Join-Path $root "artifacts\firewall-tests\$id"
$scripts = Join-Path $fixture 'Scripts'
[void](New-Item -ItemType Directory -Force -Path $scripts)
Copy-Item -LiteralPath (Join-Path $root 'bin\Scripts\Firewall.ps1') -Destination $scripts
$scriptPath = Join-Path $scripts 'Firewall.ps1'
$program = Join-Path $fixture 'JeekPhoto.exe'
$otherProgram = Join-Path $fixture 'Other.exe'
[IO.File]::WriteAllBytes($program, [byte[]]@())
[IO.File]::WriteAllBytes($otherProgram, [byte[]]@())
$ruleName = "JeekPhoto (Debug $id)"
$managed = "$ruleName HTTPS"
$automatic = "TCP Query User{$([Guid]::NewGuid())}$program"
$other = "TCP Query User{$([Guid]::NewGuid())}$otherProgram"
$customOtherPort = "JeekPhoto test $id other port"
$customCurrentPort = "JeekPhoto test $id current port"
$created = @($managed, $automatic, $other, $customOtherPort, $customCurrentPort)

function Check([bool]$condition, [string]$message) {
    if (!$condition) { throw "FAIL: $message" }
    "PASS: $message"
}
function Inspect([int]$Port, [switch]$Repair) {
    $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $scriptPath, '-Port', $Port, '-RuleName', $ruleName)
    if ($Repair) { $arguments += '-Repair' }
    $output = & powershell.exe @arguments
    return $output | ConvertFrom-Json
}
function AddBlock([string]$Name, [string]$ProgramPath, [string]$LocalPort = 'Any') {
    New-NetFirewallRule -Name $Name -DisplayName $Name -Program $ProgramPath -Direction Inbound -Action Block `
        -Protocol TCP -LocalPort $LocalPort -Profile Any | Out-Null
}
try {
    Check ((Inspect 52181).state -eq 'repair_needed') 'Missing rule requests repair'
    AddBlock $automatic $program
    AddBlock $other $otherProgram
    AddBlock $customOtherPort $program '52989'
    Check ((Inspect 52181).automaticBlockCount -eq 1) 'Windows-generated TCP block is detected'
    Check ((Inspect 52181 -Repair).ready -eq $true) 'Repair creates the scoped allow rule and removes the automatic block'
    Check (@(Get-NetFirewallRule -Name $automatic -ErrorAction SilentlyContinue).Count -eq 0) 'Automatic block was removed'
    Check (@(Get-NetFirewallRule -Name $other).Count -eq 1) 'Other executable is untouched'
    Check (@(Get-NetFirewallRule -Name $customOtherPort).Count -eq 1) 'Custom block on another port is untouched'
    Check ((Inspect 52181 -Repair).ready -eq $true) 'Repeated repair is idempotent'
    try {
        function Get-NetFirewallApplicationFilter { throw [UnauthorizedAccessException]::new('Simulated CIM access denial') }
        $fallback = (& $scriptPath -Port 52181 -RuleName $ruleName) | ConvertFrom-Json
        Check ($fallback.ready -eq $true) 'Read-only COM fallback recognizes the correct rule without elevation'
    } finally { Remove-Item Function:Get-NetFirewallApplicationFilter }
    AddBlock $customCurrentPort $program '52181'
    Check ((Inspect 52181 -Repair).state -eq 'blocked') 'Custom block is reported instead of overridden'
    Check (@(Get-NetFirewallRule -Name $customCurrentPort).Count -eq 1) 'Custom block remains intact'
    Remove-NetFirewallRule -Name $customCurrentPort
    Check ((Inspect 52182 -Repair).ready -eq $true) 'Port changes update the existing managed rule'
    $portFilter = Get-NetFirewallRule -Name $managed | Get-NetFirewallPortFilter
    Check ([string]$portFilter.LocalPort -eq '52182') 'Only the new port is in the managed rule'
    $application = Get-NetFirewallRule -Name $managed | Get-NetFirewallApplicationFilter
    Check ($application.Program -eq $program) 'Allow rule is scoped to the fixture executable'
    Remove-NetFirewallRule -Name $managed
    New-NetFirewallRule -Name $managed -DisplayName $managed -Program $otherProgram -Direction Inbound -Action Allow `
        -Protocol TCP -LocalPort 52182 -Profile Any | Out-Null
    Check ((Inspect 52182 -Repair).state -eq 'error') 'Name collision with another executable is refused'
    $application = Get-NetFirewallRule -Name $managed | Get-NetFirewallApplicationFilter
    Check ($application.Program -eq $otherProgram) 'Colliding rule is unchanged'
} finally {
    foreach ($name in $created) {
        Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    }
    if (Test-Path $fixture) { Remove-Item -Recurse -Force $fixture -ErrorAction SilentlyContinue }
}
