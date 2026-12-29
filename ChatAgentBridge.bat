@echo off
rem ChatAgentBridge launcher.
rem Optional argument: project folder, e.g.
rem   ChatAgentBridge.bat "D:\my website\AmirPortfolio"
rem Prefers the desktop app in .\dist-desktop, then the CLI exe in .\dist,
rem otherwise dotnet run (browser UI).
setlocal
cd /d "%~dp0"

set "PROJECT=%~1"
if "%PROJECT%"=="" set "PROJECT=D:\my website\AmirPortfolio"

if exist "%~dp0dist-desktop\ChatAgentBridge.Desktop.exe" (
    start "" "%~dp0dist-desktop\ChatAgentBridge.Desktop.exe" "%PROJECT%"
    exit /b 0
)

if exist "%~dp0dist\chatbridge.exe" (
    "%~dp0dist\chatbridge.exe" ui "%PROJECT%"
) else (
    dotnet run --project src\ChatAgentBridge -- ui "%PROJECT%"
)

rem Keep the window open so errors stay readable; Ctrl+C stops the UI.
pause
endlocal
