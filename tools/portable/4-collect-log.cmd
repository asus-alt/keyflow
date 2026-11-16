@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
set "SRC=%APPDATA%\KeyFlow\keyflow.log"
if not exist "%SRC%" (
  echo   [KeyFlow] Лог не найден: %SRC%
  echo   Похоже, KeyFlow ещё ни разу не запускался.
  pause
  exit /b 1
)
for /f %%i in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd"') do set "DAY=%%i"
set "DST=%HERE%keyflow-log-%COMPUTERNAME%-%DAY%.txt"
copy /y "%SRC%" "%DST%" >nul
echo.
echo   [KeyFlow] Лог скопирован:
echo            %DST%
echo.
echo   Этот файл можно перенести на основной компьютер и разобрать анализатором.
echo.
pause
endlocal
