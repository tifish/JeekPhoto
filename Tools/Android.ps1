# Small adb helpers for driving the Android debug app from an agent.
#   . Tools\Android.ps1
#   Deploy                           -> build the debug APK, install it and restart the app
#   Tap 540 1200; Shot home          -> saves %TEMP%\jp_home.png (full) and jp_home_s.png (half size)
#   Ui                               -> visible texts, descriptions and test tags with their centers
param()

$script:Package = "com.tinyfish.jeekphoto.debug"

function Tap([int]$x, [int]$y) { adb shell input tap $x $y | Out-Null }

function Swipe([int]$x1, [int]$y1, [int]$x2, [int]$y2, [int]$ms = 300) { adb shell input swipe $x1 $y1 $x2 $y2 $ms | Out-Null }

function Back { adb shell input keyevent KEYCODE_BACK | Out-Null }

function Shot([string]$name, [int]$width = 540) {
    $full = Join-Path $env:TEMP "jp_$name.png"
    adb exec-out screencap -p > $full
    $small = Join-Path $env:TEMP "jp_$($name)_s.png"
    python -c "from PIL import Image; im=Image.open(r'$full'); im.thumbnail(($width, 4000)); im.save(r'$small')"
    $small
}

function Ui {
    adb shell uiautomator dump /sdcard/jp_ui.xml | Out-Null
    $xml = [xml](adb shell cat /sdcard/jp_ui.xml)
    foreach ($node in $xml.SelectNodes("//node")) {
        $label = @($node.text, $node.'content-desc', $node.'resource-id') | Where-Object { $_ } | Select-Object -First 1
        if (-not $label) { continue }
        if ($node.bounds -match '\[(\d+),(\d+)\]\[(\d+),(\d+)\]') {
            [pscustomobject]@{
                X     = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
                Y     = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
                Label = $label
            }
        }
    }
}

function Deploy {
    Push-Location (Join-Path $PSScriptRoot "..\android")
    try {
        $out = .\gradlew.bat assembleDebug --console=plain 2>&1
        $errors = $out | Select-String "^e: |BUILD FAILED"
        if ($errors) { $errors; return }
        adb install -r app\build\outputs\apk\debug\app-debug.apk | Out-Null
        Restart-App
        "deployed"
    }
    finally { Pop-Location }
}

function Restart-App {
    adb shell am force-stop $script:Package | Out-Null
    adb shell am start -n "$script:Package/com.tinyfish.jeekphoto.MainActivity" | Out-Null
}

# Taps the first node whose text, description or test tag matches $label (regex), waiting for it.
function TapOn([string]$label, [int]$timeoutSeconds = 15) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    do {
        $hit = Ui | Where-Object { $_.Label -match $label } | Select-Object -First 1
        if ($hit) {
            Tap $hit.X $hit.Y
            return $hit.Label
        }
        Start-Sleep -Milliseconds 700
    } while ((Get-Date) -lt $deadline)
    throw "Nothing matching '$label' on screen"
}
