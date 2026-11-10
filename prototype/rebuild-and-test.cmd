@echo off
rem KeyFlow - rebuild from sources and run the self-test (no hook, no input).
cd /d "%~dp0"
powershell -ExecutionPolicy Bypass -File .\build.ps1
pause
