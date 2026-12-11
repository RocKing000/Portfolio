@echo off
setlocal
rem One-time / repair setup: checks prerequisites, creates the Python venv, runs npm install and builds the API.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0ekyc.ps1" setup
set RC=%ERRORLEVEL%
if not "%RC%"=="0" pause
exit /b %RC%
