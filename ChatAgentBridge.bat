@echo off
rem ChatAgentBridge launcher: starts the local Persian UI.
rem Optional argument: project folder, e.g.
rem   ChatAgentBridge.bat "D:\my website\AmirPortfolio"
rem Uses the published exe in .\dist when present, otherwise dotnet run.
setlocal
cd /d "%~dp0"

set "PROJECT=%~1"
if "%PROJECT%"=="" set "PROJECT=D:\my website\AmirPortfolio"

if exist "%~dp0dist\chatbridge.exe" (
    "%~dp0dist\chatbridge.exe" ui "%PROJECT%"
) else (
    dotnet run --project src\ChatAgentBridge -- ui "%PROJECT%"
)

rem Keep the window open so errors stay readable; Ctrl+C stops the UI.
pause
endlocal
