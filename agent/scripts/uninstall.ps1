# Removes DeckAgent. Thin wrapper: the real work is in uninstall-deskpanel.ps1 in the repository root
# (also shipped in the install folder). config.json and plugins stay unless -RemoveData is given.
# -RemoveDisplay also removes the Virtual Display Driver, whoever installed it.
# -WhatIf only lists what would be removed (no admin rights needed).
param([switch]$RemoveData, [switch]$RemoveDisplay, [switch]$WhatIf)
$script = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'uninstall-deskpanel.ps1'
if (-not (Test-Path $script)) { $script = Join-Path $PSScriptRoot 'uninstall-deskpanel.ps1' }
$forward = @{}
if ($RemoveData) { $forward.RemoveData = $true } else { $forward.KeepData = $true }
if ($RemoveDisplay) { $forward.RemoveDisplay = $true }
if ($WhatIf) { $forward.WhatIf = $true }
& $script @forward
