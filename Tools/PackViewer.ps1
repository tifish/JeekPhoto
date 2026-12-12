# Publishes the standalone PC client (self-contained, Release) and zips it into bin\Windows with
# JeekPhotoViewer.json (its version code), where the server offers it for download and self-update.
# Called by Build.cmd; build after committing, as the version is the commit count.
# -VersionOverride builds a package with another version, for testing self-update.
param(
    [string]$Output = "",
    [int]$VersionOverride = 0
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root "bin\Windows" }
$publish = Join-Path $root "artifacts\JeekPhotoViewer"

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
[string[]]$extra = if ($VersionOverride -gt 0) { @("-p:VersionOverride=$VersionOverride") } else { @() }
dotnet publish (Join-Path $root "JeekPhotoViewer\JeekPhotoViewer.csproj") -c Release -r win-x64 --self-contained -o $publish -v q -nologo @extra
if ($LASTEXITCODE -ne 0) { throw "Publishing the viewer failed." }
Get-ChildItem $publish -Recurse -Include *.pdb,*.lib | Remove-Item -Force

$version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $publish "JeekPhotoViewer.exe")).FileMajorPart
New-Item -ItemType Directory -Force $Output | Out-Null
$zip = Join-Path $Output "JeekPhotoViewer.zip"
$temp = "$zip.tmp.zip"
if (Test-Path $temp) { Remove-Item -Force $temp }
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $temp -CompressionLevel Optimal
Move-Item -Force $temp $zip
Set-Content -Path (Join-Path $Output "JeekPhotoViewer.json") -Value "{ `"versionCode`": $version }" -Encoding ascii
Write-Host "PC client $version -> $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
