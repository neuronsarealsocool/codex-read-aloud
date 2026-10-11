@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0companion\install.ps1"
if errorlevel 1 (
  pause
  exit /b 1
)
start "" "%LOCALAPPDATA%\CodexReadAloud\companion\ReadAloudCompanion.exe"
