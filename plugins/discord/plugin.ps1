# DeskPanel plugin "discord": call page and buttons through Discord's local RPC (named pipe).
# Sign-in uses PKCE (no client secret). The token is stored encrypted for the current Windows user (DPAPI).
# Save as UTF-8 WITH BOM. Runs without admin rights.
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }
function Log([string]$text) { Send @{ type = 'log'; message = $text } }
$script:german = $env:DESKPANEL_LANG -ne 'en'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Only for automated tests: local stand-ins for discord.com.
$dryRun = $env:DESKPANEL_DRYRUN -eq '1'
$apiBase = 'https://discord.com/api'
$cdnBase = 'https://cdn.discordapp.com'
if ($dryRun -and $env:DESKPANEL_DISCORD_HTTP -like 'http://127.0.0.1:*') {
    $apiBase = $env:DESKPANEL_DISCORD_HTTP
    $cdnBase = $env:DESKPANEL_DISCORD_HTTP
}

$scopes = @('rpc', 'identify', 'rpc.voice.read', 'rpc.voice.write', 'rpc.video.read', 'rpc.video.write', 'rpc.screenshare.read', 'rpc.screenshare.write')

try {
    Add-Type -Namespace DeskPanel -Name Window -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindowAsync(System.IntPtr h, int cmd);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsIconic(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
'@
}
catch { Log "Window helper: $($_.Exception.Message)" }

# ---------------------------------------------------------------- state
$script:settings = $null
$script:pipe = $null
$script:readTask = $null
$script:header = New-Object byte[] 8
$script:authed = $false
$script:meId = ''
$script:waiting = @{}            # nonce -> @{ kind; action; channel; until }
$script:nextConnect = [DateTime]::MinValue
$script:authBlocked = $false     # the user declined: only ask again on request
$script:channelId = ''
$script:channelName = ''
$script:users = [ordered]@{}     # user id -> @{ name; avatar; mute; deaf; speaking }
$script:mute = $false
$script:deaf = $false
$script:video = $false
$script:screen = $false
$script:avatars = @{}            # "userid/hash" -> data URL
$script:buttons = @{}            # button id -> action id
$script:lastState = @{}          # button id -> last active value
$script:pageOpen = $false
$script:dirty = $false
$script:resend = 0               # full resends left after the page opened
$script:nextResend = [DateTime]::MinValue
$script:openedByUs = $false
$script:lastStatus = ''

function Set-Status([bool]$ok, [string]$message) {
    $key = "$ok $message"
    if ($key -eq $script:lastStatus) { return }
    $script:lastStatus = $key
    Send @{ type = 'status'; ok = $ok; message = $message }
}

# ---------------------------------------------------------------- token storage
function Get-TokenPath {
    $base = [Environment]::GetFolderPath('LocalApplicationData')
    return (Join-Path (Join-Path $base 'DeskPanel') 'discord.token')
}

function Save-Token($token) {
    try {
        $plain = ConvertTo-Json @{ client = [string]$script:settings.clientid; access = $token.access_token; refresh = $token.refresh_token } -Compress
        $sealed = ConvertFrom-SecureString (ConvertTo-SecureString $plain -AsPlainText -Force)
        $path = Get-TokenPath
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $path)
        Set-Content -LiteralPath $path -Value $sealed -Encoding Ascii
    }
    catch { Log (T 'Anmeldung konnte nicht gespeichert werden' 'Could not store the sign-in') }
}

function Read-Token {
    try {
        $path = Get-TokenPath
        if (-not (Test-Path -LiteralPath $path)) { return $null }
        $secure = ConvertTo-SecureString ((Get-Content -LiteralPath $path -Raw).Trim())
        $plain = (New-Object System.Net.NetworkCredential('', $secure)).Password
        $token = ConvertFrom-Json $plain
        if ([string]$token.client -ne [string]$script:settings.clientid) { return $null }
        return $token
    }
    catch { return $null }
}

function Remove-Token {
    try { Remove-Item -LiteralPath (Get-TokenPath) -Force } catch { }
}

# ---------------------------------------------------------------- pipe
function Write-Frame([int]$op, $obj) {
    if ($null -eq $script:pipe) { return }
    $body = $utf8.GetBytes((ConvertTo-Json $obj -Compress -Depth 8))
    $buf = New-Object byte[] (8 + $body.Length)
    [BitConverter]::GetBytes($op).CopyTo($buf, 0)
    [BitConverter]::GetBytes($body.Length).CopyTo($buf, 4)
    $body.CopyTo($buf, 8)
    try { $script:pipe.Write($buf, 0, $buf.Length); $script:pipe.Flush() }
    catch { Disconnect-Discord (T 'Verbindung zu Discord verloren' 'Lost connection to Discord') }
}

function Send-Rpc([string]$cmd, $params, [string]$kind, [hashtable]$extra, [string]$evt, [int]$seconds = 8) {
    $nonce = [guid]::NewGuid().ToString()
    $entry = @{ kind = $kind; until = (Get-Date).AddSeconds($seconds) }
    if ($extra) { foreach ($k in $extra.Keys) { $entry[$k] = $extra[$k] } }
    $script:waiting[$nonce] = $entry
    $message = @{ cmd = $cmd; args = $params; nonce = $nonce }
    if ($evt) { $message.evt = $evt }
    Write-Frame 1 $message
}

function Test-ClientId { return ([string]$script:settings.clientid) -match '^\d{15,22}$' }
function Get-ClientIdHint { return (T 'Discord Anwendungs-ID einmal in den Plugin-Einstellungen eintragen' 'Enter your Discord application ID once in the plugin settings') }

function Connect-Discord {
    $script:nextConnect = (Get-Date).AddSeconds(5)
    $clientId = [string]$script:settings.clientid
    if (-not (Test-ClientId)) { Set-Status $false (Get-ClientIdHint); return }
    foreach ($i in 0..9) {
        $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', "discord-ipc-$i", [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
        try { $p.Connect(100) } catch { $p.Dispose(); continue }
        $script:pipe = $p
        $script:readTask = $null
        Write-Frame 0 @{ v = 1; client_id = $clientId }
        return
    }
    Set-Status $false (T 'Discord läuft nicht' 'Discord is not running')
    $script:dirty = $true
}

function Disconnect-Discord([string]$reason) {
    if ($null -ne $script:pipe) { try { $script:pipe.Dispose() } catch { } }
    $script:pipe = $null
    $script:readTask = $null
    $script:authed = $false
    foreach ($entry in @($script:waiting.Values)) {
        if ($entry.action) { Send @{ type = 'result'; id = $entry.action; ok = $false; error = $reason } }
    }
    $script:waiting = @{}
    Clear-Call
    $script:mute = $false
    $script:deaf = $false
    $script:nextConnect = (Get-Date).AddSeconds(5)
    Set-Status $false $reason
    Send-States
}

# ---------------------------------------------------------------- sign-in
function Request-Token($form) {
    return (Invoke-RestMethod -Uri "$apiBase/oauth2/token" -Method Post -Body $form -TimeoutSec 8)
}

function Start-SignIn {
    $token = Read-Token
    if ($token -and $token.access) { Send-Rpc 'AUTHENTICATE' @{ access_token = $token.access } 'auth' @{ first = $true }; return }
    Start-Authorize
}

function Start-Refresh {
    $token = Read-Token
    if ($token -and $token.refresh) {
        try {
            $new = Request-Token @{ client_id = [string]$script:settings.clientid; grant_type = 'refresh_token'; refresh_token = $token.refresh }
            Save-Token $new
            Send-Rpc 'AUTHENTICATE' @{ access_token = $new.access_token } 'auth' @{ first = $false }
            return
        }
        catch { Log (T 'Anmeldung abgelaufen, frage neu an' 'Sign-in expired, asking again') }
    }
    Remove-Token
    Start-Authorize
}

function Start-Authorize {
    if ($script:authBlocked) { return }
    $random = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($random)
    $verifier = [Convert]::ToBase64String($random).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    $hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier))
    $challenge = [Convert]::ToBase64String($hash).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    Set-Status $false (T 'In Discord auf Autorisieren klicken' 'Click Authorize in Discord')
    $params = @{ client_id = [string]$script:settings.clientid; scopes = $scopes; code_challenge = $challenge; code_challenge_method = 'S256' }
    Send-Rpc 'AUTHORIZE' $params 'authorize' @{ verifier = $verifier } $null 120
    $script:dirty = $true
}

# ---------------------------------------------------------------- call state
function Get-Color([string]$id) {
    $colors = @('#3b2f63', '#5a2440', '#1f4a5c', '#2f5233', '#5c4a1f', '#5c2e1f', '#2b3a67', '#4a235a')
    $sum = 0
    foreach ($c in $id.ToCharArray()) { $sum += [int]$c }
    return $colors[$sum % $colors.Count]
}

function Get-Avatar([string]$id, [string]$hash) {
    $key = "$id/$hash"
    if ($script:avatars.ContainsKey($key)) { return $script:avatars[$key] }
    $data = ''
    try {
        if ($hash -match '^(a_)?[0-9a-f]{8,64}$' -and $id -match '^\d+$') { $url = "$cdnBase/avatars/$id/$hash.png?size=96" }
        else { $url = "$cdnBase/embed/avatars/$(([UInt64]$id -shr 22) % 6).png" }
        $client = New-Object System.Net.WebClient
        $bytes = $client.DownloadData($url)
        $client.Dispose()
        if ($bytes.Length -le 44000) { $data = 'data:image/png;base64,' + [Convert]::ToBase64String($bytes) }
    }
    catch { Log (T 'Avatar nicht geladen' 'Avatar not loaded') }
    $script:avatars[$key] = $data
    return $data
}

function Set-User($state) {
    $id = [string]$state.user.id
    if (-not $id) { return }
    $name = [string]$state.nick
    if (-not $name) { $name = [string]$state.user.global_name }
    if (-not $name) { $name = [string]$state.user.username }
    $v = $state.voice_state
    $speaking = $false
    if ($script:users.Contains($id)) { $speaking = $script:users[$id].speaking }
    $avatar = Get-Avatar $id ([string]$state.user.avatar)
    $isNew = -not $script:users.Contains($id)
    $script:users[$id] = @{
        name = $name; avatar = $avatar; speaking = $speaking
        mute = [bool]($v.mute -or $v.self_mute -or $v.suppress)
        deaf = [bool]($v.deaf -or $v.self_deaf)
    }
    if ($isNew -and $script:pageOpen -and $avatar) { Send @{ type = 'data'; page = 'call'; data = @{ avatar = @{ id = $id; src = $avatar } } } }
    $script:dirty = $true
}

function Set-ChannelEvents([string]$cmd, [string]$channel) {
    foreach ($evt in @('VOICE_STATE_CREATE', 'VOICE_STATE_UPDATE', 'VOICE_STATE_DELETE', 'SPEAKING_START', 'SPEAKING_STOP')) {
        Send-Rpc $cmd @{ channel_id = $channel } 'subscribe' @{ name = $evt } $evt
    }
}

function Clear-Call {
    $script:channelId = ''
    $script:channelName = ''
    $script:users = [ordered]@{}
    $script:video = $false
    $script:screen = $false
    $script:dirty = $true
}

function Set-Channel($channel) {
    $new = ''
    if ($channel) { $new = [string]$channel.id }
    if ($script:channelId -and $script:channelId -ne $new) { Set-ChannelEvents 'UNSUBSCRIBE' $script:channelId }
    if (-not $new) { Clear-Call; return }
    if ($script:channelId -ne $new) {
        $script:users = [ordered]@{}
        $script:channelId = $new
        Set-ChannelEvents 'SUBSCRIBE' $new
    }
    $script:channelName = [string]$channel.name
    if (-not $script:channelName) { $script:channelName = T 'Anruf' 'Call' }
    foreach ($state in @($channel.voice_states)) { if ($state) { Set-User $state } }
    $script:dirty = $true
}

function Set-Voice($voice) {
    if ($null -eq $voice) { return }
    if ($null -ne $voice.mute) { $script:mute = [bool]$voice.mute }
    if ($null -ne $voice.deaf) { $script:deaf = [bool]$voice.deaf }
    $script:dirty = $true
}

# ---------------------------------------------------------------- output to the panel
function Get-Active([string]$action) {
    switch ($action) {
        'mute' { return [bool]($script:mute -or $script:deaf) }
        'deafen' { return [bool]$script:deaf }
        'video' { return [bool]$script:video }
        'screen' { return [bool]$script:screen }
    }
    return $null
}

function Send-States {
    foreach ($button in @($script:buttons.Keys)) {
        $active = Get-Active $script:buttons[$button]
        if ($null -eq $active) { continue }
        if ($script:lastState.ContainsKey($button) -and $script:lastState[$button] -eq $active) { continue }
        $script:lastState[$button] = $active
        Send @{ type = 'state'; button = $button; active = $active; text = '' }
    }
}

function Send-Page {
    if (-not $script:pageOpen) { return }
    if (-not $script:authed) {
        if (-not (Test-ClientId)) { $hint = Get-ClientIdHint }
        elseif ($null -eq $script:pipe) { $hint = T 'Discord läuft nicht' 'Discord is not running' }
        else { $hint = T 'In Discord auf Autorisieren klicken' 'Click Authorize in Discord' }
        Send @{ type = 'data'; page = 'call'; data = @{ ok = $false; hint = $hint; lang = $env:DESKPANEL_LANG } }
        return
    }
    $list = New-Object System.Collections.ArrayList
    $ids = @($script:users.Keys)
    $limit = 12
    if ($ids.Count -gt $limit) { $limit = 11 }
    foreach ($id in $ids) {
        if ($list.Count -ge $limit) { break }
        $u = $script:users[$id]
        $null = $list.Add(@{ id = $id; name = $u.name; mute = $u.mute; deaf = $u.deaf; speaking = $u.speaking; color = (Get-Color $id) })
    }
    Send @{ type = 'data'; page = 'call'; data = @{
            ok = $true; lang = $env:DESKPANEL_LANG; inCall = [bool]$script:channelId; channel = $script:channelName
            users = @($list.ToArray()); more = ($ids.Count - $list.Count)
            mute = (Get-Active 'mute'); deaf = $script:deaf; video = $script:video; screen = $script:screen
        }
    }
}

function Send-Avatars {
    if (-not $script:pageOpen) { return }
    $count = 0
    foreach ($id in @($script:users.Keys)) {
        if ($count -ge 12) { break }
        $count++
        $src = $script:users[$id].avatar
        if ($src) { Send @{ type = 'data'; page = 'call'; data = @{ avatar = @{ id = $id; src = $src } } } }
    }
}

function Show-Discord {
    try {
        $process = @(Get-Process -Name 'Discord', 'DiscordPTB', 'DiscordCanary' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero })[0]
        if ($null -eq $process) { return }
        $handle = $process.MainWindowHandle
        if ([DeskPanel.Window]::IsIconic($handle)) { $null = [DeskPanel.Window]::ShowWindowAsync($handle, 9) }
        # Windows only lets a background process take the foreground right after a key event (Alt).
        [DeskPanel.Window]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
        [DeskPanel.Window]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
        $null = [DeskPanel.Window]::SetForegroundWindow($handle)
    }
    catch { Log (T 'Discord-Fenster nicht gefunden' 'Discord window not found') }
}

# ---------------------------------------------------------------- messages from Discord
function Receive-Event($m) {
    $d = $m.data
    switch ([string]$m.evt) {
        'READY' { Start-SignIn }
        'VOICE_CHANNEL_SELECT' {
            if ($d.channel_id) {
                $joined = -not $script:channelId
                Send-Rpc 'GET_SELECTED_VOICE_CHANNEL' @{} 'channel'
                if ($joined -and $script:settings.autoopen) { Send @{ type = 'show'; page = 'call' }; $script:openedByUs = $true }
            }
            else {
                Set-Channel $null
                if ($script:openedByUs) { Send @{ type = 'back' }; $script:openedByUs = $false }
            }
        }
        'VOICE_SETTINGS_UPDATE' { Set-Voice $d }
        'VOICE_STATE_CREATE' { if ($script:channelId) { Set-User $d } }
        'VOICE_STATE_UPDATE' { if ($script:channelId) { Set-User $d } }
        'VOICE_STATE_DELETE' {
            $id = [string]$d.user.id
            if ($script:users.Contains($id)) { $script:users.Remove($id); $script:dirty = $true }
        }
        'SPEAKING_START' {
            $id = [string]$d.user_id
            if ($script:users.Contains($id)) { $script:users[$id].speaking = $true; $script:dirty = $true }
        }
        'SPEAKING_STOP' {
            $id = [string]$d.user_id
            if ($script:users.Contains($id)) { $script:users[$id].speaking = $false; $script:dirty = $true }
        }
        'VIDEO_STATE_UPDATE' { $script:video = [bool]$d.active; $script:dirty = $true }
        'SCREENSHARE_STATE_UPDATE' { $script:screen = [bool]$d.active; $script:dirty = $true }
    }
}

function Receive-Response($m) {
    $nonce = [string]$m.nonce
    if (-not $script:waiting.ContainsKey($nonce)) { return }
    $entry = $script:waiting[$nonce]
    $script:waiting.Remove($nonce)
    $failed = $m.evt -eq 'ERROR'
    $d = $m.data

    if ($entry.action) {
        if ($failed) { Send @{ type = 'result'; id = $entry.action; ok = $false; error = "Discord: $($d.message)" } }
        else { Send @{ type = 'result'; id = $entry.action; ok = $true } }
    }

    switch ($entry.kind) {
        'authorize' {
            if ($failed) {
                $script:authBlocked = $true
                Set-Status $false (T 'Nicht autorisiert. Ein Discord-Knopf fragt erneut.' 'Not authorized. A Discord button asks again.')
                return
            }
            try {
                $token = Request-Token @{ client_id = [string]$script:settings.clientid; grant_type = 'authorization_code'; code = $d.code; code_verifier = $entry.verifier; redirect_uri = 'http://127.0.0.1' }
                Save-Token $token
                Send-Rpc 'AUTHENTICATE' @{ access_token = $token.access_token } 'auth' @{ first = $false }
            }
            catch {
                $script:authBlocked = $true
                Set-Status $false (T 'Anmeldung fehlgeschlagen: Public Client und Redirect prüfen' 'Sign-in failed: check Public Client and redirect')
            }
        }
        'auth' {
            if ($failed) {
                if ($entry.first) { Start-Refresh }
                else { Remove-Token; $script:authBlocked = $true; Set-Status $false "Discord: $($d.message)" }
                return
            }
            $script:authed = $true
            $script:meId = [string]$d.user.id
            Set-Status $true (T 'Mit Discord verbunden' 'Connected to Discord')
            foreach ($evt in @('VOICE_CHANNEL_SELECT', 'VOICE_SETTINGS_UPDATE', 'VIDEO_STATE_UPDATE', 'SCREENSHARE_STATE_UPDATE')) {
                Send-Rpc 'SUBSCRIBE' @{} 'subscribe' @{ name = $evt } $evt
            }
            Send-Rpc 'GET_VOICE_SETTINGS' @{} 'voice'
            Send-Rpc 'GET_SELECTED_VOICE_CHANNEL' @{} 'channel'
        }
        'voice' { if (-not $failed) { Set-Voice $d } }
        'channel' { if (-not $failed) { Set-Channel $d } }
        'subscribe' { if ($failed) { Log "$($entry.name): $($d.message)" } }
    }
}

function Receive-Frames {
    $handled = 0
    while ($null -ne $script:pipe -and $handled -lt 50) {
        if ($null -eq $script:readTask) { $script:readTask = $script:pipe.ReadAsync($script:header, 0, 8) }
        if (-not $script:readTask.IsCompleted) { return }
        $got = $script:readTask.Result
        $script:readTask = $null
        if ($got -le 0) { throw 'closed' }
        while ($got -lt 8) {
            $n = $script:pipe.Read($script:header, $got, 8 - $got)
            if ($n -le 0) { throw 'closed' }
            $got += $n
        }
        $op = [BitConverter]::ToInt32($script:header, 0)
        $length = [BitConverter]::ToInt32($script:header, 4)
        if ($length -lt 0 -or $length -gt 4194304) { throw 'bad frame' }
        $body = New-Object byte[] $length
        $done = 0
        while ($done -lt $length) {
            $n = $script:pipe.Read($body, $done, $length - $done)
            if ($n -le 0) { throw 'closed' }
            $done += $n
        }
        $handled++
        $message = ConvertFrom-Json ($utf8.GetString($body))
        if ($op -eq 2) { Disconnect-Discord "Discord: $($message.message)"; return }
        if ($op -eq 3) { Write-Frame 4 $message; continue }
        try {
            if ($message.cmd -eq 'DISPATCH') { Receive-Event $message }
            else { Receive-Response $message }
        }
        catch { Log (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") }
    }
}

# ---------------------------------------------------------------- buttons
function Test-Webhook($url) {
    return ($url -match '^https://((ptb|canary)\.)?discord(app)?\.com/api/webhooks/\d+/[A-Za-z0-9_-]+$')
}

function Send-Message($text) {
    $url = [string]$script:settings.webhook
    if (-not $url) { throw (T 'Keine Webhook-URL eingetragen' 'No webhook URL entered') }
    if (-not (Test-Webhook $url)) { throw (T 'Das ist keine Discord-Webhook-URL' 'That is not a Discord webhook URL') }
    if (-not $text) { throw (T 'Kein Nachrichtentext' 'No message text') }
    if ($text.Length -gt 2000) { $text = $text.Substring(0, 2000) }
    # No pings: a button must never notify a whole server by accident.
    $body = $utf8.GetBytes((ConvertTo-Json @{ content = $text; allowed_mentions = @{ parse = @() } } -Compress))
    try {
        $null = Invoke-WebRequest -Uri $url -Method Post -Body $body -ContentType 'application/json; charset=utf-8' -TimeoutSec 8 -UseBasicParsing -MaximumRedirection 0
    }
    catch {
        # The exception text may contain the secret URL: never pass it on.
        throw (T 'Discord hat die Nachricht nicht angenommen' 'Discord did not accept the message')
    }
}

function Invoke-Action($m) {
    if ($m.action -eq 'message') {
        Send-Message ([string]$m.params.text)
        Send @{ type = 'result'; id = $m.id; ok = $true }
        return
    }
    if (-not $script:authed) {
        if (-not (Test-ClientId)) { throw (Get-ClientIdHint) }
        if ($null -ne $script:pipe -and $script:authBlocked) { $script:authBlocked = $false; Start-Authorize }
        if ($null -eq $script:pipe) { throw (T 'Discord läuft nicht' 'Discord is not running') }
        throw (T 'In Discord auf Autorisieren klicken' 'Click Authorize in Discord')
    }
    $extra = @{ action = $m.id }
    if (@('video', 'screen', 'leave') -contains $m.action -and -not $script:channelId) { throw (T 'Du bist in keinem Call' 'You are not in a call') }
    switch ($m.action) {
        'mute' {
            # Like Discord itself: unmuting while deafened also ends deafen.
            if ($script:deaf) { Send-Rpc 'SET_VOICE_SETTINGS' @{ deaf = $false; mute = $false } 'set' $extra }
            else { Send-Rpc 'SET_VOICE_SETTINGS' @{ mute = (-not $script:mute) } 'set' $extra }
        }
        'deafen' { Send-Rpc 'SET_VOICE_SETTINGS' @{ deaf = (-not $script:deaf) } 'set' $extra }
        'video' { Send-Rpc 'TOGGLE_VIDEO' @{} 'set' $extra }
        'screen' {
            if (-not $script:screen) { Show-Discord }   # Discord opens its own picker on the PC
            Send-Rpc 'TOGGLE_SCREENSHARE' @{} 'set' $extra
        }
        'leave' { Send-Rpc 'SELECT_VOICE_CHANNEL' @{ channel_id = $null; force = $true } 'set' $extra }
        default { throw (T 'Unbekannte Aktion' 'Unknown action') }
    }
}

# ---------------------------------------------------------------- messages from the agent
function Receive-Agent($m) {
    switch ($m.type) {
        'init' {
            $script:settings = $m.settings
            Send @{ type = 'ready' }
            Connect-Discord
        }
        'buttons' {
            $script:buttons = @{}
            $script:lastState = @{}
            foreach ($b in @($m.buttons)) { if ($b) { $script:buttons[[string]$b.button] = [string]$b.action } }
            Send-States
        }
        'permissions' { $script:lastState = @{}; Send-States }
        'page' {
            if ($m.page -ne 'call') { return }
            $script:pageOpen = [bool]$m.open
            if ($script:pageOpen) {
                $script:resend = 3
                $script:nextResend = [DateTime]::MinValue
            }
        }
        'action' {
            try { Invoke-Action $m }
            catch { Send @{ type = 'result'; id = $m.id; ok = $false; error = $_.Exception.Message } }
        }
    }
}

# ---------------------------------------------------------------- main loop
$pending = $stdin.ReadLineAsync()
$lastSend = [DateTime]::MinValue
while ($true) {
    if ($pending.Wait(50)) {
        $line = $pending.Result
        if ($null -eq $line) { break }
        try { Receive-Agent (ConvertFrom-Json $line) }
        catch { Log (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") }
        $pending = $stdin.ReadLineAsync()
    }
    if ($null -eq $script:settings) { continue }
    $now = Get-Date
    if ($null -eq $script:pipe) {
        if ($now -ge $script:nextConnect) { Connect-Discord }
    }
    else {
        try { Receive-Frames }
        catch { Disconnect-Discord (T 'Verbindung zu Discord verloren' 'Lost connection to Discord') }
    }
    foreach ($nonce in @($script:waiting.Keys)) {
        $entry = $script:waiting[$nonce]
        if ($entry -and $now -gt $entry.until) {
            $script:waiting.Remove($nonce)
            if ($entry.action) { Send @{ type = 'result'; id = $entry.action; ok = $false; error = (T 'Discord antwortet nicht' 'Discord does not answer') } }
            if ($entry.kind -eq 'authorize') { $script:authBlocked = $true }
        }
    }
    # The page starts empty and may not listen yet: send everything a few times.
    if ($script:pageOpen -and $script:resend -gt 0 -and $now -ge $script:nextResend) {
        $script:resend--
        $script:nextResend = $now.AddSeconds(1)
        Send-Avatars
        $script:dirty = $true
    }
    # Speaking changes often: at most ten updates per second.
    if ($script:dirty -and ($now - $lastSend).TotalMilliseconds -ge 100) {
        $script:dirty = $false
        $lastSend = $now
        Send-States
        Send-Page
    }
}
if ($null -ne $script:pipe) { try { $script:pipe.Dispose() } catch { } }
