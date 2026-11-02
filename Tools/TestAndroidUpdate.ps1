#requires -Version 7.0
# UI-driven upgrade regression against the current worktree's Debug server and Pixel_10.
# Build/stage each version separately (APK + output-metadata.json), and pair the app first.
# Examples: -Scenario Migration (old ACTION_VIEW client), Silent, Confirm, Cancel, Recovery, Failure.
param(
    [Parameter(Mandatory)][string]$Serial,
    [Parameter(Mandatory)][string]$SourceDirectory,
    [Parameter(Mandatory)][int]$ExpectedVersion,
    [ValidateSet('Migration', 'Silent', 'Confirm', 'Cancel', 'Recovery', 'Failure')][string]$Scenario = 'Silent',
    [string]$EvidenceDirectory = '',
    [switch]$DisablePlayProtect
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$package = 'com.tinyfish.jeekphoto.debug'
if (-not $EvidenceDirectory) { $EvidenceDirectory = Join-Path $root "artifacts\android-update\$Scenario-$ExpectedVersion" }
[void](New-Item -ItemType Directory -Force -Path $EvidenceDirectory)
$EvidenceDirectory = [IO.Path]::GetFullPath($EvidenceDirectory)
$previousSerial = $env:ANDROID_SERIAL
$playChanged = $false
$sourceChanged = $false
$modeChanged = $false

function AdbCall([string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('adb')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in (@('-s', $Serial) + $Arguments)) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(20000)) { $process.Kill($true); throw 'adb timed out' }
        $output = $stdout.Result + $stderr.Result
        if ($process.ExitCode) { throw "adb failed: $output" }
        return $output -split '\r?\n' | Where-Object { $_ }
    } finally { $process.Dispose() }
}
function FreshUi {
    $remote = '/sdcard/jp_update_ui.xml'
    AdbCall @('shell', 'rm', '-f', $remote) | Out-Null
    $dump = (AdbCall @('shell', 'uiautomator', 'dump', $remote)) -join ' '
    if ($dump -notmatch 'dumped to:') { return } # Never act on an earlier screen's XML.
    $xml = [xml]((AdbCall @('shell', 'cat', $remote)) -join "`n")
    foreach ($node in $xml.SelectNodes('//node')) {
        $label = @($node.text, $node.'content-desc', $node.'resource-id') | Where-Object { $_ } | Select-Object -First 1
        if ($label -and $node.bounds -match '\[(\d+),(\d+)\]\[(\d+),(\d+)\]') {
            [pscustomobject]@{
                X = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
                Y = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
                Label = $label
            }
        }
    }
}
function Mcp([string]$Tool, $Arguments) {
    $output = & "$PSScriptRoot\DebugMcp.ps1" $Tool ($Arguments | ConvertTo-Json -Compress)
    if ($LASTEXITCODE) { throw "Debug MCP failed: $output" }
    return $output
}
function Probe([string]$Mode = 'status') {
    $raw = (Mcp android_update_probe @{ serial = $Serial; mode = $Mode }) -join "`n"
    if ($raw -notmatch 'result=0, data="(.*)"') { throw "Missing debug probe: $raw" }
    return $Matches[1] | ConvertFrom-Json
}
function Version {
    $dump = (AdbCall @('shell', 'dumpsys', 'package', $package)) -join "`n"
    if ($dump -notmatch 'versionCode=(\d+)') { throw 'App not installed' }
    return [int]$Matches[1]
}
function Capture([string]$Name) {
    $nodes = @(Ui)
    $nodes | ConvertTo-Json | Set-Content -LiteralPath "$EvidenceDirectory\$Name.json" -Encoding utf8
    $remote = '/sdcard/jeekphoto-update-test.png'
    AdbCall @('shell', 'screencap', '-p', $remote) | Out-Null
    AdbCall @('pull', $remote, "$EvidenceDirectory\$Name.png") | Out-Null
    AdbCall @('shell', 'rm', $remote) | Out-Null
    return $nodes
}

try {
    $avd = (AdbCall @('emu', 'avd', 'name')) -join ' '
    if ($avd -notmatch '\bPixel_10\b') { throw "Expected Pixel_10, got $avd" }
    $env:ANDROID_SERIAL = $Serial
    . "$PSScriptRoot\Android.ps1"
    function Ui { FreshUi }
    function Tap([int]$x, [int]$y) { AdbCall @('shell', 'input', 'tap', "$x", "$y") | Out-Null }
    function Back { AdbCall @('shell', 'input', 'keyevent', 'KEYCODE_BACK') | Out-Null }
    function Swipe([int]$x1, [int]$y1, [int]$x2, [int]$y2, [int]$ms = 300) {
        AdbCall @('shell', 'input', 'swipe', "$x1", "$y1", "$x2", "$y2", "$ms") | Out-Null
    }
    function OfferUpdate {
        $header = @(Ui) | Where-Object { $_.Label -eq "更新到 $ExpectedVersion" } | Select-Object -First 1
        if ($header) { Tap $header.X $header.Y; return }
        TapOn '设置$' | Out-Null
        for ($scroll = 0; $scroll -lt 6; $scroll++) {
            $check = @(Ui) | Where-Object { $_.Label -eq '检查更新' } | Select-Object -First 1
            if ($check) { Tap $check.X $check.Y; return }
            Swipe 540 1800 540 600
        }
        throw 'Manual update check not found'
    }
    AdbCall @('shell', 'input', 'keyevent', 'KEYCODE_WAKEUP') | Out-Null
    AdbCall @('shell', 'wm', 'dismiss-keyguard') | Out-Null
    $beforeVersion = Version
    if ($ExpectedVersion -le $beforeVersion) { throw 'The offered version must be newer than the installed version.' }
    $beforeLog = @(AdbCall @('logcat', '-d', '-v', 'brief', '-s', 'JeekPhotoUpdate:I', '*:S')).Count
    if ($DisablePlayProtect) {
        $disabled = (AdbCall @('shell', 'pm', 'list', 'packages', '-d', 'com.android.vending')) -join ' '
        if ($disabled -notmatch 'package:com.android.vending') {
            AdbCall @('shell', 'pm', 'disable-user', '--user', '0', 'com.android.vending') | Out-Null
            $playChanged = $true
        }
    }
    Mcp android_update_source @{ directory = [IO.Path]::GetFullPath($SourceDirectory) } |
        Set-Content -LiteralPath "$EvidenceDirectory\source.json" -Encoding utf8
    $sourceChanged = $true
    AdbCall @('shell', 'am', 'force-stop', $package) | Out-Null
    AdbCall @('shell', 'am', 'start', '-W', '-n', "$package/com.tinyfish.jeekphoto.MainActivity") | Out-Null
    if ($Scenario -ne 'Migration') {
        $mode = if ($Scenario -in @('Confirm', 'Cancel', 'Recovery')) { 'require_confirmation' } else { 'normal' }
        Probe $mode | ConvertTo-Json | Set-Content -LiteralPath "$EvidenceDirectory\before.json" -Encoding utf8
        $modeChanged = $true
    }
    Write-Output "Testing $Scenario`: installed=$beforeVersion, offered=$ExpectedVersion"
    try { TapOn '^更新$' 15 | Out-Null }
    catch {
        # Older clients only check once on startup; a manual check also avoids quiet-check throttling.
        OfferUpdate
        TapOn '^更新$' | Out-Null
    }
    $deadline = (Get-Date).AddSeconds(90)
    $confirmed = $false
    $outcome = $false
    while ((Get-Date) -lt $deadline) {
        if ($Scenario -notin @('Cancel', 'Recovery', 'Failure') -and (Version) -eq $ExpectedVersion) {
            $outcome = $true
            break
        }
        $nodes = @(Ui)
        $labels = $nodes.Label -join "`n"
        if ($labels -match 'Allow from this source|允许从此来源安装应用|允许来自此来源') {
            TapOn 'Allow from this source|允许从此来源安装应用|允许来自此来源' | Out-Null
            Back
            TapOn '^安装$' | Out-Null
            continue
        }
        # Native PackageInstaller confirmation; never click it during the Silent test.
        $nativeInstall = $nodes | Where-Object { $_.Label -match '^(Install|Update|安装|更新)$' }
        if ($labels -match 'Do you want to (update|install)|要(更新|安装)|此应用.*更新') {
            if ($Scenario -ne 'Migration') {
                # A prior installer's task can surface briefly when a silent replacement kills
                # the app. Only act on confirmation backed by this session's actual callback.
                $confirmProbe = Probe
                if ($confirmProbe.lastInstallStatus -ne -1) { continue }
            }
            Capture 'system-confirmation' | Out-Null
            if ($Scenario -eq 'Silent') { throw 'Silent update unexpectedly requested confirmation.' }
            $confirmed = $true
            if ($Scenario -eq 'Recovery') {
                # Kill the installer app while the system owns the confirmation screen.
                AdbCall @('shell', 'am', 'force-stop', $package) | Out-Null
                AdbCall @('shell', 'am', 'start', '-W', '-n', "$package/com.tinyfish.jeekphoto.MainActivity") | Out-Null
                Capture 'recovered' | Out-Null
                $recovered = Probe
                $recovered | ConvertTo-Json | Set-Content -LiteralPath "$EvidenceDirectory\recovered.json" -Encoding utf8
                if ($recovered.state -eq 'Installing') { TapOn '^取消更新$' | Out-Null }
                elseif ($recovered.state -ne 'Failed') { throw "Unexpected recovered state: $($recovered.state)" }
            }
            elseif ($Scenario -eq 'Cancel') { TapOn '^(Cancel|取消)$' | Out-Null }
            else {
                if (-not $nativeInstall) { throw 'Native install button not found' }
                Tap $nativeInstall[-1].X $nativeInstall[-1].Y
            }
        }
        if ($Scenario -in @('Cancel', 'Recovery', 'Failure')) {
            if ($labels -match '更新失败|已取消更新|更新未完成') { $outcome = $true; break }
        } elseif ((Version) -eq $ExpectedVersion) { $outcome = $true; break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $outcome) { throw 'Timed out waiting for installation outcome' }
    if ($Scenario -in @('Migration', 'Confirm', 'Cancel', 'Recovery') -and -not $confirmed) {
        throw 'Expected an actual system confirmation screen'
    }
    if ($Scenario -notin @('Cancel', 'Recovery', 'Failure')) {
        # The first launch can race Android finishing package replacement. Wait for the new
        # activity to recover its record; retry opening it rather than probing only a receiver.
        for ($reopen = 0; $reopen -lt 5; $reopen++) {
            AdbCall @('shell', 'am', 'start', '-W', '-n', "$package/com.tinyfish.jeekphoto.MainActivity") | Out-Null
            $opened = Probe
            if (-not $opened.pendingRecord -and $opened.activeSessions -eq 0) { break }
            Start-Sleep -Milliseconds 500
        }
    }
    Capture 'outcome' | Out-Null
    $probe = Probe
    $probe | ConvertTo-Json | Set-Content -LiteralPath "$EvidenceDirectory\after.json" -Encoding utf8
    # Legacy ACTION_VIEW clients retain their downloaded APK. The first session-based update cleans it.
    if ($probe.activeSessions -ne 0 -or $probe.pendingRecord -or ($Scenario -ne 'Migration' -and $probe.cachedApks -ne 0)) {
        throw "Install resources were not released: $($probe | ConvertTo-Json -Compress)"
    }
    $logs = @(AdbCall @('logcat', '-d', '-v', 'brief', '-s', 'JeekPhotoUpdate:I', '*:S')) | Select-Object -Skip $beforeLog
    $logs | Set-Content -LiteralPath "$EvidenceDirectory\installer.log" -Encoding utf8
    if ($Scenario -ne 'Migration' -and (($logs -join "`n") -notmatch 'Committed session')) {
        throw 'No real PackageInstaller commit was recorded'
    }
    if ($Scenario -eq 'Silent' -and (($logs -join "`n") -match 'status=-1')) {
        throw 'Installer reported STATUS_PENDING_USER_ACTION during Silent test'
    }
    if ($Scenario -in @('Confirm', 'Cancel', 'Recovery') -and (($logs -join "`n") -notmatch 'status=-1')) {
        throw 'No actual STATUS_PENDING_USER_ACTION callback was recorded'
    }
    if ($Scenario -eq 'Failure' -and $probe.lastInstallStatus -le 0) {
        throw 'Expected an actual PackageInstaller failure status'
    }
    if ($Scenario -in @('Cancel', 'Recovery', 'Failure')) {
        if ((Version) -ne $beforeVersion) { throw 'Failed/cancelled install changed the installed version' }
        TapOn '^确定$' | Out-Null
        OfferUpdate
        $retry = Capture 'retry-available'
        if (($retry.Label -join "`n") -notmatch '发现新版本') { throw 'Retry did not recover' }
        TapOn '^以后$' | Out-Null
    }
    "PASS $Scenario`: $beforeVersion -> $(Version), confirmed=$confirmed; resources released; $EvidenceDirectory"
} catch {
    try { Capture 'test-failed' | Out-Null } catch { }
    throw
} finally {
    try {
        if ($modeChanged) { Probe normal | Out-Null }
    } finally {
        try {
            if ($sourceChanged) { Mcp android_update_source @{ reset = $true } | Out-Null }
        } finally {
            try {
                if ($playChanged) { AdbCall @('shell', 'pm', 'enable', '--user', '0', 'com.android.vending') | Out-Null }
            } finally { $env:ANDROID_SERIAL = $previousSerial }
        }
    }
}
