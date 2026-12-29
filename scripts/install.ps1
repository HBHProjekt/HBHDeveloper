<#
.SYNOPSIS
  Installs or updates the HBH Developer on this PC, for the signed-in user. No administrator needed.
.DESCRIPTION
  Builds the program into %USERPROFILE%\HBHDeveloper\app, asks for the HBHApp API key the first time,
  checks everything it needs and then registers the scheduled task "HBH Developer". The task looks
  every 5 minutes whether the program runs and starts it if not. It runs while you are signed in to
  Windows (locked is fine) and the PC is awake. Run it again after a git pull to update.
#>
param([switch]$NewKey)
$ErrorActionPreference = 'Stop'
$task = 'HBH Developer'
$repo = Split-Path $PSScriptRoot
$root = Join-Path $env:USERPROFILE 'HBHDeveloper'
$app = Join-Path $root 'app'
$exe = Join-Path $app 'HBHDeveloper.exe'
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'

if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
    Disable-ScheduledTask -TaskName $task | Out-Null
    Stop-ScheduledTask -TaskName $task
}
# A job it was working on is picked up again after the start.
Get-Process HBHDeveloper -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Start-Sleep -Seconds 2

& $dotnet publish (Join-Path $repo 'src\HBHDeveloper') -c Release -o $app --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'The program could not be built.' }

if ($NewKey -or -not (Test-Path (Join-Path $root 'api-key.dat'))) {
    & $exe set-key
    if ($LASTEXITCODE -ne 0) { throw 'No API key was saved.' }
}

& $exe check
if ($LASTEXITCODE -ne 0) {
    Write-Host "`nNot started: correct what is MISSING above and run this script again." -ForegroundColor Yellow
    exit 1
}

# conhost --headless: no console window on the desktop.
$action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\conhost.exe" -Argument "--headless `"$exe`" run" -WorkingDirectory $app
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5)
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName $task
Write-Host "`nThe HBH Developer is running. Logs: $root\logs" -ForegroundColor Green
