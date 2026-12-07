# Stops the DoorCam recorder and removes its autostart task + firewall rule.
# Your recordings in .\data are left alone.
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -NoExit -File `"$($MyInvocation.MyCommand.Path)`""
    exit
}
Stop-ScheduledTask -TaskName 'DoorCam Recorder' -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'DoorCam Recorder' -Confirm:$false -ErrorAction SilentlyContinue
Get-NetFirewallRule -DisplayName 'DoorCam recorder' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Write-Host 'DoorCam recorder removed. Recordings are still in the data folder.'
