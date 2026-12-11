@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0ekyc.ps1" status
exit /b %ERRORLEVEL%
