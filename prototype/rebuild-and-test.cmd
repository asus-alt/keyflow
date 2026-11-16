@echo off
rem KeyFlow - rebuild from sources and run the self-test (no hook, no input).
rem Builds the v0.10.1 binaries: single-letter rule + UIA gating + dictionary (config schema v8).
cd /d "%~dp0"
powershell -ExecutionPolicy Bypass -File .\build.ps1
pause
