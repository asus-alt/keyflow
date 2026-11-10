@echo off
rem Start KeyFlow in MONITOR mode with administrator rights (safe: only logs).
rem A UAC prompt is expected once. KeyFlow.exe is a GUI (winexe) build: no console
rem window for the app itself.
setlocal
cd /d "%~dp0"
set "EXE=%~dp0bin\KeyFlow.exe"
if not exist "%EXE%" (
    echo [KeyFlow] bin\KeyFlow.exe not found. Build it first.
    pause
    exit /b 1
)
echo [KeyFlow] Closing the currently running instance (if any)...
"%EXE%" --quit >nul 2>&1
timeout /t 2 /nobreak >nul
echo [KeyFlow] Starting the elevated MONITOR instance (UAC prompt)...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%EXE%' -ArgumentList '--monitor' -Verb RunAs"
if errorlevel 1 (
    echo [KeyFlow] Elevated start failed or was cancelled.
    pause
    exit /b 1
)
echo [KeyFlow] Started in MONITOR mode with admin rights (tray icon).
echo [KeyFlow] Log: %APPDATA%\KeyFlow\keyflow.log
echo [KeyFlow] It only writes what it WOULD do - your text is not modified.
echo.
pause
endlocal
