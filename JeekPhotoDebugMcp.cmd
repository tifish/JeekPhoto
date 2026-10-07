@echo off
rem Stdio entry for this worktree's Debug MCP surface (dev-only; not under bin\).
rem
rem Agents launch this script, not bin\JeekPhotoMcp.exe, so a running MCP session locks only
rem the fixed per-user adapter under %%LocalAppData%%. The app copies bin\JeekPhotoMcp.exe to
rem that path on startup. Requires the Debug app to have been built and launched once.

set "ADAPTER=%LocalAppData%\JeekPhoto\Mcp\JeekPhotoMcp.exe"
set "APP=%~dp0bin\JeekPhoto.exe"

if not exist "%ADAPTER%" (
  echo The fixed JeekPhoto MCP adapter is not installed at: 1>&2
  echo   %ADAPTER% 1>&2
  echo Build and launch JeekPhoto once with Run.cmd, then retry. 1>&2
  exit /b 1
)

"%ADAPTER%" --surface debug --app "%APP%" %*
