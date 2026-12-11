@echo off
setlocal
title E-KYC launcher
rem Starts the Python processing service, the ASP.NET Core API and the Angular frontend,
rem waits for their HTTP health checks and opens the browser. Logs: .local\logs
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0ekyc.ps1" start %*
set RC=%ERRORLEVEL%
if not "%RC%"=="0" (
  echo.
  echo   E-KYC failed to start. See .local\logs\launcher.log and the service logs.
  pause
)
exit /b %RC%
