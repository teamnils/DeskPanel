# Example plugin: one setting, one action with a live state, one page with live data.
# Protocol: one JSON object per line on stdin and stdout. See PLUGINS.md.
# Save .ps1 files as UTF-8 WITH BOM, or Windows PowerShell 5.1 garbles non-ASCII text.
$ErrorActionPreference = 'Stop'
$script:german = $env:DESKPANEL_LANG -eq 'de'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true

function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }

$script:name = 'Welt'
$script:count = 0
$script:last = ''
$script:on = $false
$script:buttons = @()   # the buttons that use one of our actions
$script:open = @{}      # which of our page and widgets is on a screen right now
$script:battery = ''    # from the "battery" event
$script:may = @()       # the permissions ticked in the editor

function Send-Page {
    # Pages and widgets are addressed by their id from plugin.json.
    foreach ($view in @($script:open.Keys)) {
        Send @{ type = 'data'; page = $view; data = @{
                name = $script:name; count = $script:count; last = $script:last; time = (Get-Date -Format 'HH:mm:ss'); lang = $env:DESKPANEL_LANG } }
    }
}

function Send-States {
    $text = ''
    if ($script:on) { $text = (T 'AN' 'ON') }
    foreach ($b in $script:buttons) {
        if ($b.action -eq 'gruss') { Send @{ type = 'state'; button = $b.button; active = $script:on; text = $text } }
    }
}

# Needs "statusbar" and "buttons"; without them the agent answers "denied", so ask only when allowed.
function Send-Looks {
    if ($script:may -contains 'statusbar') {
        $text = "$($script:count)x"
        if ($script:battery) { $text += " | $($script:battery)" }
        Send @{ type = 'slot'; icon = 'hand'; text = $text }
    }
    if ($script:may -contains 'buttons') {
        foreach ($b in $script:buttons) {
            if ($b.action -ne 'gruss') { continue }
            if ($script:on) { Send @{ type = 'look'; button = $b.button; icon = 'check'; color = '#3ddc97' } }
            else { Send @{ type = 'look'; button = $b.button } }   # nothing set: back to normal
        }
    }
}

function Invoke-Message($m) {
    switch ($m.type) {
        'init' {
            if ($m.settings.name) { $script:name = [string]$m.settings.name }
            Send @{ type = 'ready' }
            # Shown in the editor, e.g. "connected" or what is missing.
            Send @{ type = 'status'; ok = $true; message = (T "Bereit, Hallo $($script:name)" "Ready, hello $($script:name)") }
        }
        'buttons' {
            $script:buttons = @($m.buttons | Where-Object { $_ })
            Send-States
            Send-Looks
        }
        'permissions' {
            $script:may = @($m.allow)
            Send-Looks
        }
        'event' {
            # Needs "events".
            if ($m.event -eq 'battery') { $script:battery = "$($m.level) %"; Send-Looks }
            if ($m.event -eq 'page') { Send @{ type = 'log'; message = (T "Seite: $($m.name)" "Page: $($m.name)") } }
        }
        'denied' { Send @{ type = 'log'; message = (T "abgelehnt: $($m.command) ($($m.reason))" "denied: $($m.command) ($($m.reason))") } }
        'action' {
            if ($m.action -eq 'seite') {
                # Needs "pages". Works with macropad page ids or names, and our own pages.
                if ($script:may -contains 'pages') {
                    Send @{ type = 'show'; page = 'plugin:beispiel:main' }
                    Send @{ type = 'result'; id = $m.id; ok = $true }
                }
                else { Send @{ type = 'result'; id = $m.id; ok = $false; error = 'Berechtigung Seiten wechseln fehlt' } }
                return
            }
            if ($m.action -ne 'gruss') {
                Send @{ type = 'result'; id = $m.id; ok = $false; error = (T 'Unbekannte Aktion' 'Unknown action') }
                return
            }
            $word = 'Hallo'
            if ($m.params.text) { $word = [string]$m.params.text }
            $script:count++
            $script:on = -not $script:on
            $script:last = "$word, $($script:name)!"
            Send @{ type = 'log'; message = (T "Gruß Nummer $($script:count)" "Greeting number $($script:count)") }
            Send @{ type = 'result'; id = $m.id; ok = $true }
            Send-States
            Send-Page
            Send-Looks
            if ($script:may -contains 'toast') { Send @{ type = 'toast'; text = $script:last } }
            if ($script:may -contains 'vibrate') { Send @{ type = 'vibrate'; ms = 60 } }
        }
        'page' {
            if ($m.open) { $script:open[[string]$m.page] = $true }
            else { $script:open.Remove([string]$m.page) }
            Send-Page
        }
    }
}

# Read without blocking, so that the plugin can also push data by itself.
$pending = $stdin.ReadLineAsync()
$nextTick = Get-Date
while ($true) {
    if ($pending.Wait(200)) {
        $line = $pending.Result
        if ($null -eq $line) { break }   # the agent closed the connection: exit
        try { Invoke-Message (ConvertFrom-Json $line) }
        catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
        $pending = $stdin.ReadLineAsync()
    }
    if ((Get-Date) -ge $nextTick) {
        $nextTick = (Get-Date).AddSeconds(1)
        Send-Page
    }
}
