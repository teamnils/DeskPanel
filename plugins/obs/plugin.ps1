# OBS over WebSocket v5 on this PC. Protocol of the panel side: see PLUGINS.md.
$ErrorActionPreference = 'Stop'

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }

$script:password = ''
$script:port = 4455
$script:buttons = @()
$script:socket = $null
$script:receive = $null
$script:buffer = New-Object byte[] 65536
$script:text = New-Object System.IO.MemoryStream
$script:requestId = 0
$script:recording = $false
$script:streaming = $false
$script:scene = ''
$script:muted = @{}
$script:status = ''
$script:nextConnect = Get-Date

function Set-Status($ok, $message) {
    if ($script:status -eq $message) { return }
    $script:status = $message
    Send @{ type = 'status'; ok = $ok; message = $message }
}

function Send-States {
    foreach ($b in $script:buttons) {
        $active = $null; $label = ''
        if ($script:socket) {
            switch ($b.action) {
                'record' { $active = $script:recording; if ($active) { $label = 'REC' } }
                'stream' { $active = $script:streaming; if ($active) { $label = 'LIVE' } }
                'mute' {
                    $source = [string]$b.params.source
                    if ($script:muted.ContainsKey($source)) { $active = $script:muted[$source]; if ($active) { $label = 'STUMM' } }
                }
                'scene' { $active = $false; if ([string]$b.params.scene -eq $script:scene) { $label = 'AKTIV' } }
            }
        }
        Send @{ type = 'state'; button = $b.button; active = $active; text = $label }
    }
}

function Disconnect($reason) {
    if ($script:socket) { $script:socket.Dispose() }
    $script:socket = $null
    $script:receive = $null
    $script:muted = @{}
    $script:nextConnect = (Get-Date).AddSeconds(3)
    Set-Status $false $reason
    Send-States
}

function Send-Socket($message) {
    $bytes = $utf8.GetBytes((ConvertTo-Json $message -Compress -Depth 8))
    $segment = New-Object System.ArraySegment[byte] -ArgumentList @(, $bytes)
    $null = $script:socket.SendAsync($segment, 'Text', $true, [Threading.CancellationToken]::None).Wait(3000)
}

# The next complete message from OBS, or $null if none arrives within the time.
function Receive-Socket($milliseconds) {
    while ($true) {
        if (-not $script:receive) {
            $segment = New-Object System.ArraySegment[byte] -ArgumentList @(, $script:buffer)
            $script:receive = $script:socket.ReceiveAsync($segment, [Threading.CancellationToken]::None)
        }
        if (-not $script:receive.Wait($milliseconds)) { return $null }
        $result = $script:receive.Result
        $script:receive = $null
        if ($result.MessageType -eq 'Close') {
            if ([int]$script:socket.CloseStatus -eq 4009) { throw 'Passwort falsch' }
            throw 'OBS hat die Verbindung beendet'
        }
        $script:text.Write($script:buffer, 0, $result.Count)
        if ($result.EndOfMessage) {
            $json = $utf8.GetString($script:text.ToArray())
            $script:text.SetLength(0)
            return ConvertFrom-Json $json
        }
    }
}

function Handle-Event($d) {
    switch ($d.eventType) {
        'RecordStateChanged' { $script:recording = [bool]$d.eventData.outputActive }
        'StreamStateChanged' { $script:streaming = [bool]$d.eventData.outputActive }
        'CurrentProgramSceneChanged' { $script:scene = [string]$d.eventData.sceneName }
        'InputMuteStateChanged' { $script:muted[[string]$d.eventData.inputName] = [bool]$d.eventData.inputMuted }
        default { return }
    }
    Send-States
}

# One request to OBS; events that arrive meanwhile are handled.
function Invoke-Obs($type, $data) {
    if (-not $script:socket) { throw 'OBS ist nicht verbunden' }
    $script:requestId++
    $id = "r$($script:requestId)"
    $request = @{ requestType = $type; requestId = $id }
    if ($data) { $request.requestData = $data }
    Send-Socket @{ op = 6; d = $request }
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline) {
        $m = Receive-Socket 500
        if (-not $m) { continue }
        if ($m.op -eq 5) { Handle-Event $m.d; continue }
        if ($m.op -eq 7 -and $m.d.requestId -eq $id) {
            if (-not $m.d.requestStatus.result) {
                $why = $m.d.requestStatus.comment
                if (-not $why) { $why = "Fehler $($m.d.requestStatus.code)" }
                throw "OBS: $why"
            }
            return $m.d.responseData
        }
    }
    throw 'OBS antwortet nicht'
}

function Get-Hash($value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    return [Convert]::ToBase64String($sha.ComputeHash($utf8.GetBytes($value)))
}

function Read-Mute($source) {
    if (-not $source) { return }
    try { $script:muted[$source] = [bool](Invoke-Obs 'GetInputMute' @{ inputName = $source }).inputMuted }
    catch { $script:muted.Remove($source) }
}

function Connect-Obs {
    $socket = New-Object System.Net.WebSockets.ClientWebSocket
    try {
        $socket.Options.AddSubProtocol('obswebsocket.json')
        $open = $socket.ConnectAsync([Uri]"ws://127.0.0.1:$($script:port)", [Threading.CancellationToken]::None)
        if (-not $open.Wait(2000)) { throw 'keine Antwort' }
    }
    catch {
        $socket.Dispose()
        $script:nextConnect = (Get-Date).AddSeconds(3)
        Set-Status $false 'OBS nicht erreichbar (läuft OBS, ist der WebSocket-Server an?)'
        return
    }
    $script:socket = $socket
    $script:receive = $null
    $script:text.SetLength(0)
    try {
        $hello = Receive-Socket 3000
        if (-not $hello -or $hello.op -ne 0) { throw 'unerwartete Antwort' }
        $identify = @{ rpcVersion = 1; eventSubscriptions = (4 -bor 8 -bor 64) }   # scenes, inputs, outputs
        if ($hello.d.authentication) {
            if (-not $script:password) { throw 'OBS verlangt ein Passwort' }
            $secret = Get-Hash ($script:password + $hello.d.authentication.salt)
            $identify.authentication = Get-Hash ($secret + $hello.d.authentication.challenge)
        }
        Send-Socket @{ op = 1; d = $identify }
        $answer = Receive-Socket 3000
        if (-not $answer -or $answer.op -ne 2) { throw 'Anmeldung fehlgeschlagen' }
        $script:recording = [bool](Invoke-Obs 'GetRecordStatus').outputActive
        try { $script:streaming = [bool](Invoke-Obs 'GetStreamStatus').outputActive } catch { $script:streaming = $false }
        $script:scene = [string](Invoke-Obs 'GetSceneList').currentProgramSceneName
        foreach ($b in $script:buttons) { if ($b.action -eq 'mute') { Read-Mute ([string]$b.params.source) } }
        Set-Status $true 'Mit OBS verbunden'
        Send-States
    }
    catch { Disconnect "OBS: $($_.Exception.Message)" }
}

function Invoke-Action($m) {
    switch ($m.action) {
        'record' { $null = Invoke-Obs 'ToggleRecord' }
        'stream' { $null = Invoke-Obs 'ToggleStream' }
        'scene' {
            if (-not $m.params.scene) { throw 'Keine Szene gewählt' }
            $null = Invoke-Obs 'SetCurrentProgramScene' @{ sceneName = [string]$m.params.scene }
        }
        'mute' {
            if (-not $m.params.source) { throw 'Keine Quelle gewählt' }
            $source = [string]$m.params.source
            $script:muted[$source] = [bool](Invoke-Obs 'ToggleInputMute' @{ inputName = $source }).inputMuted
            Send-States
        }
        default { throw 'Unbekannte Aktion' }
    }
}

function Invoke-Message($m) {
    switch ($m.type) {
        'init' {
            $script:password = [string]$m.settings.password
            if ($m.settings.port) { $script:port = [int]$m.settings.port }
            Send @{ type = 'ready' }
        }
        'buttons' {
            $script:buttons = @($m.buttons | Where-Object { $_ })
            if ($script:socket) { foreach ($b in $script:buttons) { if ($b.action -eq 'mute') { Read-Mute ([string]$b.params.source) } } }
            Send-States
        }
        'action' {
            try { Invoke-Action $m; Send @{ type = 'result'; id = $m.id; ok = $true } }
            catch { Send @{ type = 'result'; id = $m.id; ok = $false; error = $_.Exception.Message } }
        }
        'options' {
            $options = @()
            try {
                if ($m.field -eq 'scene') {
                    # OBS lists scenes bottom up.
                    $scenes = @((Invoke-Obs 'GetSceneList').scenes)
                    [array]::Reverse($scenes)
                    $options = @($scenes | ForEach-Object { @{ value = $_.sceneName; label = $_.sceneName } })
                }
                if ($m.field -eq 'source') {
                    $options = @((Invoke-Obs 'GetInputList').inputs | ForEach-Object { @{ value = $_.inputName; label = $_.inputName } })
                }
            }
            catch { Send @{ type = 'log'; message = "Auswahl nicht lesbar: $($_.Exception.Message)" } }
            Send @{ type = 'options'; id = $m.id; options = @($options) }
        }
    }
}

$pending = $stdin.ReadLineAsync()
$ready = $false
while ($true) {
    if ($pending.Wait(100)) {
        $line = $pending.Result
        if ($null -eq $line) { break }
        try {
            $message = ConvertFrom-Json $line
            Invoke-Message $message
            if ($message.type -eq 'init') { $ready = $true }
        }
        catch { Send @{ type = 'log'; message = "Fehler: $($_.Exception.Message)" } }
        $pending = $stdin.ReadLineAsync()
        continue
    }
    if (-not $ready) { continue }
    try {
        if ($script:socket) {
            $m = Receive-Socket 50
            while ($m) {
                if ($m.op -eq 5) { Handle-Event $m.d }
                $m = Receive-Socket 0
            }
        }
        elseif ((Get-Date) -ge $script:nextConnect) { Connect-Obs }
    }
    catch {
        $reason = $_.Exception.Message
        if ($_.Exception.InnerException) { $reason = 'Verbindung verloren' }
        Disconnect "OBS: $reason"
    }
}
