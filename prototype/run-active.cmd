@echo off
rem Start KeyFlow in ACTIVE mode (experimental: it replaces mistyped words).
rem KeyFlow.exe is a GUI (winexe) build: no console window appears for the app itself.
cd /d "%~dp0"
if not exist "bin\KeyFlow.exe" (
    echo [KeyFlow] bin\KeyFlow.exe not found. Build it first:
    echo           powershell -ExecutionPolicy Bypass -File build.ps1
    exit /b 1
)
bin\KeyFlow.exe --quit >nul 2>&1
timeout /t 1 /nobreak >nul
start "" "bin\KeyFlow.exe" --active
echo [KeyFlow] Started in ACTIVE mode (tray icon). Log: %APPDATA%\KeyFlow\keyflow.log
exit /b 0
