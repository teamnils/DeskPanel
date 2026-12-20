# DeskPanel plugin "spotify": player page + widget via Windows media controls (SMTC) + shortcut row.
# Save as UTF-8 WITH BOM. Runs without admin rights. No network access.
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }
$script:german = $env:DESKPANEL_LANG -eq 'de'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

# ---------------------------------------------------------------- keyboard helper
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DpKeys {
    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    static bool Ext(byte vk) { return (vk >= 0x21 && vk <= 0x2E) || vk == 0x5B || (vk >= 0xA6 && vk <= 0xB7); }
    public static void Combo(byte[] keys) {
        foreach (byte k in keys) keybd_event(k, 0, Ext(k) ? 1u : 0u, UIntPtr.Zero);
        for (int i = keys.Length - 1; i >= 0; i--) keybd_event(keys[i], 0, (Ext(keys[i]) ? 1u : 0u) | 2u, UIntPtr.Zero);
    }
}
'@
Add-Type -AssemblyName System.Drawing

$keyNames = @{
    'strg' = 0x11; 'ctrl' = 0x11; 'control' = 0x11
    'shift' = 0x10; 'umschalt' = 0x10
    'alt' = 0x12; 'win' = 0x5B; 'windows' = 0x5B
    'space' = 0x20; 'leertaste' = 0x20; 'enter' = 0x0D; 'esc' = 0x1B; 'tab' = 0x09
    'entf' = 0x2E; 'del' = 0x2E; 'einfg' = 0x2D; 'ins' = 0x2D; 'pos1' = 0x24; 'home' = 0x24; 'ende' = 0x23; 'end' = 0x23
    'bildauf' = 0x21; 'pgup' = 0x21; 'bildab' = 0x22; 'pgdn' = 0x22; 'druck' = 0x2C; 'prtsc' = 0x2C
    'links' = 0x25; 'left' = 0x25; 'hoch' = 0x26; 'up' = 0x26; 'rechts' = 0x27; 'right' = 0x27; 'runter' = 0x28; 'down' = 0x28
    'lauter' = 0xAF; 'volup' = 0xAF; 'leiser' = 0xAE; 'voldown' = 0xAE; 'stumm' = 0xAD; 'mute' = 0xAD
    'play' = 0xB3; 'weiter' = 0xB0; 'next' = 0xB0; 'zurueck' = 0xB1; 'prev' = 0xB1
}

# Returns byte[] (empty = not set) or $null (invalid). Leading comma keeps arrays intact.
function Parse-Combo([string]$text) {
    $list = New-Object System.Collections.Generic.List[byte]
    if ([string]::IsNullOrWhiteSpace($text)) { return ,([byte[]]@()) }
    foreach ($raw in $text.Split('+')) {
        $t = $raw.Trim().ToLower()
        if ($t -eq '') { return $null }
        if ($keyNames.ContainsKey($t)) { $list.Add([byte]$keyNames[$t]); continue }
        if ($t -match '^[a-z0-9]$') { $list.Add([byte][char]$t.ToUpper()); continue }
        if ($t -match '^f([1-9]|1[0-9]|2[0-4])$') { $list.Add([byte](0x6F + [int]$Matches[1])); continue }
        return $null
    }
    if ($list.Count -gt 5) { return $null }
    return ,($list.ToArray())
}

# ---------------------------------------------------------------- WinRT media controls
$script:winrtError = ''
$script:asTaskGeneric = $null
$script:mgr = $null
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $script:asTaskGeneric = @([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
        })[0]
    $null = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.IInputStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $script:asStreamForRead = [System.IO.WindowsRuntimeStreamExtensions].GetMethod('AsStreamForRead', [Type[]]@([Windows.Storage.Streams.IInputStream]))
}
catch { $script:winrtError = $_.Exception.Message }
try { $null = [Windows.Media.MediaPlaybackAutoRepeatMode, Windows.Media, ContentType = WindowsRuntime] } catch { }

function Await($op, [Type]$resultType, [int]$timeoutMs) {
    $task = $script:asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($op))
    if (-not $task.Wait($timeoutMs)) { return $null }
    return $task.Result
}

function Get-Session {
    if ($script:winrtError) { return $null }
    if ($null -eq $script:mgr) {
        $script:mgr = Await ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]::RequestAsync()) `
        ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]) 3000
        if ($null -eq $script:mgr) { return $null }
    }
    if ($script:source -eq 'any') { return $script:mgr.GetCurrentSession() }
    foreach ($s in $script:mgr.GetSessions()) {
        if ([string]$s.SourceAppUserModelId -like '*spotify*') { return $s }
    }
    return $null
}

$script:coverNote = ''

# Returns a data: URL (200x200 JPEG) or '' (reason in $script:coverNote).
function Get-Cover($props) {
    $script:coverNote = ''
    if ($null -eq $props -or $null -eq $props.Thumbnail) { $script:coverNote = (T 'kein Thumbnail (noch nicht bereit)' 'no thumbnail (not ready yet)'); return '' }
    $ras = $null; $src = $null; $buf = $null; $img = $null; $bmp = $null; $g = $null; $out = $null
    try {
        $ras = Await ($props.Thumbnail.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType]) 3000
        if ($null -eq $ras) { $script:coverNote = (T 'Thumbnail-Stream Zeitüberschreitung' 'thumbnail stream timed out'); return '' }
        if ($ras.Size -eq 0) { $script:coverNote = (T 'Thumbnail-Stream leer' 'thumbnail stream is empty'); return '' }
        $src = $script:asStreamForRead.Invoke($null, @($ras))
        $buf = New-Object System.IO.MemoryStream
        $src.CopyTo($buf)
        if ($buf.Length -eq 0) { $script:coverNote = (T 'Thumbnail leer gelesen' 'thumbnail read as empty'); return '' }
        $buf.Position = 0
        $img = [System.Drawing.Image]::FromStream($buf)
        $side = [int][Math]::Min($img.Width, $img.Height)
        $sx = [int](($img.Width - $side) / 2)
        $sy = [int](($img.Height - $side) / 2)
        $bmp = New-Object System.Drawing.Bitmap(200, 200)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $dest = New-Object System.Drawing.Rectangle(0, 0, 200, 200)
        $g.DrawImage($img, $dest, [int]$sx, [int]$sy, [int]$side, [int]$side, [System.Drawing.GraphicsUnit]::Pixel)
        $out = New-Object System.IO.MemoryStream
        $codec = @([System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' })[0]
        if ($null -ne $codec) {
            $ep = New-Object System.Drawing.Imaging.EncoderParameters(1)
            $ep.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]80)
            $bmp.Save($out, $codec, $ep)
            $mime = 'image/jpeg'
        }
        else {
            $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
            $mime = 'image/png'
        }
        $bytes = $out.ToArray()
        if ($bytes.Length -gt 40000) { $script:coverNote = (T 'Cover zu groß' 'cover too large'); return '' }
        return "data:$mime;base64," + [Convert]::ToBase64String($bytes)
    }
    catch { $script:coverNote = (T 'Fehler: ' 'Error: ') + $_.Exception.Message; return '' }
    finally {
        foreach ($d in @($g, $bmp, $img, $buf, $src, $out)) { if ($null -ne $d) { try { $d.Dispose() } catch { } } }
        if ($null -ne $ras) { try { $ras.Dispose() } catch { } }
    }
}

# ---------------------------------------------------------------- player state
$script:source = 'spotify'
$script:combos = @{}
$script:labels = @{}
$script:trackKey = ''
$script:cover = ''
$script:coverTries = 0
$script:open = @{}         # page/widget id on screen -> what it was sent last
$script:buttons = @{}      # button id -> action id
$script:lastState = @{}    # button id -> last text sent
$script:lastStatus = ''
$script:autoOpen = $true
$script:allow = @()       # permissions granted in the editor
$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
$script:wasPlaying = $null # null until the first reading, so a restart does not open the page

function Read-Player {
    $st = @{ ok = $false; hint = ''; title = ''; artist = ''; album = ''; playing = $false
        pos = 0; dur = 0; shuffle = $false; repeat = 'none' }
    if ($script:winrtError) { $st.hint = (T 'Windows-Mediensteuerung nicht verfügbar' 'Windows media controls not available'); return $st }
    try {
        $s = Get-Session
        if ($null -eq $s) {
            if ($script:source -eq 'any') { $st.hint = (T 'Keine Medien-App aktiv' 'No media app active') } else { $st.hint = (T 'Spotify läuft nicht' 'Spotify is not running') }
            $script:trackKey = ''; $script:cover = ''
            return $st
        }
        $info = $s.GetPlaybackInfo()
        $tl = $s.GetTimelineProperties()
        $props = Await ($s.TryGetMediaPropertiesAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties]) 1500
        $st.ok = $true
        if ($null -ne $props) {
            $st.title = [string]$props.Title
            $st.artist = [string]$props.Artist
            $st.album = [string]$props.AlbumTitle
        }
        $st.playing = ([string]$info.PlaybackStatus -eq 'Playing')
        $st.shuffle = ($info.IsShuffleActive -eq $true)
        if ($null -ne $info.AutoRepeatMode) { $st.repeat = ([string]$info.AutoRepeatMode).ToLower() }

        $dur = ($tl.EndTime - $tl.StartTime).TotalSeconds
        $pos = $tl.Position.TotalSeconds
        if ($st.playing) {
            $age = ([DateTimeOffset]::Now - $tl.LastUpdatedTime).TotalSeconds
            if ($age -gt 0 -and $age -lt 86400) { $pos += $age }
        }
        if ($dur -lt 0) { $dur = 0 }
        if ($pos -lt 0) { $pos = 0 }
        if ($dur -gt 0 -and $pos -gt $dur) { $pos = $dur }
        $st.dur = [Math]::Round($dur, 1)
        $st.pos = [Math]::Round($pos, 1)

        $key = $st.title + '|' + $st.artist + '|' + $st.album
        if ($key -ne $script:trackKey) {
            $script:trackKey = $key; $script:cover = ''; $script:coverTries = 0
        }
        if ($script:cover -eq '' -and $script:coverTries -lt 20 -and $null -ne $props) {
            $script:coverTries++
            $script:cover = Get-Cover $props
            if ($script:cover -ne '') { Send @{ type = 'log'; message = (T 'Cover geladen' 'cover loaded') } }
            elseif ($script:coverTries -eq 3 -or $script:coverTries -eq 20) {
                Send @{ type = 'log'; message = (T "Kein Cover (Versuch $($script:coverTries)): $($script:coverNote)" "No cover (try $($script:coverTries)): $($script:coverNote)") }
            }
        }
    }
    catch {
        $st.ok = $false
        $st.hint = (T 'Keine Verbindung zur Mediensteuerung' 'No connection to the media controls')
        Send @{ type = 'log'; message = (T "Lesefehler: $($_.Exception.Message)" "Read error: $($_.Exception.Message)") }
    }
    return $st
}

function Send-Status($ok, $text) {
    $k = "$ok|$text"
    if ($k -ne $script:lastStatus) {
        $script:lastStatus = $k
        Send @{ type = 'status'; ok = $ok; message = $text }
    }
}

function Update-All {
    $st = Read-Player

    # Auto-open: playback went from stopped/paused to playing, nothing of ours is on screen.
    if ($st.ok) {
        if ($script:autoOpen -and $script:wasPlaying -eq $false -and $st.playing -and
            ($script:allow -contains 'pages') -and $script:open.Count -eq 0) {
            Send @{ type = 'show'; page = 'player' }
        }
        $script:wasPlaying = $st.playing
    }
    else { $script:wasPlaying = $false }
    if ($script:winrtError) { Send-Status $false (T 'Windows-Mediensteuerung nicht verfügbar' 'Windows media controls not available') }
    elseif ($script:comboError) { Send-Status $false $script:comboError }
    elseif ($st.ok) { Send-Status $true (T 'Verbunden' 'Connected') }
    else { Send-Status $false $st.hint }   # nothing to control: the setup test must not say "connected"

    foreach ($b in @($script:buttons.Keys)) {
        $a = $script:buttons[$b]
        $text = $null
        if ($a -eq 'playpause') {
            if (-not $st.ok) { $text = (T 'Aus' 'Off') } elseif ($st.playing) { $text = (T 'Läuft' 'Playing') } else { $text = (T 'Pausiert' 'Paused') }
        }
        elseif ($a -eq 'shuffle') {
            if ($st.shuffle) { $text = (T 'Zufall an' 'Shuffle on') } else { $text = (T 'Zufall aus' 'Shuffle off') }
        }
        elseif ($a -eq 'repeat') {
            if ($st.repeat -eq 'list') { $text = (T 'Wdh. Liste' 'Repeat all') } elseif ($st.repeat -eq 'track') { $text = (T 'Wdh. Titel' 'Repeat one') } else { $text = (T 'Wdh. aus' 'Repeat off') }
        }
        if ($null -ne $text -and $script:lastState[$b] -ne $text) {
            $script:lastState[$b] = $text
            Send @{ type = 'state'; button = $b; active = $false; text = $text }
        }
    }

    Send-Views $st
}

# A view gets everything once when it opens. After that: at once when something changed, else a sync every
# 5 s (the page counts the position itself). The cover goes only with a new view or a new cover, and no view
# gets more than one message a second.
function Send-Views($st) {
    if ($script:open.Count -eq 0) { return }
    $shortcuts = New-Object System.Collections.ArrayList
    for ($i = 1; $i -le 6; $i++) {
        if ($script:labels.ContainsKey("sc$i")) { $null = $shortcuts.Add(@{ slot = "sc$i"; label = $script:labels["sc$i"] }) }
    }
    $state = "$($st.ok)|$($st.hint)|$($st.title)|$($st.artist)|$($st.album)|$($st.playing)|$($st.shuffle)|$($st.repeat)|$($st.dur)"
    $now = $script:clock.ElapsedMilliseconds
    foreach ($id in @($script:open.Keys)) {
        $view = $script:open[$id]
        if ($now -lt $view.notBefore) { continue }
        $newCover = $view.full -or $view.cover -cne $script:cover
        $expected = $view.pos
        if ($view.playing) { $expected += ($now - $view.sentAt) / 1000 }
        $jumped = [Math]::Abs($st.pos - $expected) -gt 3
        if (-not ($newCover -or $jumped -or $view.state -cne $state -or ($now - $view.sentAt) -ge 5000)) { continue }

        $data = $st.Clone()
        $data.shortcuts = @($shortcuts.ToArray())
        $data.lang = $env:DESKPANEL_LANG
        if ($newCover) { $data.cover = $script:cover }
        Send @{ type = 'data'; page = $id; data = $data }
        $view.full = $false; $view.cover = $script:cover; $view.state = $state
        $view.pos = $st.pos; $view.playing = $st.playing; $view.sentAt = $now
        $view.notBefore = $now + 1000
    }
}

function Invoke-PlayerAction([string]$name) {
    # Returns '' on success, otherwise an error message.
    if ($name -match '^sc([1-6])$') {
        $c = $script:combos[$name]
        if ($null -eq $c -or $c.Length -eq 0) { return (T "Shortcut $($Matches[1]) ist nicht eingerichtet" "Shortcut $($Matches[1]) is not set up") }
        [DpKeys]::Combo($c)
        return ''
    }
    if ($name -eq 'volup') { [DpKeys]::Combo([byte[]]@(0xAF)); return '' }
    if ($name -eq 'voldown') { [DpKeys]::Combo([byte[]]@(0xAE)); return '' }
    if ($name -eq 'mute') { [DpKeys]::Combo([byte[]]@(0xAD)); return '' }

    if ($script:winrtError) { return (T 'Windows-Mediensteuerung nicht verfügbar' 'Windows media controls not available') }
    $s = Get-Session
    if ($null -eq $s) {
        if ($script:source -eq 'any') { return (T 'Keine Medien-App aktiv' 'No media app active') } else { return (T 'Spotify läuft nicht' 'Spotify is not running') }
    }
    $op = $null
    if ($name -eq 'playpause') { $op = $s.TryTogglePlayPauseAsync() }
    elseif ($name -eq 'next') { $op = $s.TrySkipNextAsync() }
    elseif ($name -eq 'prev') { $op = $s.TrySkipPreviousAsync() }
    elseif ($name -eq 'shuffle') {
        $info = $s.GetPlaybackInfo()
        $op = $s.TryChangeShuffleActiveAsync(-not ($info.IsShuffleActive -eq $true))
    }
    elseif ($name -eq 'repeat') {
        $info = $s.GetPlaybackInfo()
        $cur = 'none'
        if ($null -ne $info.AutoRepeatMode) { $cur = ([string]$info.AutoRepeatMode).ToLower() }
        $nextMode = 'List'
        if ($cur -eq 'list') { $nextMode = 'Track' } elseif ($cur -eq 'track') { $nextMode = 'None' }
        try { $op = $s.TryChangeAutoRepeatModeAsync([Windows.Media.MediaPlaybackAutoRepeatMode]$nextMode) }
        catch { return (T 'Wiederholen wird nicht unterstützt' 'Repeat is not supported') }
    }
    else { return (T 'Unbekannte Aktion' 'Unknown action') }

    $ok = Await $op ([bool]) 3000
    if ($ok -ne $true) { return (T 'Die App hat den Befehl nicht angenommen' 'The app did not accept the command') }
    return ''
}

# ---------------------------------------------------------------- main loop
$script:comboError = ''
$inited = $false
$clock = $script:clock
$nextPoll = [long]0
$pending = $stdin.ReadLineAsync()
while ($true) {
    if ($pending.Wait(200)) {
        $line = $pending.Result
        if ($null -eq $line) { break }                 # agent closed stdin: exit
        try {
            $m = ConvertFrom-Json $line
            switch ($m.type) {
                'init' {
                    $set = $m.settings
                    if ($null -ne $set) {
                        if ([string]$set.quelle -eq 'any') { $script:source = 'any' }
                        if ($set.autoopen -eq $false) { $script:autoOpen = $false }
                        for ($i = 1; $i -le 6; $i++) {
                            $keysText = [string]$set.("sc$($i)_keys")
                            $nameText = ([string]$set.("sc$($i)_name")).Trim()
                            $c = Parse-Combo $keysText
                            if ($null -eq $c) {
                                if (-not $script:comboError) { $script:comboError = (T "Shortcut ${i}: Tasten ""$keysText"" nicht erkannt" "Shortcut ${i}: keys ""$keysText"" not recognised") }
                                continue
                            }
                            $script:combos["sc$i"] = $c
                            if ($c.Length -gt 0) {
                                if ($nameText -eq '') { $nameText = $keysText.Trim() }
                                if ($nameText.Length -gt 24) { $nameText = $nameText.Substring(0, 24) }
                                $script:labels["sc$i"] = $nameText
                            }
                        }
                    }
                    Send @{ type = 'ready' }
                    $inited = $true
                    $nextPoll = 0
                }
                'buttons' {
                    $script:buttons = @{}
                    $script:lastState = @{}
                    foreach ($b in @($m.buttons)) {
                        if ($null -ne $b -and $b.button) { $script:buttons[[string]$b.button] = [string]$b.action }
                    }
                    $nextPoll = 0
                }
                'permissions' { $script:allow = @($m.allow | ForEach-Object { [string]$_ }) }
                'denied' { Send @{ type = 'log'; message = (T "abgelehnt: $($m.command) ($($m.reason))" "denied: $($m.command) ($($m.reason))") } }
                'page' {
                    $view = [string]$m.page
                    if ($view -ne '') {
                        if ($m.open -eq $true) {
                            # A moment later: the view on the phone is still loading.
                            $script:open[$view] = @{ full = $true; cover = ''; state = ''; pos = 0; playing = $false; sentAt = 0
                                notBefore = $clock.ElapsedMilliseconds + 700 }
                            if ($script:cover -eq '') { $script:coverTries = 0 }
                            $nextPoll = $clock.ElapsedMilliseconds + 750
                        }
                        else { $script:open.Remove($view) }
                    }
                }
                'action' {
                    $err = (T 'Fehler' 'Error')
                    try { $err = Invoke-PlayerAction ([string]$m.action) }
                    catch { $err = (T 'Fehler: ' 'Error: ') + $_.Exception.Message }
                    if ($err -eq '') { Send @{ type = 'result'; id = $m.id; ok = $true } }
                    else { Send @{ type = 'result'; id = $m.id; ok = $false; error = $err } }
                    $nextPoll = $clock.ElapsedMilliseconds + 300   # let the app update, then refresh
                }
            }
        }
        catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
        $pending = $stdin.ReadLineAsync()
    }
    if ($inited -and $clock.ElapsedMilliseconds -ge $nextPoll) {
        try { Update-All } catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
        if ($script:open.Count -gt 0) { $nextPoll = $clock.ElapsedMilliseconds + 1000 }
        else { $nextPoll = $clock.ElapsedMilliseconds + 2000 }
    }
}
