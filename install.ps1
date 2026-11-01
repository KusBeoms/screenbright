# Installs dist\ScreenBright.exe for the current user and starts it.
# The folder is user-writable, so the self-updater can replace the exe without elevation.
# "Windows 시작 시 실행" (tray menu / settings) registers whatever exe is running in HKCU\...\Run.
param([string]$Target = "$env:LOCALAPPDATA\Programs\ScreenBright")

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'dist\ScreenBright.exe'
if (-not (Test-Path $exe)) { throw "Run publish.bat first ($exe not found)." }

Get-Process ScreenBright -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300
New-Item -ItemType Directory -Force $Target | Out-Null
Get-ChildItem $Target -Exclude 'ScreenBright.exe' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
Copy-Item $exe $Target -Force

Start-Process (Join-Path $Target 'ScreenBright.exe')
Write-Host "Installed $Target\ScreenBright.exe and started it."
Write-Host "MCP server: `"$Target\ScreenBright.exe`" --mcp"
