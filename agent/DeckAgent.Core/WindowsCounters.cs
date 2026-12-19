#if WINDOWS
using System.Runtime.InteropServices;

namespace DeckAgent.Core;

/// <summary>CPU load and memory straight from Windows: no driver, no admin rights, no localized names.</summary>
public static class SystemLoad
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public static RamStats Ram()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new System.ComponentModel.Win32Exception();
        const float gb = 1024f * 1024f * 1024f;
        return new RamStats((status.TotalPhys - status.AvailPhys) / gb, status.TotalPhys / gb);
    }

    /// <summary>Returns a reader of the load since its previous call.</summary>
    public static Func<CpuStats> CpuLoad()
    {
        var last = Times();
        return () =>
        {
            var now = Times();
            // Kernel time includes idle time.
            var total = now.Kernel - last.Kernel + (now.User - last.User);
            var idle = now.Idle - last.Idle;
            last = now;
            return new CpuStats(total > 0 ? Math.Clamp((total - idle) * 100f / total, 0, 100) : null, null, null);
        };
    }

    private static (long Idle, long Kernel, long User) Times() =>
        GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel, user) : throw new System.ComponentModel.Win32Exception();
}

/// <summary>
/// 3D load of the graphics cards from the Windows performance counters, for cards without their own sensor.
/// The counter is asked for by its English name, which works on a Windows in any language.
/// </summary>
public sealed class GpuEngineLoad : IDisposable
{
    public const string EnglishPath = @"\GPU Engine(*engtype_3D)\Utilization Percentage";
    private const uint FormatDouble = 0x200, MoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        public IntPtr Name;
        public uint Status;
        public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);

    private readonly string _path;
    private IntPtr _query, _counter;

    public GpuEngineLoad(string path = EnglishPath) => _path = path;

    /// <summary>Null on the first call: a rate needs two samples.</summary>
    public float? Read()
    {
        if (_query == IntPtr.Zero)
        {
            Check(PdhOpenQueryW(null, IntPtr.Zero, out var query));
            var added = PdhAddEnglishCounterW(query, _path, IntPtr.Zero, out _counter);
            if (added != 0) { PdhCloseQuery(query); Check(added); }
            _query = query;
            Check(PdhCollectQueryData(_query));
            return null;
        }
        Check(PdhCollectQueryData(_query));
        uint size = 0;
        var status = PdhGetFormattedCounterArrayW(_counter, FormatDouble, ref size, out _, IntPtr.Zero);
        if (status != MoreData) { Check(status); return null; }
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            // Processes come and go between the two samples; then there is simply no value this second.
            if (PdhGetFormattedCounterArrayW(_counter, FormatDouble, ref size, out var count, buffer) != 0) return null;
            double sum = 0;
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<Item>(buffer + i * Marshal.SizeOf<Item>());
                if (item.Status <= 1) sum += item.Value; // valid data
            }
            return (float)Math.Clamp(sum, 0, 100);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidOperationException($"performance counter error 0x{status:X8}");
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }
}
#endif
