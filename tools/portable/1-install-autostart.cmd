@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
set "EXE=%HERE%KeyFlow.exe"
set "STARTUP=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup"
rem optional first argument: alternate startup folder (used for testing)
if not "%~1"=="" set "STARTUP=%~1"

if not exist "%EXE%" (
  echo.
  echo   [KeyFlow] KeyFlow.exe not found next to this script.
  echo   Keep the whole folder together ^(KeyFlow.exe + model folder^).
  echo.
  pause
  exit /b 1
)

echo.
echo   [KeyFlow] Installing autostart ^(no administrator rights needed^)...
echo.

if not exist "%APPDATA%\KeyFlow\config.json" goto copycfg
echo   [KeyFlow] Existing config found, keeping it.
goto shortcut

:copycfg
if not exist "%HERE%config.json" goto shortcut
if not exist "%APPDATA%\KeyFlow" mkdir "%APPDATA%\KeyFlow"
copy /y "%HERE%config.json" "%APPDATA%\KeyFlow\config.json" >nul
echo   [KeyFlow] Settings installed ^(active mode, hotkeys, game list^).

:shortcut
if not exist "%STARTUP%" mkdir "%STARTUP%" >nul 2>&1
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut('%STARTUP%\KeyFlow.lnk'); $s.TargetPath='%EXE%'; $s.WorkingDirectory='%HERE%'; $s.Save()"
if errorlevel 1 (
  echo   [KeyFlow] Failed to create the shortcut.
  pause
  exit /b 1
)
echo   [KeyFlow] Done. Shortcut created:
echo            %STARTUP%\KeyFlow.lnk
echo.
echo   KeyFlow will start at your next sign-in with normal user rights
echo   ^(no admin, no UAC, no console window^). The tray icon appears near the clock.
echo.
echo   Mode is taken from %%APPDATA%%\KeyFlow\config.json. Change it in the tray menu.
echo.
pause
endlocal
