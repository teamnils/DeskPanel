using System.Diagnostics;
#if WINDOWS
using LibreHardwareMonitor.Hardware;
#endif

namespace DeckAgent.Core;

public sealed record CpuStats(float? Load, float? Temp, float? Clock);
public sealed record GpuStats(string Name, float? Load, float? Temp, float? VramUsedMb, float? VramTotalMb, float? Power);
public sealed record RamStats(float? UsedGb, float? TotalGb);
public sealed record DiskStats(float UsedGb, float TotalGb);
public sealed record PcStats(CpuStats? Cpu, GpuStats? Gpu, RamStats? Ram, DiskStats? Ssd = null, DiskStats? Hdd = null)
{
    public string Type => "stats";
}

public interface IStatsSource : IDisposable
{
    PcStats Read();
}

#if WINDOWS
/// <summary>
/// LibreHardwareMonitor wrapper. Not thread-safe: call from one thread only.
/// CPU temperature and clock need the PawnIO driver and admin rights.
/// </summary>
public sealed class LhmStatsSource : IStatsSource
{
    private Computer? _computer;
    private readonly DiskUsage _disks = new();

    private Computer Open()
    {
        if (_computer is not null) return _computer;
        StartSensorDriver();
        var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true };
        computer.Open();
        return _computer = computer;
    }

    // PawnIO is a "manual start" driver: nothing guarantees it is running after a reboot.
    private static void StartSensorDriver()
    {
        const int alreadyRunning = 1056;
        if (!Environment.IsPrivilegedProcess) return;
        using var sc = Process.Start(new ProcessStartInfo(
            System.IO.Path.Combine(Environment.SystemDirectory, "sc.exe"), "start PawnIO")
        { UseShellExecute = false, CreateNoWindow = true })!;
        sc.WaitForExit(5000);
        var result = !sc.HasExited ? "timeout" : sc.ExitCode switch
        {
            0 => "started",
            alreadyRunning => "already running",
            var code => $"error {code}",
        };
        Log.Write($"sensor driver PawnIO: {result}");
    }

    private List<IHardware> Update(bool onlyWhatIsShown = false)
    {
        var hardware = Open().Hardware.ToList();
        // The other adapters (the iGPU, the virtual display) are never shown: every update of them costs CPU for nothing.
        foreach (var h in hardware)
            if (!onlyWhatIsShown || h.HardwareType is HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.Memory) h.Update();
        return hardware;
    }

    public PcStats Read()
    {
        var hardware = Update(onlyWhatIsShown: true);
        var cpu = hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        // Explicitly the NVIDIA card: this PC also has an AMD iGPU and a virtual display adapter.
        var gpu = hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuNvidia);
        var memory = hardware.Where(h => h.HardwareType == HardwareType.Memory)
            .FirstOrDefault(h => !h.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                 && Value(h, SensorType.Data, "Memory Used") is not null);

        CpuStats? cpuStats = null;
        if (cpu is not null)
        {
            var clocks = cpu.Sensors
                .Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("Core #") && !s.Name.Contains("Effective") && s.Value is > 0)
                .Select(s => s.Value!.Value).ToList();
            cpuStats = new CpuStats(
                Value(cpu, SensorType.Load, "CPU Total"),
                Positive(Value(cpu, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core Average")),
                clocks.Count > 0 ? clocks.Max() : null);
        }

        GpuStats? gpuStats = gpu is null ? null : new GpuStats(
            gpu.Name,
            Value(gpu, SensorType.Load, "GPU Core"),
            Value(gpu, SensorType.Temperature, "GPU Core"),
            Value(gpu, SensorType.SmallData, "GPU Memory Used"),
            Value(gpu, SensorType.SmallData, "GPU Memory Total"),
            Value(gpu, SensorType.Power, "GPU Package"));

        RamStats? ramStats = null;
        if (memory is not null)
        {
            var used = Value(memory, SensorType.Data, "Memory Used");
            var free = Value(memory, SensorType.Data, "Memory Available");
            ramStats = new RamStats(used, used + free);
        }

        var (ssd, hdd) = _disks.Read();
        return new PcStats(cpuStats, gpuStats, ramStats, ssd, hdd);
    }

    /// <summary>All sensors, for the self test.</summary>
    public IReadOnlyList<string> Dump() => Update()
        .SelectMany(h => h.Sensors.Select(s => $"{h.HardwareType} | {h.Name} | {s.SensorType} | {s.Name} | {s.Value}"))
        .ToList();

    private static float? Value(IHardware hardware, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var sensor = hardware.Sensors.FirstOrDefault(s => s.SensorType == type && s.Name == name);
            if (sensor?.Value is { } v && float.IsFinite(v)) return v;
        }
        return null;
    }

    // Without driver access LHM reports 0 °C instead of nothing.
    private static float? Positive(float? v) => v is > 0 ? v : null;

    public void Dispose() => _computer?.Close();
}
#endif
