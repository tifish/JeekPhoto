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

rem PC client for other computers: self-contained and zipped into bin\Windows with its version.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Tools\PackViewer.ps1"
if errorlevel 1 (
    echo.
    echo PC client build FAILED.
    exit /b 1
)

rem Android release APK for phones' self-update: bin\Android holds the APK and Gradle's
rem output-metadata.json (application id and version). Skipped when the Android SDK is missing.
if exist "%~dp0android\gradlew.bat" if defined ANDROID_HOME (
    pushd "%~dp0android"
    call gradlew.bat assembleRelease --console=plain -q
    set "GRADLE_RESULT=%ERRORLEVEL%"
    popd
    if not "%GRADLE_RESULT%"=="0" (
        echo.
        echo Android build FAILED.
        exit /b 1
    )
    if not exist "bin\Android" mkdir "bin\Android"
    copy /y "android\app\build\outputs\apk\release\app-release.apk" "bin\Android\" >nul
    copy /y "android\app\build\outputs\apk\release\output-metadata.json" "bin\Android\" >nul
    echo Android app -^> "%~dp0bin\Android"
)

echo.
echo Build succeeded -^> "%~dp0bin"
endlocal
