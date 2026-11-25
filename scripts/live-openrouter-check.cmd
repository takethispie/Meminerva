@echo off
setlocal EnableExtensions
REM Launcher for live-openrouter-check.sh. Two Windows traps it works around:
REM
REM   1. Double-clicking a bare .sh hands it to an associated app and the window vanishes
REM      before you can read anything. This keeps the window open and shows the exit code.
REM   2. 'bash' on PATH is often C:\Windows\System32\bash.exe - the WSL launcher, NOT Git Bash.
REM      With no WSL distro it fails with:
REM         WSL (..) ERROR: CreateProcessCommon:798: execvpe(/bin/bash) failed: No such file or directory
REM      So we locate a real Git Bash explicitly instead of trusting PATH.

set "SCRIPT=%~dp0live-openrouter-check.sh"

set "BASH="
if exist "%ProgramFiles%\Git\bin\bash.exe" set "BASH=%ProgramFiles%\Git\bin\bash.exe"
if not defined BASH if exist "%ProgramFiles(x86)%\Git\bin\bash.exe" set "BASH=%ProgramFiles(x86)%\Git\bin\bash.exe"
if not defined BASH if exist "%LOCALAPPDATA%\Programs\Git\bin\bash.exe" set "BASH=%LOCALAPPDATA%\Programs\Git\bin\bash.exe"
REM Hermes-bundled Git (if present on this machine):
if not defined BASH for /d %%D in ("%LOCALAPPDATA%\hermes\tools\git-*") do if exist "%%~fD\usr\bin\bash.exe" set "BASH=%%~fD\usr\bin\bash.exe"

if not defined BASH (
    echo Could not find Git Bash.
    echo.
    echo   - Install Git for Windows: https://git-scm.com/download/win
    echo   - Or edit this file and set BASH to your bash.exe
    echo   - Or use the PowerShell version instead: live-openrouter-check.ps1
    echo.
    echo NOTE: C:\Windows\System32\bash.exe is the WSL launcher and will NOT work unless
    echo       you have a WSL distribution installed.
    echo.
    pause
    exit /b 1
)

cd /d "%~dp0.."
"%BASH%" "%SCRIPT%" %*
set "RC=%ERRORLEVEL%"
echo.
echo (exit code %RC%)
pause
exit /b %RC%
