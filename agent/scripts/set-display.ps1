# Sets the virtual display to the panel's size and puts it centred below the main monitor.
# Runs as the normal user; changes only display settings.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Display {
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    public struct Device { public int cb; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Description; public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Id; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Key; }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    public struct Mode { [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string DeviceName; public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, X, Y, Orientation, FixedOutput; public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string FormName; public short LogPixels; public int BitsPerPel, Width, Height, DisplayFlags, Frequency,
        ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight; }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern bool EnumDisplayDevicesW(string device, int number, ref Device info, int flags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern bool EnumDisplaySettingsW(string device, int mode, ref Mode info);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int ChangeDisplaySettingsExW(string device, ref Mode mode, IntPtr window, int flags, IntPtr extra);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, EntryPoint="ChangeDisplaySettingsExW")] public static extern int Apply(IntPtr device, IntPtr mode, IntPtr window, int flags, IntPtr extra);
}
'@
$virtual = $null; $primary = $null
for ($i = 0; ; $i++) {
    $device = New-Object Display+Device
    $device.cb = [Runtime.InteropServices.Marshal]::SizeOf($device)
    # PowerShell would pass $null as "" to a string parameter.
    if (-not [Display]::EnumDisplayDevicesW([NullString]::Value, $i, [ref]$device, 0)) { break }
    if ($device.Description -like '*Virtual Display Driver*') { $virtual = $device }
    if ($device.Flags -band 4) { $primary = $device }
}
if (-not $virtual) { throw 'Kein virtueller Bildschirm gefunden.' }

function New-Mode { $m = New-Object Display+Mode; $m.Size = [Runtime.InteropServices.Marshal]::SizeOf($m); return $m }
$main = New-Mode
$null = [Display]::EnumDisplaySettingsW($primary.Name, -1, [ref]$main)
$mode = New-Mode
$null = [Display]::EnumDisplaySettingsW($virtual.Name, -1, [ref]$mode)
$mode.Width = 1392
$mode.Height = 880
$mode.Frequency = 60
$mode.X = $main.X + [int](($main.Width - 1392) / 2)
$mode.Y = $main.Y + $main.Height
$mode.Fields = 0x20 -bor 0x80000 -bor 0x100000 -bor 0x400000   # position, width, height, frequency
$result = [Display]::ChangeDisplaySettingsExW($virtual.Name, [ref]$mode, [IntPtr]::Zero, 0x10000001, [IntPtr]::Zero)  # update registry, apply later
if ($result -ne 0) { throw "Aufloesung/Position nicht gesetzt (Code $result)." }
$result = [Display]::Apply([IntPtr]::Zero, [IntPtr]::Zero, [IntPtr]::Zero, 0, [IntPtr]::Zero)
if ($result -ne 0) { throw "Anwenden fehlgeschlagen (Code $result)." }
"Virtueller Bildschirm: 1392x880 bei X=$($mode.X), Y=$($mode.Y) (unter dem Hauptbildschirm)."
