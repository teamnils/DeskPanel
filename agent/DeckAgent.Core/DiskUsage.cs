using System.Management;

namespace DeckAgent.Core;

/// <summary>
/// Fill level of the largest SSD and the largest hard disk, over all their drive letters.
/// Only sizes are read, never any content. Not thread-safe.
/// </summary>
public sealed class DiskUsage
{
    private const int Hdd = 3, Ssd = 4; // MSFT_PhysicalDisk.MediaType

    private (char[] Ssd, char[] Hdd)? _letters;
    private DateTime _lettersRead, _valuesRead;
    private (DiskStats?, DiskStats?) _values;

    public (DiskStats? Ssd, DiskStats? Hdd) Read()
    {
        var now = DateTime.UtcNow;
        if (now - _valuesRead < TimeSpan.FromSeconds(10)) return _values;
        _valuesRead = now;
        if (_letters is null || now - _lettersRead > TimeSpan.FromMinutes(5))
        {
            _lettersRead = now;
            try { _letters = (Letters(Ssd), Letters(Hdd)); }
            catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                Log.Write($"reading disk types failed: {e.Message}");
            }
        }
        return _values = _letters is { } l ? (Sum(l.Ssd), Sum(l.Hdd)) : (null, null);
    }

    private static char[] Letters(int mediaType)
    {
        const string scope = @"root\Microsoft\Windows\Storage";
        var disk = Query(scope, $"SELECT DeviceId, Size FROM MSFT_PhysicalDisk WHERE MediaType = {mediaType}")
            .OrderByDescending(d => Convert.ToUInt64(d["Size"]))
            .Select(d => uint.Parse((string)d["DeviceId"]))
            .Cast<uint?>().FirstOrDefault();
        if (disk is null) return [];
        return Query(scope, $"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {disk}")
            .Select(p => Convert.ToChar(p["DriveLetter"]))
            .Where(char.IsAsciiLetter).ToArray();
    }

    private static List<ManagementBaseObject> Query(string scope, string query)
    {
        using var searcher = new ManagementObjectSearcher(scope, query);
        return searcher.Get().Cast<ManagementBaseObject>().ToList();
    }

    private static DiskStats? Sum(char[] letters)
    {
        long total = 0, free = 0;
        foreach (var letter in letters)
        {
            try
            {
                var drive = new DriveInfo(letter.ToString());
                if (!drive.IsReady) continue;
                total += drive.TotalSize;
                free += drive.TotalFreeSpace;
            }
            catch (IOException) { }
        }
        const float gb = 1024f * 1024 * 1024;
        return total == 0 ? null : new DiskStats((total - free) / gb, total / gb);
    }
}
