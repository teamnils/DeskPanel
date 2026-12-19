# DeskPanel hotspot helper: drives the Windows Mobile Hotspot (WinRT) for the agent.
# One JSON request per line on stdin, one JSON reply per line on stdout. Ends when stdin closes.
# Requests: {"cmd":"status"}, {"cmd":"start","ssid":"...","password":"..."}, {"cmd":"stop","restoreTimeout":true}
# The tests dot-source this file and replace the functions that talk to Windows.
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime]
$null = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime]
$null = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime]

$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 }
$asTaskResult = @($asTask | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
$asTaskAction = @($asTask | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]

function Wait-Result($operation) {
    $type = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]
    $task = $script:asTaskResult.MakeGenericMethod($type).Invoke($null, @($operation))
    if (-not $task.Wait(30000)) { throw 'timeout' }
    $task.Result
}

function Wait-Action($action) {
    $task = $script:asTaskAction.Invoke($null, @($action))
    if (-not $task.Wait(30000)) { throw 'timeout' }
}

function Test-WifiAdapter {
    [bool]([System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
        Where-Object { $_.NetworkInterfaceType -eq 'Wireless80211' })
}

# The connection to share: the one that has the internet, preferably the cable.
function Get-SharedProfile {
    $info = [Windows.Networking.Connectivity.NetworkInformation]
    $internet = $info::GetInternetConnectionProfile()
    if ($null -ne $internet -and $internet.NetworkAdapter.IanaInterfaceType -eq 6) { return $internet }
    $cable = @($info::GetConnectionProfiles() | Where-Object {
            $null -ne $_.NetworkAdapter -and $_.NetworkAdapter.IanaInterfaceType -eq 6 -and
            [string]$_.GetNetworkConnectivityLevel() -eq 'InternetAccess' })
    if ($cable.Count -gt 0) { return $cable[0] }
    return $internet
}

function Get-Capability($source) {
    [string][Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($source)
}

function Get-Manager($source) {
    [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($source)
}

# Windows switches the hotspot off when no device is connected for a while.
function Disable-IdleTimeout {
    try {
        $type = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]
        if (-not $type::IsNoConnectionsTimeoutEnabled()) { return $false }
        $type::DisableNoConnectionsTimeout()
        return $true
    }
    catch { return $false }
}

function Enable-IdleTimeout {
    try { [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::EnableNoConnectionsTimeout() } catch { }
}

function Get-State($manager) {
    switch ([string]$manager.TetheringOperationalState) {
        'On' { 'on' }
        'InTransition' { 'transition' }
        default { 'off' }
    }
}

function New-Reply($state, $clients = 0, $code = $null, $detail = $null) {
    @{ state = $state; clients = [int]$clients; error = $code; detail = $detail }
}

# 2.4 GHz and WPA2: the panel phone can do neither 5 GHz nor WPA3.
function Set-AccessPoint($manager, $ssid, $password) {
    $config = $manager.GetCurrentAccessPointConfiguration()
    $band = [Windows.Networking.NetworkOperators.TetheringWiFiBand]::TwoPointFourGigahertz
    if (-not $config.IsBandSupported($band)) { return 'band' }
    $config.Ssid = [string]$ssid
    $config.Passphrase = [string]$password
    $config.Band = $band
    # Not on every Windows build; older ones use WPA2 anyway.
    try { $config.AuthenticationKind = [Windows.Networking.NetworkOperators.TetheringWiFiAuthenticationKind]::Wpa2 } catch { }
    Wait-Action ($manager.ConfigureAccessPointAsync($config))
    return $null
}

function Invoke-Request($request) {
    if (-not (Test-WifiAdapter)) { return New-Reply 'off' 0 'no_adapter' }
    $source = Get-SharedProfile
    if ($null -eq $source) { return New-Reply 'off' 0 'no_internet' }
    $capability = Get-Capability $source
    if ($capability -ne 'Enabled') {
        $code = if ($capability -like '*GroupPolicy*' -or $capability -like '*Operator*') { 'policy' } else { 'unsupported' }
        return New-Reply 'off' 0 $code $capability
    }
    $manager = Get-Manager $source
    $state = Get-State $manager
    switch ([string]$request.cmd) {
        'start' {
            # A running hotspot is left as it is.
            if ($state -ne 'off') { return New-Reply $state $manager.ClientCount }
            $problem = Set-AccessPoint $manager $request.ssid $request.password
            if ($problem) { return New-Reply 'off' 0 $problem }
            $disabled = Disable-IdleTimeout
            $answer = Wait-Result ($manager.StartTetheringAsync())
            if ([string]$answer.Status -ne 'Success') {
                if ($disabled) { Enable-IdleTimeout }
                return New-Reply (Get-State $manager) 0 'failed' ("$($answer.Status) $($answer.AdditionalErrorMessage)".Trim())
            }
            $reply = New-Reply 'on' $manager.ClientCount
            $reply.timeoutDisabled = $disabled
            return $reply
        }
        'stop' {
            if ($state -ne 'off') {
                $answer = Wait-Result ($manager.StopTetheringAsync())
                if ([string]$answer.Status -ne 'Success') {
                    return New-Reply (Get-State $manager) $manager.ClientCount 'failed' ([string]$answer.Status)
                }
            }
            if ($request.restoreTimeout -eq $true) { Enable-IdleTimeout }
            return New-Reply 'off'
        }
        default { return New-Reply $state $manager.ClientCount }
    }
}

# Dot-sourced (tests): only define the functions.
if ($MyInvocation.InvocationName -eq '.') { return }

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
while ($null -ne ($line = $stdin.ReadLine())) {
    $request = $null
    try {
        $request = ConvertFrom-Json $line
        $reply = Invoke-Request $request
    }
    catch {
        $text = $_.Exception.Message
        if ($request.password) { $text = $text.Replace([string]$request.password, '***') }
        $reply = New-Reply 'off' 0 'failed' $text
    }
    $stdout.WriteLine((ConvertTo-Json $reply -Compress))
}
