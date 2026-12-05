# Removes the virtual display again: device, driver package and settings folder.
# -WhatIf only lists what would be removed (works without admin rights).
param([switch]$WhatIf)
$ErrorActionPreference = 'Stop'
$hardwareId = 'Root\MttVDD'

$devices = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | Where-Object {
        (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_HardwareIds).Data -contains $hardwareId })
$packages = @(Get-CimInstance Win32_PnPSignedDriver -Filter "HardWareID='ROOT\\MTTVDD'" -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty InfName -Unique)
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) {
    # also finds a package whose device is already gone
    $packages = @($packages + (Get-WindowsDriver -Online | Where-Object OriginalFileName -like '*\mttvdd.inf*' | Select-Object -ExpandProperty Driver) | Sort-Object -Unique)
}
$folder = 'C:\VirtualDisplayDriver'

if ($WhatIf) {
    foreach ($d in $devices) { "wuerde Geraet entfernen: $($d.FriendlyName) ($($d.InstanceId))" }
    foreach ($p in $packages) { "wuerde Treiberpaket loeschen: $p" }
    if (Test-Path $folder) { "wuerde Ordner loeschen: $folder" }
    if (-not $devices -and -not $packages -and -not (Test-Path $folder)) { 'nichts zu entfernen' }
    return
}
if (-not $isAdmin) { throw 'Bitte als Administrator ausfuehren (oder -WhatIf).' }
foreach ($d in $devices) { pnputil /remove-device $d.InstanceId | Out-Null; "Geraet entfernt: $($d.InstanceId)" }
foreach ($p in $packages) { pnputil /delete-driver $p /uninstall /force | Out-Null; "Treiberpaket geloescht: $p" }
if (Test-Path $folder) { Remove-Item $folder -Recurse -Force; "Ordner geloescht: $folder" }
'Virtueller Bildschirm entfernt.'
