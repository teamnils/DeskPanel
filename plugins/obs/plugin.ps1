# OBS over WebSocket v5 on this PC. Protocol of the panel side: see PLUGINS.md.
$ErrorActionPreference = 'Stop'
$script:german = $env:DESKPANEL_LANG -eq 'de'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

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
$script:paused = $false
$script:special = @{}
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

# Source that a mute action refers to: the chosen one, or OBS's global mic / desktop audio.
function Get-MuteSource($action, $params) {
    switch ($action) {
        'mute' { return [string]$params.source }
        'mute_mic' { return [string]$script:special['mic'] }
        'mute_desktop' { return [string]$script:special['desktop'] }
    }
    return ''
}

function Is-MuteAction($action) { return ($action -eq 'mute' -or $action -eq 'mute_mic' -or $action -eq 'mute_desktop') }

function Send-States {
    foreach ($b in $script:buttons) {
        $active = $null; $label = ''
        if ($script:socket) {
            switch ($b.action) {
                { $_ -eq 'record' -or $_ -eq 'record_toggle' } { $active = $script:recording; if ($active) { $label = 'REC' } }
                'record_pause' { $active = ($script:recording -and $script:paused); if ($active) { $label = (T 'PAUSE' 'PAUSED') } }
                'stream' { $active = $script:streaming; if ($active) { $label = 'LIVE' } }
                { Is-MuteAction $_ } {
                    $source = Get-MuteSource $b.action $b.params
                    if ($script:muted.ContainsKey($source)) { $active = $script:muted[$source]; if ($active) { $label = (T 'STUMM' 'MUTED') } }
                }
                'scene' { $active = $false; if ([string]$b.params.scene -eq $script:scene) { $label = (T 'AKTIV' 'ACTIVE') } }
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
            if ([int]$script:socket.CloseStatus -eq 4009) { throw (T 'Passwort falsch' 'Wrong password') }
            throw (T 'OBS hat die Verbindung beendet' 'OBS closed the connection')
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
        'RecordStateChanged' {
            $script:recording = [bool]$d.eventData.outputActive
            $script:paused = ([string]$d.eventData.outputState -eq 'OBS_WEBSOCKET_OUTPUT_PAUSED')
        }
        'StreamStateChanged' { $script:streaming = [bool]$d.eventData.outputActive }
        'CurrentProgramSceneChanged' { $script:scene = [string]$d.eventData.sceneName }
        'InputMuteStateChanged' { $script:muted[[string]$d.eventData.inputName] = [bool]$d.eventData.inputMuted }
        default { return }
    }
    Send-States
}

# One request to OBS; events that arrive meanwhile are handled.
function Invoke-Obs($type, $data) {
    if (-not $script:socket) { throw (T 'OBS ist nicht verbunden' 'OBS is not connected') }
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
                if (-not $why) { $why = (T "Fehler $($m.d.requestStatus.code)" "Error $($m.d.requestStatus.code)") }
                throw "OBS: $why"
            }
            return $m.d.responseData
        }
    }
    throw (T 'OBS antwortet nicht' 'OBS does not respond')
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
        if (-not $open.Wait(2000)) { throw (T 'keine Antwort' 'no answer') }
    }
    catch {
        $socket.Dispose()
        $script:nextConnect = (Get-Date).AddSeconds(3)
        Set-Status $false (T 'OBS nicht erreichbar (läuft OBS, ist der WebSocket-Server an?)' 'OBS not reachable (is OBS running, is the WebSocket server on?)')
        return
    }
    $script:socket = $socket
    $script:receive = $null
    $script:text.SetLength(0)
    try {
        $hello = Receive-Socket 3000
        if (-not $hello -or $hello.op -ne 0) { throw (T 'unerwartete Antwort' 'unexpected answer') }
        $identify = @{ rpcVersion = 1; eventSubscriptions = (4 -bor 8 -bor 64) }   # scenes, inputs, outputs
        if ($hello.d.authentication) {
            if (-not $script:password) { throw (T 'OBS verlangt ein Passwort' 'OBS needs a password') }
            $secret = Get-Hash ($script:password + $hello.d.authentication.salt)
            $identify.authentication = Get-Hash ($secret + $hello.d.authentication.challenge)
        }
        Send-Socket @{ op = 1; d = $identify }
        $answer = Receive-Socket 3000
        if (-not $answer -or $answer.op -ne 2) { throw (T 'Anmeldung fehlgeschlagen' 'Login failed') }
        $recordStatus = Invoke-Obs 'GetRecordStatus'
        $script:recording = [bool]$recordStatus.outputActive
        $script:paused = [bool]$recordStatus.outputPaused
        $script:special = @{}
        try {
            $inputs = Invoke-Obs 'GetSpecialInputs'
            if ($inputs.mic1) { $script:special['mic'] = [string]$inputs.mic1 }
            if ($inputs.desktop1) { $script:special['desktop'] = [string]$inputs.desktop1 }
        } catch { }
        try { $script:streaming = [bool](Invoke-Obs 'GetStreamStatus').outputActive } catch { $script:streaming = $false }
        $script:scene = [string](Invoke-Obs 'GetSceneList').currentProgramSceneName
        foreach ($b in $script:buttons) { if (Is-MuteAction $b.action) { Read-Mute (Get-MuteSource $b.action $b.params) } }
        Set-Status $true (T 'Mit OBS verbunden' 'Connected to OBS')
        Send-States
    }
    catch { Disconnect "OBS: $($_.Exception.Message)" }
}

function Invoke-Action($m) {
    switch ($m.action) {
        { $_ -eq 'record' -or $_ -eq 'record_toggle' } { $null = Invoke-Obs 'ToggleRecord' }
        'record_pause' {
            if (-not $script:recording) { throw (T 'Keine Aufnahme aktiv' 'No recording running') }
            $null = Invoke-Obs 'ToggleRecordPause'
        }
        'stream' { $null = Invoke-Obs 'ToggleStream' }
        'scene' {
            if (-not $m.params.scene) { throw (T 'Keine Szene gewählt' 'No scene chosen') }
            $null = Invoke-Obs 'SetCurrentProgramScene' @{ sceneName = [string]$m.params.scene }
        }
        { Is-MuteAction $_ } {
            $source = Get-MuteSource $m.action $m.params
            if (-not $source) {
                if ($m.action -eq 'mute') { throw (T 'Keine Quelle gewählt' 'No source chosen') }
                throw (T 'In OBS ist dafür kein globales Audiogerät eingestellt' 'OBS has no global audio device set for this')
            }
            $script:muted[$source] = [bool](Invoke-Obs 'ToggleInputMute' @{ inputName = $source }).inputMuted
            Send-States
        }
        default { throw (T 'Unbekannte Aktion' 'Unknown action') }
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
            if ($script:socket) { foreach ($b in $script:buttons) { if (Is-MuteAction $b.action) { Read-Mute (Get-MuteSource $b.action $b.params) } } }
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
            catch { Send @{ type = 'log'; message = (T "Auswahl nicht lesbar: $($_.Exception.Message)" "Choice not readable: $($_.Exception.Message)") } }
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
        catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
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
        if ($_.Exception.InnerException) { $reason = (T 'Verbindung verloren' 'Connection lost') }
        Disconnect "OBS: $reason"
    }
}
