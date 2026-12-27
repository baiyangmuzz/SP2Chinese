@echo off
chcp 65001 >nul 2>&1
setlocal EnableExtensions

cd /d "%~dp0"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*

echo.
endlocal
