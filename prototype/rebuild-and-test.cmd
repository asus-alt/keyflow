@echo off
rem KeyFlow - rebuild from sources and run the self-test (no hook, no input).
rem Builds the v0.11 binaries: dictionary word forms (Snowball/Porter stems), stuck-Shift fix,
rem add-word hotkey Ctrl+Shift+3 and the manual-toggle pin (config schema v9).
cd /d "%~dp0"
powershell -ExecutionPolicy Bypass -File .\build.ps1
pause
