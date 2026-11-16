@echo off
chcp 65001 >nul
setlocal
set "STARTUP=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup"
if not "%~1"=="" set "STARTUP=%~1"
if exist "%STARTUP%\KeyFlow.lnk" (
  del /f /q "%STARTUP%\KeyFlow.lnk"
  echo   [KeyFlow] Autostart removed.
) else (
  echo   [KeyFlow] Autostart shortcut not found - nothing to remove.
)
echo.
echo   The program itself is not deleted. To stop it now: tray icon - Exit.
echo.
pause
endlocal
