@echo off
rem ===========================================================================
rem  KeyFlow 0.7.1 - remove the admin autostart scheduled task.
rem ===========================================================================
setlocal
set "TASK=KeyFlowAdminAutostart"
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [KeyFlow] Administrator rights are required - re-launching elevated...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
schtasks /Delete /TN "%TASK%" /F
if errorlevel 1 (
    echo [KeyFlow] Task "%TASK%" was not found (nothing to remove).
) else (
    echo [KeyFlow] Admin autostart removed.
)
pause
endlocal
