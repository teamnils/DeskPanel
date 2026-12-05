# Installs the "Virtual Display Driver" (github.com/VirtualDrivers/Virtual-Display-Driver, release 25.7.23,
# signed by SignPath Foundation) as one extra monitor in the size of the panel's macropad. Needs admin.
param([Parameter(Mandatory)][string]$Source, [string]$LogFile)
$ErrorActionPreference = 'Stop'
if ($LogFile) { Start-Transcript -Path $LogFile -Force | Out-Null }
try {
    $hardwareId = 'Root\MttVDD'
    # The exact files that were checked when this script was written.
    $expected = @{
        'mttvdd.cat' = '08a0093fc9b2e32b287a6f8a77ca4de0a31830d29fc33d2b13a918dc859468f6'
        'MttVDD.dll' = 'c9ca837f57a98fbd43bc416a7f535a95843626e7759eaf85cf0cd7ce334dbb05'
        'MttVDD.inf' = '550d211fe481e74dfe3f9d724ed78be48b3a9113405965d683d9373e8d672f5d'
    }
    foreach ($name in $expected.Keys) {
        $file = Join-Path $Source $name
        if (-not (Test-Path $file)) { throw "Treiberdatei fehlt: $file" }
        if ((Get-FileHash $file -Algorithm SHA256).Hash.ToLower() -ne $expected[$name]) { throw "Treiberdatei veraendert: $name" }
    }
    foreach ($name in 'mttvdd.cat', 'MttVDD.dll') {
        $signature = Get-AuthenticodeSignature (Join-Path $Source $name)
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'SignPath Foundation') {
            throw "Signatur ungueltig: $name"
        }
    }

    # Settings the driver reads. Only admins may change them: the driver must not read user-writable files.
    $folder = 'C:\VirtualDisplayDriver'
    New-Item -ItemType Directory -Force $folder | Out-Null
    icacls $folder /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' '*S-1-5-19:(OI)(CI)RX' /Q | Out-Null
    $settings = @'
<?xml version="1.0" encoding="utf-8"?>
<vdd_settings>
    <monitors><count>1</count></monitors>
    <gpu><friendlyname>default</friendlyname></gpu>
    <global><g_refresh_rate>60</g_refresh_rate></global>
    <resolutions>
        <resolution><width>1392</width><height>880</height><refresh_rate>60</refresh_rate></resolution>
    </resolutions>
    <options>
        <CustomEdid>false</CustomEdid><PreventSpoof>false</PreventSpoof><EdidCeaOverride>false</EdidCeaOverride>
        <HardwareCursor>true</HardwareCursor><SDR10bit>false</SDR10bit><HDRPlus>false</HDRPlus>
        <logging>false</logging><debuglogging>false</debuglogging>
    </options>
</vdd_settings>
'@
    [IO.File]::WriteAllText("$folder\vdd_settings.xml", $settings, (New-Object Text.UTF8Encoding($false)))

    function Get-VirtualDevice {
        Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | Where-Object {
            (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_HardwareIds).Data -contains $hardwareId
        }
    }

    if (Get-VirtualDevice) {
        Write-Output 'Virtueller Bildschirm ist schon installiert.'
        return
    }

    # What "devcon install" does: create the root device, then bind the signed driver to it.
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class RootDevice {
    [StructLayout(LayoutKind.Sequential)] struct DevInfo { public int Size; public Guid Class; public uint Inst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError=true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr parent);
    [DllImport("setupapi.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid classGuid, string description, IntPtr parent, int flags, ref DevInfo info);
    [DllImport("setupapi.dll", SetLastError=true)] static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DevInfo info, int property, byte[] buffer, int size);
    [DllImport("setupapi.dll", SetLastError=true)] static extern bool SetupDiCallClassInstaller(int function, IntPtr set, ref DevInfo info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr parent, string hardwareId, string inf, int flags, out bool reboot);
    static void Check(bool ok, string call) { if (!ok) { int code = Marshal.GetLastWin32Error(); throw new Win32Exception(code, call + " failed: " + code); } }
    public static bool Install(string hardwareId, string inf) {
        var display = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        var set = SetupDiCreateDeviceInfoList(ref display, IntPtr.Zero);
        Check(set != new IntPtr(-1), "SetupDiCreateDeviceInfoList");
        try {
            var info = new DevInfo(); info.Size = Marshal.SizeOf(typeof(DevInfo));
            Check(SetupDiCreateDeviceInfoW(set, "Display", ref display, null, IntPtr.Zero, 1, ref info), "SetupDiCreateDeviceInfo");
            var ids = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            Check(SetupDiSetDeviceRegistryPropertyW(set, ref info, 1, ids, ids.Length), "SetupDiSetDeviceRegistryProperty");
            Check(SetupDiCallClassInstaller(0x19, set, ref info), "SetupDiCallClassInstaller");
            bool reboot;
            Check(UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, 1, out reboot), "UpdateDriverForPlugAndPlayDevices");
            return reboot;
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
'@
    try {
        $reboot = [RootDevice]::Install($hardwareId, (Join-Path (Resolve-Path $Source) 'MttVDD.inf'))
    }
    catch {
        # do not leave an empty device behind
        Get-VirtualDevice | ForEach-Object { pnputil /remove-device $_.InstanceId | Out-Null }
        throw
    }
    Start-Sleep -Seconds 3
    $device = Get-VirtualDevice
    if (-not $device) { throw 'Geraet wurde nicht angelegt.' }
    Write-Output "Virtueller Bildschirm installiert (Status: $($device.Status))."
    if ($reboot) { Write-Output 'Windows verlangt einen Neustart.' }
}
catch {
    Write-Host "FEHLER Bildschirm: $($_.Exception.Message)"
    throw
}
finally {
    if ($LogFile) { Stop-Transcript | Out-Null }
}
