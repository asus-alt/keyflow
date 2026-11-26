@echo off
rem KeyFlow - rebuild from sources and run the self-test (no hook, no input).
rem Builds the v0.12.1 binaries: selection case cycle (Ctrl+Shift+4), substitution templates
rem (multi-line, caret marker), config schema v10 (plus all 0.11 features).
cd /d "%~dp0"
powershell -ExecutionPolicy Bypass -File .\build.ps1
pause
