# Calls one Debug MCP tool of this worktree's running app through JeekPhotoDebugMcp.cmd and
# prints the result. For agents whose session has no MCP client configured.
#   Tools\DebugMcp.ps1 describe
#   Tools\DebugMcp.ps1 api_request '{"path":"/api/v1/status"}'
#   Tools\DebugMcp.ps1 screenshot '{}' -ImagePath shot.png
#   Tools\DebugMcp.ps1 describe -Viewer       (the standalone viewer in bin\Viewer)
param(
    [Parameter(Mandatory = $true)][string]$Tool,
    [string]$Arguments = "{}",
    [string]$ImagePath = "",
    [int]$TimeoutSeconds = 120,
    [switch]$Viewer
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

$launcher = if ($Viewer) { "JeekPhotoViewerDebugMcp.cmd" } else { "JeekPhotoDebugMcp.cmd" }
$psi = [System.Diagnostics.ProcessStartInfo]::new("cmd.exe", "/c `"$root\$launcher`"")
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
$process = [System.Diagnostics.Process]::Start($psi)
$stderrTask = $process.StandardError.ReadToEndAsync()
# Windows PowerShell 5.1 has no StandardInputEncoding; write UTF-8 to the raw stream instead.
$stdin = [System.IO.StreamWriter]::new($process.StandardInput.BaseStream, [System.Text.UTF8Encoding]::new($false))
$stdin.AutoFlush = $true

function Stop-ProcessTree([System.Diagnostics.Process]$proc) {
    if ($null -eq $proc -or $proc.HasExited) { return }
    try { & taskkill /T /F /PID $proc.Id 2>$null | Out-Null } catch { }
    try { if (-not $proc.HasExited) { $proc.Kill() } } catch { }
}

function Send($obj) {
    $stdin.WriteLine(($obj | ConvertTo-Json -Depth 50 -Compress))
}

function Receive($id) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $task = $process.StandardOutput.ReadLineAsync()
        if (-not $task.Wait([Math]::Max(1, ($deadline - [DateTime]::UtcNow).TotalMilliseconds))) { break }
        $line = $task.Result
        if ($null -eq $line) { break }
        $message = $line | ConvertFrom-Json
        if ($message.id -eq $id) { return $message }
    }
    Stop-ProcessTree $process
    $stderr = if ($stderrTask.Wait(2000)) { $stderrTask.Result } else { "<stderr unavailable>" }
    throw "Timed out waiting for response $id. stderr: $stderr"
}

try {
    Send @{ jsonrpc = "2.0"; id = 1; method = "initialize"; params = @{ protocolVersion = "2025-06-18"; capabilities = @{}; clientInfo = @{ name = "DebugMcp.ps1"; version = "1" } } }
    [void](Receive 1)
    Send @{ jsonrpc = "2.0"; method = "notifications/initialized" }
    # Embed the arguments verbatim: a ConvertFrom-Json/ConvertTo-Json round trip in Windows
    # PowerShell unwraps single-element arrays.
    [void]($Arguments | ConvertFrom-Json)
    $stdin.WriteLine("{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/call"",""params"":{""name"":$($Tool | ConvertTo-Json),""arguments"":$Arguments}}")
    $response = Receive 2
    if ($response.error) {
        Write-Output "ERROR $($response.error.code): $($response.error.message)"
        exit 1
    }
    foreach ($item in $response.result.content) {
        if ($item.type -eq "text") {
            Write-Output $item.text
        }
        elseif ($item.type -eq "image") {
            $path = if ($ImagePath) { $ImagePath } else { Join-Path ([IO.Path]::GetTempPath()) "jeekphoto-mcp-$([Guid]::NewGuid().ToString('N')).png" }
            [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($item.data))
            Write-Output "[image saved to $path]"
        }
    }
    if ($response.result.isError) { exit 1 }
    exit 0
}
finally {
    try { $stdin.Close() } catch { }
    if (-not $process.WaitForExit(3000)) { Stop-ProcessTree $process }
    $process.Dispose()
}
