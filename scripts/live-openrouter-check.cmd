@echo off
REM Double-click-safe wrapper for live-openrouter-check.sh.
REM Windows would otherwise hand a bare .sh to an associated app and the window would
REM vanish before you could read anything. This keeps it open and shows the exit code.
setlocal
cd /d "%~dp0.."
bash "%~dp0live-openrouter-check.sh" %*
echo.
echo (exit code %ERRORLEVEL%)
pause
