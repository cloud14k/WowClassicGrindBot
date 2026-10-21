@echo off
setlocal
title Twinkle14k - Download app from FTP
set "TRANSFER_SCRIPT=%~dp0Sync-App.ps1"
if not exist "%TRANSFER_SCRIPT%" (
    echo [ERROR] Sync-App.ps1 was not found in the launch directory.
    pause
    exit /b 1
)
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%TRANSFER_SCRIPT%" -Direction Download %*
set "TRANSFER_RESULT=%ERRORLEVEL%"
if not "%TRANSFER_RESULT%"=="0" pause
exit /b %TRANSFER_RESULT%
