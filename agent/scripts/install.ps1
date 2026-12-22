# Installs DeckAgent. Must run elevated. Re-running it updates the program and keeps config.json.
param(
    [Parameter(Mandatory)][string]$Source,   # folder with the published agent
    [Parameter(Mandatory)][string]$User,     # the desktop user, as DOMAIN\name
    [string]$LogFile,                        # optional transcript
    [string]$DisplaySource                   # optional: folder with the virtual display driver
)
$ErrorActionPreference = 'Stop'
if ($LogFile) { Start-Transcript -Path $LogFile -Force | Out-Null }
try {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) { throw 'Bitte als Administrator ausfuehren.' }
    if (-not (Test-Path (Join-Path $Source 'DeckAgent.exe'))) { throw "DeckAgent.exe fehlt in $Source" }

    $current = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    if ($current -ne $User) { throw "Erhoeht als $current, erwartet $User. Bitte mit dem eigenen Konto bestaetigen." }

    $program = Join-Path $env:ProgramFiles 'DeskPanel'
    $data = Join-Path $env:ProgramData 'DeskPanel'
    $exe = Join-Path $program 'DeckAgent.exe'
    $task = 'DeskPanel DeckAgent'
    $admins = '*S-1-5-32-544'; $system = '*S-1-5-18'; $users = '*S-1-5-32-545'

    if (-not (Get-Service PawnIO -ErrorAction SilentlyContinue) -and
        -not (Get-CimInstance Win32_SystemDriver -Filter "Name='PawnIO'")) {
        Write-Warning 'PawnIO fehlt: CPU-Temperatur und -Takt bleiben leer. Installieren: winget install namazso.PawnIO'
    }

    # stop a running copy
    Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
    Get-Process DeckAgent -ErrorAction SilentlyContinue | Where-Object Path -eq $exe | Stop-Process -Force
    Start-Sleep -Seconds 1

    # program files: only admins can write there, so the elevated task cannot be hijacked
    # only the files of the previous installation (its list), never anything else in that folder
    $previous = Join-Path $program 'deskpanel-files.txt'
    if (Test-Path $previous) {
        $root = [IO.Path]::GetFullPath($program).TrimEnd('\') + '\'
        foreach ($n in (Get-Content $previous -Encoding UTF8 | Where-Object { $_ })) {
            $full = [IO.Path]::GetFullPath((Join-Path $program $n.Trim()))
            if ($full.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $full -PathType Leaf)) { Remove-Item -LiteralPath $full -Force }
        }
    }
    New-Item -ItemType Directory -Force $program | Out-Null
    Copy-Item (Join-Path $Source '*') $program -Recurse -Force

    # data folder. Anyone may create folders in ProgramData, so never trust one we do not own.
    if (Test-Path $data) {
        $owner = (Get-Acl $data).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin 'S-1-5-32-544', 'S-1-5-18') {
            throw "$data existiert, gehoert aber nicht den Administratoren. Bitte pruefen und entfernen."
        }
    }
    New-Item -ItemType Directory -Force (Join-Path $data 'logs') | Out-Null
    icacls $data /setowner $admins /T /C /Q | Out-Null
    icacls $data /reset /T /C /Q | Out-Null
    icacls $data /inheritance:r /grant:r "${system}:(OI)(CI)F" "${admins}:(OI)(CI)F" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Rechte auf dem Datenordner konnten nicht gesetzt werden.' }
    # logs hold no secrets and may be read by the normal user
    icacls (Join-Path $data 'logs') /grant "${users}:(OI)(CI)RX" /Q | Out-Null
    icacls $data /grant "${users}:RX" /Q | Out-Null

    # plugins: only admins can add or change them; the plugin processes (normal user) may read them
    $plugins = Join-Path $data 'plugins'
    New-Item -ItemType Directory -Force $plugins | Out-Null
    icacls $plugins /grant "${users}:(OI)(CI)RX" /Q | Out-Null
    $bundled = Join-Path $Source 'plugins'
    if (Test-Path $bundled) {
        # the agent itself puts the plugins in place (one tested routine for setup and Linux): only missing or
        # newer ones, nothing is deleted, and saved settings stay
        $run = Start-Process -FilePath $exe -ArgumentList '--install-plugins', '--data-dir', ('"{0}"' -f $data) -Wait -PassThru
        if ($run.ExitCode -ne 0) { Write-Warning "plugins could not be installed (exit $($run.ExitCode))" }

    }

    # firewall: only the local subnet, only this program
    Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Get-NetFirewallApplicationFilter | Where-Object Program -eq $exe | Get-NetFirewallRule | Remove-NetFirewallRule
    $common = @{ Group = 'DeskPanel'; Direction = 'Inbound'; Action = 'Allow'; Program = $exe; RemoteAddress = 'LocalSubnet'; Profile = 'Private,Domain' }
    New-NetFirewallRule @common -DisplayName 'DeskPanel WebSocket (TCP 8765)' -Protocol TCP -LocalPort 8765 | Out-Null
    New-NetFirewallRule @common -DisplayName 'DeskPanel Discovery (UDP 8766)' -Protocol UDP -LocalPort 8766 | Out-Null
    # the PC's own hotspot: Windows puts it in the public profile, so these cover only its network (192.168.137.x)
    $hotspot = @{ Group = 'DeskPanel'; Direction = 'Inbound'; Action = 'Allow'; Program = $exe; RemoteAddress = '192.168.137.0/24'; Profile = 'Any' }
    New-NetFirewallRule @hotspot -DisplayName 'DeskPanel Hotspot (TCP 8765)' -Protocol TCP -LocalPort 8765 | Out-Null
    New-NetFirewallRule @hotspot -DisplayName 'DeskPanel Hotspot (UDP 8766)' -Protocol UDP -LocalPort 8766 | Out-Null

    # start at logon, elevated (needed for the sensors)
    Register-ScheduledTask -TaskName $task -Force `
        -Action (New-ScheduledTaskAction -Execute $exe -WorkingDirectory $program) `
        -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $User) `
        -Principal (New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest) `
        -Settings (New-ScheduledTaskSettingsSet -Priority 4 -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries `
            -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)) | Out-Null
    Start-ScheduledTask -TaskName $task
    Start-Sleep -Seconds 3
    if (-not (Get-Process DeckAgent -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)) {
        throw "DeckAgent laeuft nicht. Siehe $data\logs\agent.log"
    }
    Write-Output 'Installation erfolgreich.'

    if ($DisplaySource -and (Test-Path (Join-Path $DisplaySource 'MttVDD.inf'))) {
        # optional extra: a failure here must not undo the agent
        try { & (Join-Path $PSScriptRoot 'install-display.ps1') -Source $DisplaySource }
        catch { Write-Warning "Virtueller Bildschirm nicht installiert: $($_.Exception.Message)" }
    }
}
catch {
    # terminating errors do not show up in a transcript on their own
    Write-Host "FEHLER: $($_.Exception.Message)`n$($_.InvocationInfo.PositionMessage)"
    throw
}
finally {
    if ($LogFile) { Stop-Transcript | Out-Null }
}
