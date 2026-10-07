@echo off
rem Starts bin\JeekPhoto.exe without building. See Launch.ps1 (WMI launch escapes agent job objects).
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Launch.ps1"
exit /b %ERRORLEVEL%
