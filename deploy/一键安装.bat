@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

title CTS AutoScript - 一键部署

echo.
echo   CTS AutoScript 一键部署
echo   文件：%~dp0install.ps1
echo.

where powershell >nul 2>nul
if errorlevel 1 (
    echo   [FAIL] 找不到 PowerShell。本程序需要 Windows 10/11 自带的 PowerShell。
    echo.
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
if errorlevel 1 (
    echo.
    echo   部署失败，请查看上方红色信息。
    echo.
    pause
    exit /b 1
)

exit /b 0