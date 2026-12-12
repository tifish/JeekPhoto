@echo off
rem Builds then launches JeekPhoto. Usage: Run.cmd [Debug|Release]
setlocal
set "CONFIG=%~1"
if "%CONFIG%"=="" set "CONFIG=Debug"

rem Stop only the copy built by this worktree; Debug instances of other worktrees keep running.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Launch.ps1" -StopOnly

echo Building (%CONFIG%)...
set "EXTRA="
if /i "%CONFIG%"=="Release" set "EXTRA=-p:PublishAot=false"
dotnet build "%~dp0JeekPhoto\JeekPhoto.csproj" -c %CONFIG% %EXTRA%
if errorlevel 1 (
    echo.
    echo Build FAILED.
    exit /b 1
)

call "%~dp0Launch.cmd"
exit /b %ERRORLEVEL%
