@echo off
rem MouseLens remote diagnostics. Read-only: it never writes settings to the mouse.
cd /d "%~dp0"
echo MouseLens diagnostics - read-only, nothing is written to the mouse.
echo Move the mouse first so it is awake. Collecting, please wait...
"%~dp0MouseLens.exe" --dump --diag --trace --out "%~dp0MouseLens-report.txt"
if not exist "%~dp0MouseLens-report.txt" (
  echo MouseLens.exe did not run. Install the .NET 8 Desktop Runtime x64:
  echo https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
echo.
echo Done: MouseLens-report.txt - please send this file back.
if not defined MOUSELENS_NO_OPEN start "" notepad "%~dp0MouseLens-report.txt"
