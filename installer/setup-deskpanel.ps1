# Used by the DeskPanel setup (installer\deskpanel.iss). Not meant to be run by hand.
#   -Action stop       stop the running agent, its task and helpers (also for upgrades)
#   -Action configure  data folder, bundled plugins, firewall rules, scheduled task / autostart
param(
    [Parameter(Mandatory)][ValidateSet('stop', 'configure')][string]$Action,
    [Parameter(Mandatory)][string]$InstallDir,
    [ValidateSet('admin', 'user')][string]$Mode = 'admin',
    [int]$Autostart = 0,
    [string]$LogFile = (Join-Path $env:TEMP 'DeskPanel-setup.log')
)
$ErrorActionPreference = 'Continue'
$InstallDir = $InstallDir.TrimEnd('\')
function Log($m) { try { Add-Content -Path $LogFile -Value ('{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $m) -Encoding UTF8 } catch { } }
$task = 'DeskPanel DeckAgent'
$exe = Join-Path $InstallDir 'DeckAgent.exe'
$dataAdmin = Join-Path $env:ProgramData 'DeskPanel'
$dataUser = Join-Path $env:LOCALAPPDATA 'DeskPanel\data'

if ($Action -eq 'stop') {
    Log "stop agent (InstallDir=$InstallDir)"
    Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
    foreach ($i in 1..3) {
        $procs = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
            $_.ProcessId -ne $PID -and ($_.Name -eq 'DeckAgent.exe' -or
                ($_.ExecutablePath -and $_.ExecutablePath.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase)) -or
                ($_.CommandLine -and $_.CommandLine.IndexOf($dataAdmin + '\plugins', [StringComparison]::OrdinalIgnoreCase) -ge 0)) })
        if (-not $procs) { break }
        foreach ($p in $procs) { Log "  stopping $($p.Name) $($p.ProcessId)"; Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 1
    }
    exit 0
}

# ---- configure
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($Mode -eq 'admin' -and -not $isAdmin) { Log 'admin mode needs admin rights'; exit 2 }
$data = if ($Mode -eq 'admin') { $dataAdmin } else { $dataUser }
Log "configure mode=$Mode data=$data autostart=$Autostart"
New-Item -ItemType Directory -Force (Join-Path $data 'logs') | Out-Null
$plugins = Join-Path $data 'plugins'
New-Item -ItemType Directory -Force $plugins | Out-Null

if ($Mode -eq 'admin') {
    # same rights as the script based installer: only admins write there, normal users may read
    $admins = '*S-1-5-32-544'; $system = '*S-1-5-18'; $users = '*S-1-5-32-545'
    $owner = (Get-Acl $data).GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin 'S-1-5-32-544', 'S-1-5-18', ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)) {
        Log "$data is owned by $owner, not touching its rights"; exit 3
    }
    icacls $data /setowner $admins /T /C /Q | Out-Null
    icacls $data /reset /T /C /Q | Out-Null
    icacls $data /inheritance:r /grant:r "${system}:(OI)(CI)F" "${admins}:(OI)(CI)F" /Q | Out-Null
    icacls (Join-Path $data 'logs') /grant "${users}:(OI)(CI)RX" /Q | Out-Null
    icacls $data /grant "${users}:RX" /Q | Out-Null
    icacls $plugins /grant "${users}:(OI)(CI)RX" /Q | Out-Null
}
# bundled plugins
$bundled = Join-Path $InstallDir 'plugins'
if (Test-Path $bundled) {
    # a plugin is only written if it is missing or the bundled one is newer; nothing is deleted, so your own
    # folders, extra files and a newer installed version stay
    function Get-PluginVersion($folder) {
        try { [version](Get-Content -LiteralPath (Join-Path $folder 'plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version } catch { $null }
    }
    foreach ($folder in Get-ChildItem $bundled -Directory) {
        $target = Join-Path $plugins $folder.Name
        if (Test-Path (Join-Path $target 'plugin.json')) {
            $have = Get-PluginVersion $target
            $offered = Get-PluginVersion $folder.FullName
            if (-not $have -or -not $offered -or $offered -le $have) { continue }
        }
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item (Join-Path $folder.FullName '*') $target -Recurse -Force -ErrorAction SilentlyContinue
        if ($Mode -eq 'admin') { icacls $target /grant "*S-1-5-32-545:(OI)(CI)RX" /T /Q | Out-Null }
    }
}

if ($Mode -eq 'admin') {
    # firewall: only the local subnet, only this program
    Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    $common = @{ Group = 'DeskPanel'; Direction = 'Inbound'; Action = 'Allow'; Program = $exe; RemoteAddress = 'LocalSubnet'; Profile = 'Private,Domain' }
    New-NetFirewallRule @common -DisplayName 'DeskPanel WebSocket (TCP 8765)' -Protocol TCP -LocalPort 8765 | Out-Null
    New-NetFirewallRule @common -DisplayName 'DeskPanel Discovery (UDP 8766)' -Protocol UDP -LocalPort 8766 | Out-Null
    # the PC's own hotspot: Windows puts it in the public profile, so these cover only its network (192.168.137.x)
    $hotspot = @{ Group = 'DeskPanel'; Direction = 'Inbound'; Action = 'Allow'; Program = $exe; RemoteAddress = '192.168.137.0/24'; Profile = 'Any' }
    New-NetFirewallRule @hotspot -DisplayName 'DeskPanel Hotspot (TCP 8765)' -Protocol TCP -LocalPort 8765 | Out-Null
    New-NetFirewallRule @hotspot -DisplayName 'DeskPanel Hotspot (UDP 8766)' -Protocol UDP -LocalPort 8766 | Out-Null
    # the agent runs elevated (sensors): a scheduled task starts it. Without a logon trigger it only starts by hand.
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $reg = @{
        TaskName = $task; Force = $true
        Action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $InstallDir
        Principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
        Settings = New-ScheduledTaskSettingsSet -Priority 4 -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    }
    if ($Autostart) { $reg.Trigger = New-ScheduledTaskTrigger -AtLogOn -User $user }
    Register-ScheduledTask @reg | Out-Null
    Log 'task registered'
} else {
    $run = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    if ($Autostart) { Set-ItemProperty $run -Name 'DeskPanel' -Value ('"{0}" --data-dir "{1}"' -f $exe, $data) } else { Remove-ItemProperty $run -Name 'DeskPanel' -ErrorAction SilentlyContinue }
    Log 'user mode: autostart via HKCU Run, no firewall rule, no sensors'
}
exit 0
