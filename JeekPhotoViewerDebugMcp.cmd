@echo off
rem Stdio entry for the Debug MCP surface of this worktree's standalone viewer (bin\Viewer).
rem Uses the same fixed per-user adapter as JeekPhotoDebugMcp.cmd; the pipe comes from the viewer's directory.

set "ADAPTER=%LocalAppData%\JeekPhoto\Mcp\JeekPhotoMcp.exe"
set "APP=%~dp0bin\Viewer\JeekPhotoViewer.exe"

if not exist "%ADAPTER%" (
  echo The fixed JeekPhoto MCP adapter is not installed at: 1>&2
  echo   %ADAPTER% 1>&2
  echo Build and launch JeekPhoto once with Run.cmd, then retry. 1>&2
  exit /b 1
)

"%ADAPTER%" --surface debug --app "%APP%" %*
