@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

title CTS AutoScript - 卸载

echo.
echo   即将卸载 CtsAgent（游戏内插件）。
echo   BepInEx 本体默认保留，避免影响你其他的 mod。
echo.
echo   如果要连 BepInEx 一起删除，请改运行：
echo     卸载.bat -RemoveBepInEx
echo.
pause

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Uninstall %*
if errorlevel 1 (
    echo.
    echo   卸载过程中出错，请查看上方信息。
    pause
    exit /b 1
)

exit /b 0