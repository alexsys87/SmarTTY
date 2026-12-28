@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-single-exe.ps1" %*
set "ERRORLEVEL=%ERRORLEVEL%"
if not "%ERRORLEVEL%"=="0" pause
exit /b %ERRORLEVEL%
