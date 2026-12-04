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
title Tailscale Funnel (RemoteDesk TCP 7891)
tailscale up --unattended

:: Clear the old HTTP-style funnel (funnel --bg 7891), it conflicts with the TCP one
tailscale serve reset

:: Public TCP: Funnel terminates TLS on 443 and forwards raw TCP to local port 7891
tailscale funnel --bg --tls-terminated-tcp=443 tcp://localhost:7891

echo.
tailscale funnel status
echo.
echo Tunnel started! In the viewer use:
echo   Host: desktop-2ifih6j.tailaca09a.ts.net
echo   Port: 443
pause
