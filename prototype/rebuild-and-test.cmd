@echo off
rem KeyFlow - rebuild from sources and run the self-test (no hook, no input).
rem Builds the v0.8.1 binaries: user dictionary + learning + short words (config schema v6).
cd /d "%~dp0"
powershell -ExecutionPolicy Bypass -File .\build.ps1
pause
