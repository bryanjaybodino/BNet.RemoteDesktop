@echo off
:: Check for Administrator privileges
>nul 2>&1 "%SYSTEMROOT%\system32\cacls.exe" "%SYSTEMROOT%\system32\config\system"
if '%errorlevel%' NEQ '0' (
    goto UACPrompt
) else ( goto gotAdmin )

:UACPrompt
    echo Set UAC = CreateObject^("Shell.Application"^) > "%temp%\getadmin.vbs"
    echo UAC.ShellExecute "%~s0", "", "", "runas", 1 >> "%temp%\getadmin.vbs"
    "%temp%\getadmin.vbs"
    del "%temp%\getadmin.vbs"
    exit /B

:gotAdmin
    pushd "%CD%"
    CD /D "%~dp0"

:: --- Your Script Starts Here ---
title Tailscale TCP Funnel
tailscale up --unattended
tailscale funnel --bg --tls-terminated-tcp=10000 tcp://localhost:7891
if errorlevel 1 (
    echo Failed to start the funnel.
) else (
    echo TCP funnel started!
    tailscale funnel status
)
pause