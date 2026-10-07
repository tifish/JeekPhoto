@echo off
setlocal
cd /d "%~dp0"

rem Release build into bin\. Cleans stale outputs first so dependency churn does not leave
rem orphan DLLs, and strips PDBs for a shippable tree. Data\ and Cache\ are never touched.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Launch.ps1" -StopOnly

del /q "bin\*.deps.json" "bin\*.runtimeconfig.json" "bin\*.dll" "bin\*.pdb" 2>nul
rd /s /q "bin\runtimes" 2>nul
rd /s /q "bin\Logs" 2>nul

dotnet build --configuration Release "%~dp0JeekPhoto\JeekPhoto.csproj"
if errorlevel 1 (
    echo.
    echo Build FAILED.
    exit /b 1
)

del /q /s bin\*.pdb 2>nul

echo.
echo Build succeeded -^> "%~dp0bin"
endlocal
