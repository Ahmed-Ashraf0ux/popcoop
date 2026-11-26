@echo off
setlocal
set "GAMEDIR=%~1"
if "%GAMEDIR%"=="" set /p GAMEDIR=Prince of Persia: The Lost Crown folder:
set "EXTRA="
if /I "%~2"=="-Uninstall" set "EXTRA=-Uninstall"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -GameDir "%GAMEDIR%" %EXTRA%
echo.
pause
