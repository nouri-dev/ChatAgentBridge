# ChatAgentBridge - build a single-file Windows exe into .\dist
# Usage (PowerShell, from the repo root):
#   .\publish-win.ps1
# Then run .\dist\chatbridge.exe or double-click ChatAgentBridge.bat.
# Needs the .NET 10 SDK to build and the .NET 10 runtime to run
# (--self-contained false keeps the exe small; no extra packages).

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

dotnet publish src/ChatAgentBridge -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\dist

Write-Host ""
Write-Host "Done: .\dist\chatbridge.exe"
Write-Host "Run it with:  .\dist\chatbridge.exe ui `"D:\my website\AmirPortfolio`""
Write-Host "Or just double-click ChatAgentBridge.bat (it finds the exe itself)."
