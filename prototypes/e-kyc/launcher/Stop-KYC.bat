@echo off
setlocal
rem Stops only the processes started by Start-KYC.bat (tracked in .local\run\pids.json).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0ekyc.ps1" stop
exit /b %ERRORLEVEL%
