# Run as your normal user (update.cmd): raises itself once through UAC and runs install.ps1.
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$source = Join-Path $repo 'dist\agent'
if (-not (Test-Path (Join-Path $source 'DeckAgent.exe'))) {
    throw "Nichts zu installieren: $source fehlt. Erst veroeffentlichen (siehe README.md)."
}
$log = Join-Path $repo 'dist\install.log'
$user = "$env:USERDOMAIN\$env:USERNAME"
# The virtual display driver is installed in the same elevated run, if it is not there yet.
$display = Join-Path $repo 'dist\vdd'
$arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSScriptRoot\install.ps1`" -Source `"$source`" -User `"$user`" -LogFile `"$log`" -DisplaySource `"$display`""
$process = Start-Process powershell -Verb RunAs -Wait -PassThru -ArgumentList $arguments
Get-Content $log | Select-String 'FEHLER|erfolgreich|Virtuell'
# Resolution and position are per user settings, so this runs without admin rights. Only for a virtual
# display that comes with this installation: one you set up yourself is left alone.
if (Test-Path (Join-Path $display 'MttVDD.inf')) {
    try { & (Join-Path $PSScriptRoot 'set-display.ps1') } catch { Write-Warning $_.Exception.Message }
}
exit $process.ExitCode
