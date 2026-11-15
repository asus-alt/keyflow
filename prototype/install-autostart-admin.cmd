@echo off
rem ===========================================================================
rem  KeyFlow 0.7.1 - register autostart at logon with HIGHEST privileges
rem  (Task Scheduler /RL HIGHEST /SC ONLOGON). One UAC prompt at install time,
rem  no UAC prompt at logon. Also removes the old HKCU Run entry to avoid two
rem  copies fighting for the single-instance mutex.
rem ===========================================================================
setlocal
set "TASK=KeyFlowAdminAutostart"
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [KeyFlow] Administrator rights are required - re-launching elevated...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
cd /d "%~dp0"
set "EXE=%~dp0bin\KeyFlow.exe"
if not exist "%EXE%" (
    echo [KeyFlow] bin\KeyFlow.exe not found. Build it first.
    pause
    exit /b 1
)
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v KeyFlowPrototype /f >nul 2>&1
rem KeyFlow.exe is a GUI (winexe) build: no console window at logon, --silent is not needed.
schtasks /Create /TN "%TASK%" /TR "\"%EXE%\"" /SC ONLOGON /RL HIGHEST /F
if errorlevel 1 (
    echo [KeyFlow] Failed to create the scheduled task.
    pause
    exit /b 1
)
echo [KeyFlow] Admin autostart registered as task "%TASK%".
echo           KeyFlow will start at logon with administrator rights, no UAC prompt.
echo.
schtasks /Query /TN "%TASK%"
echo.
pause
endlocal
