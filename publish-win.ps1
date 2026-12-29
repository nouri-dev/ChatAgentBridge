# ChatAgentBridge - build the Windows desktop app into .\dist-desktop
# and put a shortcut on the Desktop.
#
# Usage (PowerShell, from the repo root):
#   .\publish-win.ps1          desktop app (WinForms + WebView2) + shortcut
#   .\publish-win.ps1 -Cli     old single-file CLI exe into .\dist
#
# First build downloads the official Microsoft.Web.WebView2 NuGet package
# automatically (internet needed once; later builds use the local cache).
# Needs the .NET 10 SDK to build and the .NET 10 runtime + WebView2
# Runtime (usually already installed with Edge) to run.

param([switch]$Cli)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if ($Cli) {
    dotnet publish src/ChatAgentBridge -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\dist
    Write-Host ""
    Write-Host "Done: .\dist\chatbridge.exe"
    Write-Host "Run it with:  .\dist\chatbridge.exe ui `"D:\my website\AmirPortfolio`""
    exit 0
}

# Framework-dependent publish; the WebView2 native loader ships beside
# the exe, so no PublishSingleFile here.
dotnet publish src/ChatAgentBridge.Desktop -c Release -r win-x64 --self-contained false -o .\dist-desktop

$exe = Join-Path $PSScriptRoot "dist-desktop\ChatAgentBridge.Desktop.exe"
if (-not (Test-Path $exe)) { throw "Desktop exe was not produced: $exe" }

$desktop = [Environment]::GetFolderPath("Desktop")
$shortcutPath = Join-Path $desktop "ChatAgentBridge.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = Split-Path $exe
$shortcut.Description = "ChatAgentBridge - work agent-style with a web chatbot"
$shortcut.Save()

Write-Host ""
Write-Host "Done: $exe"
Write-Host "Desktop shortcut created: $shortcutPath"
Write-Host "Double-click it; the app remembers your last project."
