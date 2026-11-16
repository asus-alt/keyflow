@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
if not exist "%HERE%KeyFlow-cli.exe" (
  echo   [KeyFlow] KeyFlow-cli.exe not found next to this script.
  pause
  exit /b 1
)
echo.
echo   [KeyFlow] Running self-test ^(no keyboard hook is installed, no input is sent^)...
echo.
"%HERE%KeyFlow-cli.exe" --selftest
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" (echo   [KeyFlow] SELF-TEST PASSED) else (echo   [KeyFlow] SELF-TEST FAILED, exit code %RC%)
echo.
pause
endlocal
