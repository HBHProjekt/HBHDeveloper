<# Stops the HBH Developer and removes its scheduled task. Its folder (state, logs, key) stays. #>
$ErrorActionPreference = 'Stop'
$exe = Join-Path $env:USERPROFILE 'HBHDeveloper\app\HBHDeveloper.exe'
if (Get-ScheduledTask -TaskName 'HBH Developer' -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName 'HBH Developer' -Confirm:$false
}
Get-Process HBHDeveloper -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Write-Host 'Stopped and removed.'
