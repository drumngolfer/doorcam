# DoorCam recorder installer (Windows).
# Run on the computer that will do the recording:
#   right-click install.ps1 -> "Run with PowerShell"   (it asks for admin)
# What it does: installs Node.js + ffmpeg if missing, installs packages, asks you to log in
# to Ring once, opens port 8787 to your home network + Tailscale only, and registers a
# background task that starts the recorder at boot (even before anyone logs in).

$ErrorActionPreference = 'Stop'
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Here

# --- elevate ---
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -NoExit -File `"$($MyInvocation.MyCommand.Path)`""
    exit
}

function Update-PathFromRegistry {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
}
function Step($t) { Write-Host "`n== $t ==" -ForegroundColor Cyan }

# --- Node.js ---
Step 'Checking Node.js'
$node = Get-Command node -ErrorAction SilentlyContinue
$ok = $false
if ($node) { $v = (& node --version) -replace 'v', ''; $ok = [int]($v.Split('.')[0]) -ge 20 }
if (-not $ok) {
    Write-Host 'Installing Node.js LTS with winget...'
    winget install --id OpenJS.NodeJS.LTS -e --accept-package-agreements --accept-source-agreements
    Update-PathFromRegistry
    $node = Get-Command node -ErrorAction Stop
}
$NodeExe = (Get-Command node).Source
Write-Host "Node: $NodeExe ($(& node --version))"

# --- ffmpeg ---
Step 'Checking ffmpeg'
if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    Write-Host 'Installing ffmpeg with winget...'
    winget install --id Gyan.FFmpeg -e --accept-package-agreements --accept-source-agreements
    Update-PathFromRegistry
}
$ff = Get-Command ffmpeg -ErrorAction Stop
$FfmpegExe = $ff.Source
# winget puts a link in a per-user folder that the SYSTEM account can't see; resolve the real exe
$item = Get-Item $FfmpegExe
if ($item.LinkType -and $item.Target) { $FfmpegExe = @($item.Target)[0] }
if ($FfmpegExe -like '*WinGet\Links*') {
    $real = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Recurse -Filter ffmpeg.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($real) { $FfmpegExe = $real.FullName }
}
# SYSTEM can't read another user's AppData reliably: copy ffmpeg next to the recorder
if ($FfmpegExe -like "$env:USERPROFILE*") {
    $dest = Join-Path $Here 'bin'
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item (Join-Path (Split-Path $FfmpegExe) 'ff*.exe') $dest -Force
    $FfmpegExe = Join-Path $dest 'ffmpeg.exe'
}
Write-Host "ffmpeg: $FfmpegExe"

# --- packages + config ---
Step 'Installing packages'
& npm install --omit=dev --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw 'npm install failed' }
# creates config.json (with a new access key) on first run, then records the ffmpeg path
& $NodeExe -e "const fs=require('fs');import('./lib/config.mjs').then(()=>{const c=JSON.parse(fs.readFileSync('config.json','utf8'));c.ffmpegPath=process.argv[1];fs.writeFileSync('config.json',JSON.stringify(c,null,2))})" $FfmpegExe
if ($LASTEXITCODE -ne 0) { throw 'could not write config.json' }
$cfg = Get-Content (Join-Path $Here 'config.json') -Raw | ConvertFrom-Json

# --- Ring login ---
Step 'Ring login'
if (Test-Path (Join-Path $Here 'data\ring-token.json')) {
    Write-Host 'Already logged in to Ring (data\ring-token.json exists). Run "npm run login" to log in again.'
} else {
    Write-Host 'Log in to your Ring account. Your password is only sent to Ring and is not saved.'
    & $NodeExe login.mjs
    # judge by the saved token, not the exit code (Node can crash on exit after a good login)
    if (-not (Test-Path (Join-Path $Here 'data\ring-token.json'))) { throw 'Ring login failed. Fix it, then run this installer again.' }
}

# --- firewall: home network + Tailscale only ---
Step 'Firewall'
Get-NetFirewallRule -DisplayName 'DoorCam recorder' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'DoorCam recorder' -Direction Inbound -Protocol TCP -LocalPort $cfg.port `
    -RemoteAddress LocalSubnet, '100.64.0.0/10' -Action Allow -Profile Any | Out-Null
Write-Host "Port $($cfg.port) open to your local network and Tailscale only."

# --- background task at boot ---
Step 'Autostart'
$taskName = 'DoorCam Recorder'
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
$action = New-ScheduledTaskAction -Execute $NodeExe -Argument 'index.mjs' -WorkingDirectory $Here
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero)
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings | Out-Null
Start-ScheduledTask -TaskName $taskName
Start-Sleep 4

# --- done ---
$lan = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -match '^(192\.168|10\.|172\.(1[6-9]|2\d|3[01]))' -and $_.InterfaceAlias -notmatch 'vEthernet|Tailscale|VMware|VirtualBox' } | Select-Object -First 1).IPAddress
Step 'Done'
Write-Host "Recorder is running and will start automatically at boot."
Write-Host "Open on any device at home:  http://$($lan):$($cfg.port)"
Write-Host "Access key:                  $($cfg.apiKey)"
Write-Host "Log file:                    $Here\data\recorder.log"
Write-Host "`nNext: open that address in a browser here -> Settings (gear) -> scan the QR code with your phone."
Write-Host "For away-from-home access, install Tailscale on this computer and turn on 'Run unattended' in its tray menu."
