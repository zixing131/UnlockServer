@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0collect-unlock-diagnostics.ps1" -AppDirectory "%~dp0."
if errorlevel 1 echo Diagnostic collection failed. Please share the error shown above.
pause
