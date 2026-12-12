# Exercise this worktree's Debug scheduler and measure process I/O for repeated status reads.
# Synthetic activity always expires and is restored in finally; no photo files are changed.
$ErrorActionPreference = 'Stop'
function Call-Debug([string]$tool, [hashtable]$arguments = @{}) {
    $global:LASTEXITCODE = 0
    $result = & "$PSScriptRoot\DebugMcp.ps1" $tool ($arguments | ConvertTo-Json -Compress) -TimeoutSeconds 20
    if ($LASTEXITCODE -ne 0) { throw "Debug MCP $tool failed: $result" }
    return ($result -join "`n") | ConvertFrom-Json
}
if (-not ('BackgroundIoProbe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class BackgroundIoProbe {
    [StructLayout(LayoutKind.Sequential)] public struct Counters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetProcessIoCounters(IntPtr handle, out Counters counters);
    public static Counters Read(IntPtr handle) { if (!GetProcessIoCounters(handle, out var value)) throw new System.ComponentModel.Win32Exception(); return value; }
}
'@
}
$global:LASTEXITCODE = 0
$description = & "$PSScriptRoot\DebugMcp.ps1" describe '{}' -TimeoutSeconds 20
if ($LASTEXITCODE -ne 0) { throw "Debug MCP describe failed: $description" }
$processId = [int]([regex]::Match(($description -join "`n"), 'ProcessId: (\d+)').Groups[1].Value)
$process = Get-Process -Id $processId
$expectedPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\bin\JeekPhoto.exe'))
if ($process.Path -ne $expectedPath) { throw 'Debug MCP returned a different worktree.' }
try {
    # Warm startup and cached status once. This is deliberately bounded to the test lifetime.
    $active = Call-Debug background_activity @{scenario='active';seconds=120}
    $maximum = (Call-Debug server_status).settings.MaxParallelism
    if ($active.allowedParallelism -ne [Math]::Max(1, [int][Math]::Floor($maximum / 4))) { throw 'Active mode did not throttle.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    do {
        Start-Sleep -Seconds 1
        $status = Call-Debug server_status
    } while (($status.status.LastScanFinished -eq $null -or $status.status.Scanning) -and [DateTime]::UtcNow -lt $deadline)
    if ($status.status.LastScanFinished -eq $null) { throw 'Startup scan did not finish.' }
    Start-Sleep -Seconds 5
    $null = Call-Debug server_status
    foreach ($mode in @('active','fullscreen','media','cpu','gpu','idle')) {
        $state = Call-Debug background_activity @{scenario=$mode;seconds=120}
        $expected = if ($mode -eq 'idle') { $maximum } elseif ($mode -eq 'active') { [Math]::Max(1, [int][Math]::Floor($maximum / 4)) } else { 0 }
        if ($state.allowedParallelism -ne $expected) { throw "Wrong parallelism for $mode" }
        if ($mode -in @('active','fullscreen')) {
            $beforeRefreshes = $state.cachedQueryRefreshes
            $before = [BackgroundIoProbe]::Read($process.Handle)
            $watch = [Diagnostics.Stopwatch]::StartNew()
            1..20 | ForEach-Object { $null = Call-Debug server_status }
            $after = [BackgroundIoProbe]::Read($process.Handle)
            $end = Call-Debug background_activity
            $refreshes = $end.cachedQueryRefreshes - $beforeRefreshes
            if ($refreshes -ne 0) { throw "Unexpected database refresh in stable $mode state: $refreshes" }
            [pscustomobject]@{Mode=$mode;Calls=20;Milliseconds=$watch.ElapsedMilliseconds;ReadBytes=$after.ReadBytes-$before.ReadBytes;WriteBytes=$after.WriteBytes-$before.WriteBytes;DatabaseRefreshes=$refreshes} | ConvertTo-Json -Compress
        }
        Write-Output "PASS $mode : parallelism=$expected"
    }
} finally {
    try { $null = Call-Debug background_activity @{scenario='real'} } catch { Write-Warning "Failed to restore real background activity: $_" }
    $process.Dispose()
}
