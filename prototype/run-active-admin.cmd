@echo off
rem Start KeyFlow in ACTIVE mode with administrator rights (Task Manager, admin consoles).
rem A UAC prompt is expected once. KeyFlow.exe is a GUI (winexe) build: no console window
rem for the app itself; this small .cmd window is only the UAC launcher.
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
echo [KeyFlow] Starting the elevated ACTIVE instance (UAC prompt)...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%EXE%' -ArgumentList '--active' -Verb RunAs"
if errorlevel 1 (
    echo [KeyFlow] Elevated start failed or was cancelled by the user.
    pause
    exit /b 1
)
echo [KeyFlow] Started. Tray icon is in the notification area.
echo [KeyFlow] Note: the GUI binary has no console; use the tray menu Exit or
echo           bin\KeyFlow-cli.exe --quit from an elevated console.
echo.
pause
endlocal
