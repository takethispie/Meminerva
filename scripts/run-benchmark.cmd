@echo off
REM Double-clickable wrapper: keeps the window open so the table is readable, and avoids the
REM "running scripts is disabled" wall by passing the execution policy for this process only.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-benchmark.ps1" %*
echo.
pause
