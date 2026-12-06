# Discord: mute/deafen by pressing the key combinations set up in Discord, messages through a webhook.
# Discord offers no state for this, so the buttons show none.
$ErrorActionPreference = 'Stop'
$script:german = $env:DESKPANEL_LANG -eq 'de'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }

# For the automated tests: log the keys instead of pressing them, and allow a local webhook.
$dryRun = $env:DESKPANEL_DRYRUN -eq '1'

Add-Type -Namespace DeskPanel -Name Keyboard -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, System.UIntPtr extra);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint type);
'@

$script:settings = $null

function ConvertTo-KeyCodes($combo) {
    $names = @{ ctrl = 0x11; strg = 0x11; alt = 0x12; shift = 0x10; win = 0x5B; space = 0x20; insert = 0x2D; delete = 0x2E
        home = 0x24; end = 0x23; pageup = 0x21; pagedown = 0x22; pause = 0x13 }
    # Discord names these keys after the US layout, whatever is printed on yours: match the position
    # (scan code). "`" is the key left of 1 (^ on a German keyboard).
    $positions = @{ '`' = 0x29; '^' = 0x29; '-' = 0x0C; '=' = 0x0D; '[' = 0x1A; ']' = 0x1B; '\' = 0x2B; ';' = 0x27
        "'" = 0x28; ',' = 0x33; '.' = 0x34; '/' = 0x35 }
    $codes = @()
    foreach ($part in ([string]$combo).ToLower().Split('+')) {
        $key = $part.Trim()
        # A negative number stands for a scan code: Windows then treats it like the physical key.
        if ($positions.ContainsKey($key)) { $codes += -$positions[$key] }
        elseif ($names.ContainsKey($key)) { $codes += $names[$key] }
        elseif ($key -match '^[a-z0-9]$') { $codes += [int][char]$key.ToUpper() }
        elseif ($key -match '^f([1-9]|1[0-9]|2[0-4])$') { $codes += 0x6F + [int]$Matches[1] }
        else { throw (T "Unbekannte Taste '$part' in '$combo'" "Unknown key '$part' in '$combo'") }
    }
    return , $codes
}

function Send-Keys($combo) {
    $codes = ConvertTo-KeyCodes $combo
    if ($dryRun) { Send @{ type = 'log'; message = "keys $($codes -join ',')" }; return }
    try {
        foreach ($code in $codes) { Send-Key $code 0 }
        Start-Sleep -Milliseconds 60   # Discord polls; a press that is too short is missed
    }
    finally {
        [array]::Reverse($codes)
        foreach ($code in $codes) { Send-Key $code 2 }
    }
}

function Send-Key($code, $flags) {
    if ($code -lt 0) { [DeskPanel.Keyboard]::keybd_event(0, -$code, $flags -bor 8, [UIntPtr]::Zero) }   # by scan code
    else { [DeskPanel.Keyboard]::keybd_event($code, [DeskPanel.Keyboard]::MapVirtualKey($code, 0), $flags, [UIntPtr]::Zero) }
}

function Test-Webhook($url) {
    if ($url -match '^https://((ptb|canary)\.)?discord(app)?\.com/api/webhooks/\d+/[A-Za-z0-9_-]+$') { return $true }
    return ($dryRun -and $url.StartsWith('http://127.0.0.1:'))
}

function Send-Message($text) {
    $url = [string]$script:settings.webhook
    if (-not $url) { throw (T 'Keine Webhook-URL eingetragen' 'No webhook URL entered') }
    if (-not (Test-Webhook $url)) { throw (T 'Das ist keine Discord-Webhook-URL' 'That is not a Discord webhook URL') }
    if (-not $text) { throw (T 'Kein Nachrichtentext (Nachrichten gehen nur über einen Button)' 'No message text (messages only work through a button)') }
    if ($text.Length -gt 2000) { $text = $text.Substring(0, 2000) }
    # No pings: a button must never notify a whole server by accident.
    $body = $utf8.GetBytes((ConvertTo-Json @{ content = $text; allowed_mentions = @{ parse = @() } } -Compress))
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try {
        $null = Invoke-WebRequest -Uri $url -Method Post -Body $body -ContentType 'application/json; charset=utf-8' -TimeoutSec 8 -UseBasicParsing -MaximumRedirection 0
    }
    catch {
        # The exception text may contain the secret URL: report the status only.
        $status = 0
        if ($_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode }
        if ($status) { throw (T "Discord lehnt ab (HTTP $status)" "Discord refused (HTTP $status)") }
        throw (T 'Discord nicht erreichbar' 'Discord not reachable')
    }
}

function Invoke-Message($m) {
    switch ($m.type) {
        'init' {
            $script:settings = $m.settings
            Send @{ type = 'ready' }
            $problem = ''
            try { $null = ConvertTo-KeyCodes $m.settings.muteKeys; $null = ConvertTo-KeyCodes $m.settings.deafenKeys }
            catch { $problem = $_.Exception.Message }
            if ($problem) { Send @{ type = 'status'; ok = $false; message = $problem } }
            else { Send @{ type = 'status'; ok = $true; message = (T 'Bereit (Tasten in Discord gleich einstellen)' 'Ready (set the same keys in Discord)') } }
        }
        'action' {
            try {
                switch ($m.action) {
                    'mute' { Send-Keys $script:settings.muteKeys }
                    'deafen' { Send-Keys $script:settings.deafenKeys }
                    'message' { Send-Message ([string]$m.params.text) }
                    default { throw (T 'Unbekannte Aktion' 'Unknown action') }
                }
                Send @{ type = 'result'; id = $m.id; ok = $true }
            }
            catch { Send @{ type = 'result'; id = $m.id; ok = $false; error = $_.Exception.Message } }
        }
    }
}

$pending = $stdin.ReadLineAsync()
while ($true) {
    if ($pending.Wait(500)) {
        $line = $pending.Result
        if ($null -eq $line) { break }
        try { Invoke-Message (ConvertFrom-Json $line) }
        catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
        $pending = $stdin.ReadLineAsync()
    }
}
