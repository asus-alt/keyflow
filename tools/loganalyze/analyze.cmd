@echo off
chcp 65001 >nul
setlocal
set "HERE=%~dp0"
set "PY="
where py >nul 2>&1 && set "PY=py -3"
if not defined PY (
  where python >nul 2>&1 && set "PY=python"
)
if not defined PY (
  echo   [KeyFlow] Python 3 not found in PATH.
  echo   Install Python 3 or run: python analyze.py
  pause
  exit /b 1
)
%PY% "%HERE%analyze.py" %*
echo.
pause
endlocal
