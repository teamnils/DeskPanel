# Removes DeckAgent. Must run elevated. config.json and backups stay unless -RemoveData is given.
# -RemoveDisplay also removes the Virtual Display Driver, whoever installed it.
# -WhatIf only lists what would be removed (no admin rights needed).
param([switch]$RemoveData, [switch]$RemoveDisplay, [switch]$WhatIf)
$ErrorActionPreference = 'Stop'
$program = Join-Path $env:ProgramFiles 'DeskPanel'
$task = 'DeskPanel DeckAgent'
$display = Join-Path $PSScriptRoot 'uninstall-display.ps1'

if ($WhatIf) {
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) { "wuerde Aufgabe entfernen: $task" }
    Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue | ForEach-Object { "wuerde Firewallregel entfernen: $($_.DisplayName)" }
    if (Test-Path $program) { "wuerde Programm loeschen: $program" }
    $data = Join-Path $env:ProgramData 'DeskPanel'
    if ($RemoveData -and (Test-Path $data)) { "wuerde Daten loeschen: $data" }
    if ($RemoveDisplay) { & $display -WhatIf }
    return
}
Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
Get-Process DeckAgent -ErrorAction SilentlyContinue | Where-Object Path -like "$program\*" | Stop-Process -Force
Start-Sleep -Seconds 1
Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if (Test-Path $program) { Remove-Item $program -Recurse -Force }
if ($RemoveData) { Remove-Item (Join-Path $env:ProgramData 'DeskPanel') -Recurse -Force -ErrorAction SilentlyContinue }
if ($RemoveDisplay) { & $display }
Write-Output 'DeskPanel DeckAgent entfernt.'
