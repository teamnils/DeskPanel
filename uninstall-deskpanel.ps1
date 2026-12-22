# DeskPanel uninstaller (standalone fallback, also used by the setup's uninstaller).
# Stops the agent and its helpers, removes autostart, tasks, firewall rules, shortcuts, the Apps & features entry
# and the program/data folders. Never fails on missing or locked files (locked ones are removed on next reboot).
# Log: %TEMP%\DeskPanel-uninstall.log
#   powershell -ExecutionPolicy Bypass -File uninstall-deskpanel.ps1 [-KeepData | -RemoveData] [-Quiet] [-WhatIf]
param(
    [string]$InstallDir,       # default: read from the registry, else Program Files\DeskPanel
    [switch]$KeepData,         # keep config.json, plugins and logs
    [switch]$RemoveData,       # delete them without asking
    [switch]$RemoveDisplay,    # also remove the virtual display driver (agent\scripts\uninstall-display.ps1)
    [switch]$Quiet,            # no questions, no pause; keeps data unless -RemoveData
    [switch]$FromInstaller,    # called by the setup's uninstaller: it removes its own registry entry and files
    [switch]$Elevated,         # internal
    [switch]$WhatIf            # only list what would be removed
)
$ErrorActionPreference = 'Continue'
$log = Join-Path $env:TEMP 'DeskPanel-uninstall.log'
$de = (Get-UICulture).TwoLetterISOLanguageName -eq 'de'
function T($d, $e) { if ($de) { $d } else { $e } }
function Log($m) {
    $line = '{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $m
    Write-Host $line
    try { Add-Content -Path $log -Value $line -Encoding UTF8 } catch { }
}
function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ---- where is it installed? (never hardcode: the user may have picked another folder)
$uninstallRoots = @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')
function Get-DeskPanelEntries {
    foreach ($root in $uninstallRoots) {
        if (-not (Test-Path $root)) { continue }
        foreach ($k in Get-ChildItem $root -ErrorAction SilentlyContinue) {
            $p = Get-ItemProperty $k.PSPath -ErrorAction SilentlyContinue
            if ($p -and ($k.PSChildName -like 'DeskPanel*' -or $p.DisplayName -eq 'DeskPanel')) { [pscustomobject]@{ Path = $k.PSPath; Props = $p } }
        }
    }
}
$entries = @(Get-DeskPanelEntries)
if (-not $InstallDir) {
    $InstallDir = $entries | ForEach-Object { $_.Props.InstallLocation } | Where-Object { $_ } | Select-Object -First 1
    if (-not $InstallDir -and $PSScriptRoot -and (Test-Path (Join-Path $PSScriptRoot 'DeckAgent.exe'))) { $InstallDir = $PSScriptRoot }
    if (-not $InstallDir) { $InstallDir = Join-Path $env:ProgramFiles 'DeskPanel' }
}
$InstallDir = $InstallDir.TrimEnd('\')
$dataDirs = @((Join-Path $env:ProgramData 'DeskPanel'), (Join-Path $env:LOCALAPPDATA 'DeskPanel'), (Join-Path $env:APPDATA 'DeskPanel'), (Join-Path $env:LOCALAPPDATA 'de.teamnils.deskpanelsetup'),
    (Join-Path $env:LOCALAPPDATA 'de.teamnils.deskpanel'), (Join-Path $env:APPDATA 'de.teamnils.deskpanel'))
$programDirs = @($InstallDir, (Join-Path $env:LOCALAPPDATA 'Programs\DeskPanel')) | Select-Object -Unique

# ---- admin rights: needed for Program Files, the scheduled task, firewall rules and ProgramData
if (-not $WhatIf -and -not $FromInstaller -and -not (Test-Admin) -and -not $Elevated) {
    Log (T 'Administratorrechte werden angefordert ...' 'Asking for administrator rights ...')
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated', '-InstallDir', "`"$InstallDir`"")
    foreach ($s in 'KeepData', 'RemoveData', 'RemoveDisplay', 'Quiet', 'FromInstaller') { if ((Get-Variable $s).Value) { $argList += "-$s" } }
    if (-not $KeepData -and -not $RemoveData -and -not $Quiet) {
        # ask here, the elevated window may be hidden from the user
        $a = Read-Host (T 'Eigene Daten (config.json, Plugins, Logs) ebenfalls loeschen? [j/N]' 'Also delete your data (config.json, plugins, logs)? [y/N]')
        $argList += $(if ($a -match '^(j|y)') { '-RemoveData' } else { '-KeepData' })
    }
    try {
        $p = Start-Process powershell -Verb RunAs -Wait -PassThru -ArgumentList $argList
        exit $p.ExitCode
    } catch {
        Log (T 'Keine Administratorrechte: es wird nur entfernt, was ohne sie geht.' 'No administrator rights: only removing what works without.')
    }
}
Log "DeskPanel uninstall start. InstallDir=$InstallDir admin=$(Test-Admin) whatif=$WhatIf"
$deleteData = [bool]$RemoveData
Log "delete user data: $deleteData"

# ---- delete on reboot for whatever stays locked
Add-Type -ErrorAction SilentlyContinue -Namespace DP -Name Native -MemberDefinition '[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true, CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern bool MoveFileEx(string from, string to, int flags);'
$script:rebootNeeded = $false
function Remove-OnReboot($path) {
    try { if ([DP.Native]::MoveFileEx($path, $null, 4)) { $script:rebootNeeded = $true; Log "  locked, will be removed on reboot: $path" } } catch { }
}
function Remove-Tree($path) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return }
    if ($WhatIf) { Log (T "wuerde loeschen: $path" "would delete: $path"); return }
    Log (T "loesche $path" "deleting $path")
    try { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop; return } catch { }
    # file by file, deepest first, so one locked file does not block the rest
    Get-ChildItem -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
        try { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop } catch { if (Test-Path -LiteralPath $_.FullName) { Remove-OnReboot $_.FullName } }
    }
    try { Remove-Item -LiteralPath $path -Force -Recurse -ErrorAction Stop } catch { if (Test-Path -LiteralPath $path) { Remove-OnReboot $path } }
}

# ---- removes only what DeskPanel itself put into a program folder; foreign files stay, the folder goes only if empty
function Get-OwnFiles([string]$dir) {
    $manifest = Join-Path $dir 'deskpanel-files.txt'
    $names = @('deskpanel-files.txt', 'install-mode', 'apk-cert.sha256', 'uninstall-deskpanel.ps1',
        'adb\adb.exe', 'adb\AdbWinApi.dll', 'adb\AdbWinUsbApi.dll', 'adb\NOTICE.txt')
    if (Test-Path -LiteralPath $manifest) {
        $names += @(Get-Content -LiteralPath $manifest -Encoding UTF8 | Where-Object { $_ -and $_.Trim() })
    } else {
        # an install without the list: the known files, and the libraries only of a folder that is DeskPanel's
        $names += 'DeckAgent.exe', 'DeskPanel.exe', 'DeskPanel.apk', 'hotspot.ps1', 'DeckAgent.deps.json', 'DeckAgent.runtimeconfig.json', 'createdump.exe'
        if (Test-Path -LiteralPath (Join-Path $dir 'DeckAgent.dll')) {
            $names += @(Get-ChildItem -LiteralPath $dir -Filter '*.dll' -File -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
            foreach ($sub in Get-ChildItem -LiteralPath $dir -Directory -ErrorAction SilentlyContinue) {
                if ($sub.Name -eq 'plugins') { $names += @(Get-ChildItem -LiteralPath $sub.FullName -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($dir.Length + 1) }) }
                else { $names += @(Get-ChildItem -LiteralPath $sub.FullName -Filter '*.resources.dll' -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($dir.Length + 1) }) }
            }
        }
    }
    $root = [IO.Path]::GetFullPath($dir).TrimEnd('\') + '\'
    foreach ($n in $names) {
        $full = [IO.Path]::GetFullPath((Join-Path $dir $n.Trim()))
        if ($full.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $full -PathType Leaf)) { $full }
    }
}
function Remove-OwnFiles([string]$dir) {
    if (-not $dir -or -not (Test-Path -LiteralPath $dir)) { return }
    $own = @(Get-OwnFiles $dir | Select-Object -Unique)
    if ($WhatIf) { foreach ($f in $own) { Log (T "wuerde loeschen: $f" "would delete: $f") }; return }
    Log (T "loesche die Dateien von DeskPanel in $dir ($($own.Count))" "deleting DeskPanel's own files in $dir ($($own.Count))")
    foreach ($f in $own) {
        try { Remove-Item -LiteralPath $f -Force -ErrorAction Stop } catch { if (Test-Path -LiteralPath $f) { Remove-OnReboot $f } }
    }
    # empty folders, deepest first; a folder with anything else in it stays
    Get-ChildItem -LiteralPath $dir -Recurse -Directory -Force -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
        if (-not (Get-ChildItem -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
    }
    if (-not (Get-ChildItem -LiteralPath $dir -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue }
    elseif (Test-Path -LiteralPath $dir) { Log (T "Der Ordner bleibt, es liegen noch fremde Dateien darin: $dir" "The folder stays, it still holds other files: $dir") }
}

# ---- 1. scheduled tasks, then every process that could lock files (agent, plugin host, plugin children)
foreach ($t in @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'DeskPanel*' })) {
    if ($WhatIf) { Log (T "wuerde Aufgabe entfernen: $($t.TaskName)" "would remove task: $($t.TaskName)"); continue }
    Log "removing scheduled task: $($t.TaskName)"
    Stop-ScheduledTask -TaskName $t.TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $t.TaskName -Confirm:$false -ErrorAction SilentlyContinue
}
$roots = @($programDirs) + @($dataDirs) | Where-Object { $_ -and $_.Length -gt 10 }
# never kill ourselves or whoever started us (the setup's uninstaller lives in the install folder)
$safe = @{}
$all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
for ($id = $PID; $id -and -not $safe.ContainsKey([int]$id); ) {
    $safe[[int]$id] = $true
    $id = ($all | Where-Object { $_.ProcessId -eq $id } | Select-Object -First 1).ParentProcessId
}
function Get-DeskPanelProcesses {
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $proc = $_
        if ($safe.ContainsKey([int]$proc.ProcessId) -or $proc.Name -like 'unins*' -or $proc.Name -like '_unins*') { return $false }
        if ($proc.Name -eq 'DeckAgent.exe') { return $true }
        foreach ($r in $roots) {
            if (($proc.ExecutablePath -and $proc.ExecutablePath.StartsWith($r, [StringComparison]::OrdinalIgnoreCase)) -or
                ($proc.CommandLine -and $proc.CommandLine.IndexOf($r, [StringComparison]::OrdinalIgnoreCase) -ge 0)) { return $true }
        }
        return $false
    }
}
foreach ($i in 1..3) {
    $procs = @(Get-DeskPanelProcesses)
    if (-not $procs) { break }
    foreach ($p in $procs) {
        if ($WhatIf) { Log (T "wuerde Prozess beenden: $($p.Name) ($($p.ProcessId))" "would stop process: $($p.Name) ($($p.ProcessId))"); continue }
        Log "stopping process: $($p.Name) ($($p.ProcessId))"
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($WhatIf) { break }
    Start-Sleep -Seconds 1
}

# ---- 2. autostart entries (Run keys, Startup folder)
foreach ($key in 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run') {
    foreach ($name in 'DeskPanel', 'DeckAgent') {
        if ($null -ne (Get-ItemProperty $key -Name $name -ErrorAction SilentlyContinue)) {
            if ($WhatIf) { Log "would remove autostart: $key\$name" } else { Log "removing autostart: $key\$name"; Remove-ItemProperty $key -Name $name -ErrorAction SilentlyContinue }
        }
    }
}

# ---- 3. firewall rules (our group, plus any rule pointing at the program)
if (Get-Command Get-NetFirewallRule -ErrorAction SilentlyContinue) {
    $rules = @(Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue)
    $rules += @(Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | Where-Object { $_.Program -and $_.Program.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } | Get-NetFirewallRule -ErrorAction SilentlyContinue)
    foreach ($r in $rules | Sort-Object Name -Unique) {
        if ($WhatIf) { Log (T "wuerde Firewallregel entfernen: $($r.DisplayName)" "would remove firewall rule: $($r.DisplayName)"); continue }
        Log "removing firewall rule: $($r.DisplayName)"
        Remove-NetFirewallRule -Name $r.Name -ErrorAction SilentlyContinue
    }
}

# ---- 4. shortcuts
$links = @()
foreach ($dir in [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory'),
                 [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms'),
                 [Environment]::GetFolderPath('Startup'), [Environment]::GetFolderPath('CommonStartup')) {
    if (-not $dir) { continue }
    $links += Join-Path $dir 'DeskPanel.lnk'
}
# a start menu folder, never a folder of that name on the desktop
foreach ($dir in [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms')) {
    $folder = Join-Path $dir 'DeskPanel'
    if ($dir -and (Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force | Where-Object { $_.Name -notlike '*.lnk' -and $_.Name -notlike '*.url' })) { $links += $folder }
}
foreach ($l in $links) { if (Test-Path -LiteralPath $l) { Remove-Tree $l } }

# ---- 5. program folders, then data
foreach ($d in $programDirs) {
    if ($FromInstaller) { break }   # the setup's uninstaller removes its own files and folder
    if ($PSScriptRoot -and $PSScriptRoot.StartsWith($d, [StringComparison]::OrdinalIgnoreCase)) {
        # this script lives in the folder: remove it last, on reboot if it is still open
        Log 'script runs from the install folder, it is removed on next reboot'
        if (-not $WhatIf) { Remove-OnReboot $PSCommandPath }
    }
    Remove-OwnFiles $d
}
if ($deleteData -or $WhatIf -and $RemoveData) { foreach ($d in $dataDirs) { Remove-Tree $d } }
else { Log (T 'Eigene Daten bleiben erhalten.' 'Your data is kept.') }

# ---- 6. optional virtual display driver
if ($RemoveDisplay) {
    $display = Join-Path $PSScriptRoot 'agent\scripts\uninstall-display.ps1'
    if (-not (Test-Path $display)) { $display = Join-Path $PSScriptRoot 'uninstall-display.ps1' }
    if (Test-Path $display) { if ($WhatIf) { & $display -WhatIf } else { & $display } } else { Log 'uninstall-display.ps1 not found' }
}

# ---- 7. Apps & features entry (the setup's uninstaller removes its own)
if (-not $FromInstaller) {
    foreach ($e in $entries) {
        if ($WhatIf) { Log "would remove registry key: $($e.Path)" } else { Log "removing registry key: $($e.Path)"; Remove-Item -LiteralPath $e.Path -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# ---- result
$left = @($programDirs | Where-Object { -not $FromInstaller -and (Test-Path -LiteralPath $_) })
$msg = if ($WhatIf) { T 'Nur Vorschau, es wurde nichts entfernt.' 'Preview only, nothing was removed.' }
       elseif ($left -and -not $script:rebootNeeded) { T "Nicht alles konnte entfernt werden: $($left -join ', ')" "Not everything could be removed: $($left -join ', ')" }
       elseif ($script:rebootNeeded) { T 'DeskPanel entfernt. Einige Dateien werden beim naechsten Neustart geloescht.' 'DeskPanel removed. Some files are deleted on the next reboot.' }
       else { T 'DeskPanel wurde entfernt.' 'DeskPanel was removed.' }
Log $msg
Log "log file: $log"
if (-not $Quiet -and -not $FromInstaller -and -not $Elevated) { Read-Host (T 'Enter zum Schliessen' 'Press Enter to close') | Out-Null }
exit 0
