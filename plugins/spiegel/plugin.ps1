﻿# Mirrors a screen or window to the panel, ONLY while the page is open, with optional touch.
#
# Safety: this plugin runs without admin rights, so Windows (UIPI) discards its input for windows of
# elevated programs, and it can neither see nor touch the secure desktop (UAC, lock screen).
# Touch is off by default and off again whenever the page is left. DeskPanel's own windows
# (the editor shows PIN, tokens and pairing codes) are blacked out and never receive input.
$ErrorActionPreference = 'Stop'
$script:german = $env:DESKPANEL_LANG -eq 'de'
function T([string]$de, [string]$en) { if ($script:german) { $de } else { $en } }

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }

# For the automated tests: input is only logged, never injected.
$dryRun = $env:DESKPANEL_DRYRUN -eq '1'
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

public static class Desk {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point2 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public Point2 At; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Device {
        public int cb; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key; }

    delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string device, int number, ref Device info, int flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point2 point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);

    static string Title(IntPtr window) { var text = new StringBuilder(256); GetWindowTextW(window, text, 256); return text.ToString(); }

    // The editor in a browser, and DeskPanel's own message boxes.
    public static bool IsSecret(string title) {
        return title.StartsWith("DeskPanel Editor", StringComparison.Ordinal) || title == "DeskPanel";
    }

    public static List<Rectangle> SecretAreas() {
        var found = new List<Rectangle>();
        EnumWindows((window, parameter) => {
            if (IsWindowVisible(window) && !IsIconic(window) && IsSecret(Title(window))) {
                Rect r; if (GetWindowRect(window, out r)) found.Add(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // May input go to this position? Never into DeskPanel's windows; with a window selected, only into it.
    public static bool MayTouch(int x, int y, IntPtr only) {
        foreach (var area in SecretAreas()) if (area.Contains(x, y)) return false;
        var root = GetAncestor(WindowFromPoint(new Point2 { X = x, Y = y }), 2);
        if (IsSecret(Title(root))) return false;
        return only == IntPtr.Zero || root == only;
    }

    public static string VirtualScreen() {
        for (var i = 0; ; i++) {
            var device = new Device(); device.cb = Marshal.SizeOf(typeof(Device));
            if (!EnumDisplayDevicesW(null, i, ref device, 0)) return null;
            if ((device.Flags & 1) != 0 && device.Description == "Virtual Display Driver") return device.Name;
        }
    }

    public static void DrawCursor(Graphics graphics, int originX, int originY) {
        var info = new CursorInfo(); info.Size = Marshal.SizeOf(typeof(CursorInfo));
        if (!GetCursorInfo(ref info) || info.Flags != 1) return;
        var dc = graphics.GetHdc();
        DrawIconEx(dc, info.At.X - originX, info.At.Y - originY, info.Cursor, 0, 0, 0, IntPtr.Zero, 3);
        graphics.ReleaseHdc(dc);
    }
}
'@
$null = [Desk]::SetProcessDPIAware()

$jpeg = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }

$script:open = $false
$script:touch = $false
$script:source = 'auto'      # what is shown: primary, virtual or window
$script:preferred = 'auto'
$script:window = [IntPtr]::Zero
$script:wanted = ''
$script:index = -1
$script:interval = 100
$script:quality = 55
$script:area = $null         # the screen rectangle of the last picture: touch maps into exactly this
$script:dragging = $false
$script:lastInput = Get-Date
$script:problem = ''

function Get-Screen($kind) {
    if ($kind -eq 'virtual') {
        $name = [Desk]::VirtualScreen()
        if (-not $name) { return $null }
        return [System.Windows.Forms.Screen]::AllScreens | Where-Object { $_.DeviceName -eq $name } | Select-Object -First 1
    }
    return [System.Windows.Forms.Screen]::PrimaryScreen
}

function Get-Windows {
    @(Get-Process | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle -and -not [Desk]::IsSecret($_.MainWindowTitle) } | Sort-Object ProcessName, Id)
}

function Select-Source($kind) {
    $script:window = [IntPtr]::Zero
    $script:index = -1
    $script:source = $kind
}

function Select-Window($process) { $script:source = 'window'; $script:window = $process.MainWindowHandle }

function Select-Next {
    $windows = Get-Windows
    if (-not $windows.Count) { Select-Source 'primary'; return }
    $script:index = ($script:index + 1) % $windows.Count
    $script:source = 'window'
    $script:window = $windows[$script:index].MainWindowHandle
}

function Select-Default {
    if ($script:wanted) {
        $match = Get-Windows | Where-Object { $_.MainWindowTitle.IndexOf($script:wanted, [StringComparison]::OrdinalIgnoreCase) -ge 0 } | Select-Object -First 1
        if ($match) { Select-Window $match; return }
    }
    if ($script:preferred -eq 'auto' -and (Get-Screen 'virtual')) { Select-Source 'virtual' }
    else { Select-Source 'primary' }
}

function Hide-Secrets($graphics, $area, $areas) {
    foreach ($secret in $areas) {
        $graphics.FillRectangle([System.Drawing.Brushes]::Black, $secret.X - $area.X, $secret.Y - $area.Y, $secret.Width, $secret.Height)
    }
}

# The picture of what is selected, or $null with $script:problem set.
function Get-Picture {
    $script:problem = ''
    if ($script:source -eq 'window') {
        if (-not [Desk]::IsWindow($script:window)) { $script:problem = (T 'Das Fenster wurde geschlossen.' 'The window was closed.'); return $null }
        if ([Desk]::IsIconic($script:window)) { $script:problem = (T 'Das Fenster ist minimiert.' 'The window is minimized.'); return $null }
        $r = New-Object Desk+Rect
        $null = [Desk]::GetWindowRect($script:window, [ref]$r)
        $width = $r.Right - $r.Left; $height = $r.Bottom - $r.Top
        if ($width -lt 8 -or $height -lt 8) { $script:problem = (T 'Fenster nicht lesbar.' 'Window not readable.'); return $null }
        $picture = New-Object System.Drawing.Bitmap($width, $height)
        $graphics = [System.Drawing.Graphics]::FromImage($picture)
        $dc = $graphics.GetHdc()
        $null = [Desk]::PrintWindow($script:window, $dc, 2)   # includes hardware drawn content
        $graphics.ReleaseHdc($dc)
        $graphics.Dispose()
        $script:area = New-Object System.Drawing.Rectangle($r.Left, $r.Top, $width, $height)
        return $picture
    }
    $screen = Get-Screen $script:source
    if (-not $screen) { $script:problem = (T 'Kein virtueller Bildschirm vorhanden.' 'No virtual display available.'); return $null }
    $bounds = $screen.Bounds
    $picture = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($picture)
    # Looked up before and after the capture, so a window that just moved is still covered.
    $before = [Desk]::SecretAreas()
    $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    [Desk]::DrawCursor($graphics, $bounds.X, $bounds.Y)
    Hide-Secrets $graphics $bounds $before
    Hide-Secrets $graphics $bounds ([Desk]::SecretAreas())
    $graphics.Dispose()
    $script:area = $bounds
    return $picture
}

# JPEG as base64, small enough for one data message (64 KB).
function ConvertTo-Jpeg($picture) {
    foreach ($maxWidth in 960, 720, 480) {
        $scale = [Math]::Min(1.0, $maxWidth / $picture.Width)
        $small = New-Object System.Drawing.Bitmap([int]($picture.Width * $scale), [int]($picture.Height * $scale))
        $graphics = [System.Drawing.Graphics]::FromImage($small)
        $graphics.InterpolationMode = 'Bilinear'
        $graphics.DrawImage($picture, 0, 0, $small.Width, $small.Height)
        $graphics.Dispose()
        $parameters = New-Object System.Drawing.Imaging.EncoderParameters(1)
        $parameters.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$script:quality)
        $stream = New-Object System.IO.MemoryStream
        $small.Save($stream, $jpeg, $parameters)
        $small.Dispose()
        $text = [Convert]::ToBase64String($stream.ToArray())
        if ($text.Length -lt 60000) {
            # Adjust the quality so that the width can stay.
            if ($text.Length -lt 35000 -and $script:quality -lt 60) { $script:quality += 3 }
            return $text
        }
        if ($script:quality -gt 30) { $script:quality -= 8 }
    }
    return $null
}

function Send-Frame {
    $data = @{ touch = $script:touch; lang = $env:DESKPANEL_LANG }
    try {
        $picture = Get-Picture
        if ($picture) {
            try { $text = ConvertTo-Jpeg $picture } finally { $picture.Dispose() }
            if ($text) { $data.jpg = $text }
        }
        else { $data.note = $script:problem; $script:area = $null }
    }
    catch { $data.note = (T 'Gerade kein Bild (PC gesperrt oder UAC-Abfrage?).' 'No image right now (PC locked or UAC prompt?).'); $script:area = $null }
    Send @{ type = 'data'; page = 'main'; data = $data }
}

function Send-Mouse($flags, $data) {
    if (-not $dryRun) { [Desk]::mouse_event($flags, 0, 0, $data, [UIntPtr]::Zero) }
}

function Stop-Drag {
    if (-not $script:dragging) { return }
    $script:dragging = $false
    Send-Mouse 0x0004 0   # left up
    if ($dryRun) { Send @{ type = 'log'; message = 'input release' } }
}

function Set-Touch($on) {
    if (-not $on) { Stop-Drag }
    if ($on -and $elevated) { Send @{ type = 'log'; message = 'touch refused: plugin runs elevated' }; $on = $false }
    if ($script:touch -ne $on) { Send @{ type = 'log'; message = "touch $(if ($on) { 'on' } else { 'off' })" } }
    $script:touch = $on
}

function Invoke-Input($m) {
    if (-not $script:open -or -not $script:touch -or -not $script:area) { return }
    $nx = [double]$m.x; $ny = [double]$m.y
    if ($nx -lt 0 -or $nx -gt 1 -or $ny -lt 0 -or $ny -gt 1) { return }
    $x = $script:area.X + [int]($nx * ($script:area.Width - 1))
    $y = $script:area.Y + [int]($ny * ($script:area.Height - 1))
    $only = [IntPtr]::Zero
    if ($script:source -eq 'window') { $only = $script:window }
    $script:lastInput = Get-Date
    if ($m.kind -eq 'up') {
        if (-not $script:dragging) { return }
        # Never drop onto a protected place: release where the drag was last allowed.
        if ([Desk]::MayTouch($x, $y, $only) -and -not $dryRun) { $null = [Desk]::SetCursorPos($x, $y) }
        Stop-Drag
        return
    }
    if (-not [Desk]::MayTouch($x, $y, $only)) {
        if ($dryRun) { Send @{ type = 'log'; message = "input blocked $($m.kind)" } }
        Stop-Drag
        return
    }
    if ($dryRun) { Send @{ type = 'log'; message = "input $($m.kind) $x $y" } }
    else { $null = [Desk]::SetCursorPos($x, $y) }
    switch ($m.kind) {
        'tap' { Stop-Drag; Send-Mouse 0x0002 0; Send-Mouse 0x0004 0 }
        'right' { Stop-Drag; Send-Mouse 0x0008 0; Send-Mouse 0x0010 0 }
        'down' { Stop-Drag; Send-Mouse 0x0002 0; $script:dragging = $true }
        'scroll' { Send-Mouse 0x0800 (120 * [int]$m.dy) }
    }
}

# Said at every start, which is also after every change of the settings: what will be shown.
function Send-SourceStatus {
    if ($script:wanted) {
        $found = Get-Windows | Where-Object { $_.MainWindowTitle.IndexOf($script:wanted, [StringComparison]::OrdinalIgnoreCase) -ge 0 } | Select-Object -First 1
        if (-not $found) {
            Send @{ type = 'status'; ok = $false; message = (T "Kein Fenster mit ""$($script:wanted)"" im Titel offen." "No open window with ""$($script:wanted)"" in its title.") }
            return
        }
        $message = T 'Das Fenster wird gezeigt.' 'The window will be shown.'
    }
    elseif ($script:preferred -ne 'primary' -and (Get-Screen 'virtual')) { $message = T 'Der virtuelle Bildschirm wird gezeigt.' 'The virtual display will be shown.' }
    else { $message = T 'Der Hauptbildschirm wird gezeigt (kein virtueller Bildschirm in Benutzung).' 'The main display will be shown (no virtual display in use).' }
    Send @{ type = 'status'; ok = $true; message = $message }
}

function Invoke-Message($m) {
    switch ($m.type) {
        'init' {
            $script:wanted = [string]$m.settings.window
            if ($m.settings.source) { $script:preferred = [string]$m.settings.source }
            $fps = 10
            if ($m.settings.fps) { $fps = [Math]::Max(1, [Math]::Min(15, [int]$m.settings.fps)) }
            $script:interval = [int](1000 / $fps)
            Send @{ type = 'ready' }
            Send-SourceStatus
        }
        'page' {
            Set-Touch $false   # off on every open and every leave
            $script:area = $null
            $script:open = [bool]$m.open
            if ($script:open) { Select-Default }
        }
        'input' { Invoke-Input $m }
        'action' {
            switch ($m.action) {
                'screen' { Select-Source 'primary'; $script:area = $null }
                'virtual' { Select-Source 'virtual'; $script:area = $null }
                'next' { Select-Next; $script:area = $null }
                'touch' { Set-Touch ($script:open -and -not $script:touch) }
            }
            Send @{ type = 'result'; id = $m.id; ok = $true }
        }
    }
}

$pending = $stdin.ReadLineAsync()
$due = [Diagnostics.Stopwatch]::StartNew()
try {
    while ($true) {
        $wait = 500
        if ($script:open) { $wait = [Math]::Max(1, $script:interval - $due.ElapsedMilliseconds) }
        if ($pending.Wait([int]$wait)) {
            $line = $pending.Result
            if ($null -eq $line) { break }
            try { Invoke-Message (ConvertFrom-Json $line) }
            catch { Send @{ type = 'log'; message = (T "Fehler: $($_.Exception.Message)" "Error: $($_.Exception.Message)") } }
            $pending = $stdin.ReadLineAsync()
        }
        # A lost "up" must not leave the mouse button pressed.
        if ($script:dragging -and ((Get-Date) - $script:lastInput).TotalSeconds -gt 5) { Stop-Drag }
        if ($script:open -and $due.ElapsedMilliseconds -ge $script:interval) {
            $due.Restart()
            Send-Frame
        }
    }
}
finally { Stop-Drag }
