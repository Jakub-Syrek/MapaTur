@echo off
setlocal
powershell.exe -NoProfile -File "%~dp0scripts\Start-OrthoP0.ps1" %*
if errorlevel 1 (
  echo P0 failed to start. See the message above.
  pause
  exit /b 1
)
endlocal
