@echo off
rem Start KeyFlow in MONITOR mode (safe: only logs, never changes text).
rem KeyFlow.exe is a GUI (winexe) build: no console window appears for the app itself.
cd /d "%~dp0"
if not exist "bin\KeyFlow.exe" (
    echo [KeyFlow] bin\KeyFlow.exe not found. Build it first:
    echo           powershell -ExecutionPolicy Bypass -File build.ps1
    exit /b 1
)
rem close a previously running instance, then start the GUI in monitor mode
bin\KeyFlow.exe --quit >nul 2>&1
timeout /t 1 /nobreak >nul
start "" "bin\KeyFlow.exe" --monitor
exit /b 0
