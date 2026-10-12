# Launch JeekPhoto outside the agent's kill-on-close Job Object: Win32_Process.Create is
# hosted by WMI and is not job-affiliated, so the app survives when the agent exits.
# Stops only the instance whose executable path is this worktree's bin\JeekPhoto.exe (or -ExePath,
# e.g. bin\Viewer\JeekPhotoViewer.exe for the standalone viewer).
param(
    [string]$ExePath = "",
    [switch]$StopOnly
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $PSScriptRoot "bin\JeekPhoto.exe"
}
$target = [IO.Path]::GetFullPath($ExePath)

$name = [IO.Path]::GetFileName($target)
foreach ($process in Get-CimInstance Win32_Process -Filter "Name='$name'") {
    if ($process.ExecutablePath -and [IO.Path]::GetFullPath($process.ExecutablePath) -eq $target) {
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $process.ProcessId -Timeout 10 -ErrorAction SilentlyContinue
    }
}

if ($StopOnly) {
    exit 0
}

if (-not (Test-Path -LiteralPath $target)) {
    throw "Missing executable: $target"
}

$result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
    CommandLine      = "`"$target`""
    CurrentDirectory = (Split-Path -Parent $target)
}
if ($result.ReturnValue -ne 0) {
    throw "Win32_Process.Create failed with $($result.ReturnValue)"
}
Write-Host "Launched $target (pid $($result.ProcessId))"
