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
    /// <summary>Raised when the message gets new fields, so that app and agent can tell an older one apart.</summary>
    public const int CurrentFormat = 2;
    public int Format => CurrentFormat;
    /// <summary>Why values are missing, per row of the panel (cpu, cpuTemp, gpu, gpuTemp, vram, ram, ssd, hdd).</summary>
    public IReadOnlyDictionary<string, string>? Why { get; init; }

    /// <summary>"noAdmin", "noDriver", "noSensor", "noGpu", "nvidiaOnly", "noDisk", "unsupported", "wait" or "error".</summary>
    public static Dictionary<string, string> Reasons(PcStats s, string? cpu, string? cpuTemp, string? gpu, string? ram, string? disks)
    {
        var why = new Dictionary<string, string>();
        void Add(string row, bool missing, string? reason) { if (missing) why[row] = reason ?? "noSensor"; }
        Add("cpu", s.Cpu?.Load is null, cpu);
        Add("cpuTemp", s.Cpu?.Temp is null, cpuTemp);
        Add("gpu", s.Gpu?.Load is null, gpu);
        Add("gpuTemp", s.Gpu?.Temp is null, gpu);
        Add("vram", s.Gpu?.VramUsedMb is null || s.Gpu.VramTotalMb is null, gpu);
        Add("ram", s.Ram?.UsedGb is null, ram);
        Add("ssd", s.Ssd is null, disks ?? "noDisk");
        Add("hdd", s.Hdd is null, disks ?? "noDisk");
        return why;
    }
}

/// <summary>State of one source, for the diagnostics text.</summary>
public sealed record SensorState(string Name, string? Problem, string? ErrorType);

public interface IStatsSource : IDisposable
{
    PcStats Read();
    IReadOnlyList<SensorState> States => [];
}

#if WINDOWS
/// <summary>
/// CPU load and RAM come from Windows itself. LibreHardwareMonitor adds temperatures, clock and the graphics
/// card (CPU temperature and clock need the PawnIO driver and admin rights). Every source is independent.
/// Not thread-safe: call from one thread at a time.
/// </summary>
public sealed class LhmStatsSource : IStatsSource
{
    private readonly SensorPart<CpuStats> _load = new("cpu load", SystemLoad.CpuLoad());
    private readonly SensorPart<RamStats> _ram = new("memory", SystemLoad.Ram);
    private readonly SensorPart<CpuStats> _cpu;
    private readonly SensorPart<GpuStats?> _gpu;
    private readonly GpuEngineLoad _engines;
    private readonly SensorPart<object> _engineLoad;
    private readonly SensorPart<(DiskStats? Ssd, DiskStats? Hdd)?> _diskPart;
    private readonly DiskUsage _disks = new();
    // One per device kind, so that a failing graphics driver does not take the CPU sensors with it.
    private Computer? _cpuComputer, _gpuComputer;
    private bool _driverStarted, _engineUsed;
    private IHardware? _card;

    /// <param name="cpuSensors">Replaces the CPU sensor library, for tests.</param>
    /// <param name="graphicsCard">Replaces the graphics card sensors, for tests.</param>
    /// <param name="gpuCounter">Another performance counter path, for tests.</param>
    public LhmStatsSource(Func<CpuStats>? cpuSensors = null, Func<GpuStats?>? graphicsCard = null, string gpuCounter = GpuEngineLoad.EnglishPath)
    {
        _engines = new GpuEngineLoad(gpuCounter);
        _cpu = new("cpu sensors", cpuSensors ?? ReadCpu);
        _gpu = new("graphics card", graphicsCard ?? ReadGpu);
        _engineLoad = new("gpu engine counter", () => (object?)_engines.Read() ?? DBNull.Value);
        _diskPart = new("disks", () => _disks.Read());
    }

    public PcStats Read()
    {
        var load = _load.Read();
        var ram = _ram.Read();
        var cpu = _cpu.Read();
        var gpu = _gpu.Read();
        _engineUsed |= gpu?.Load is null;
        if (gpu?.Load is null && _engineLoad.Read() is float engines)
            gpu = gpu is null ? new GpuStats("", engines, null, null, null, null) : gpu with { Load = engines };
        var disks = _diskPart.Read();

        var stats = new PcStats(
            new CpuStats(load?.Load, cpu?.Temp, cpu?.Clock), gpu, ram, disks?.Ssd, disks?.Hdd);
        var cpuTemp = _cpu.Problem ?? (!Environment.IsPrivilegedProcess ? "noAdmin" : !DriverInstalled ? "noDriver" : "noSensor");
        var gpuWhy = _gpu.Problem ?? (gpu is null || gpu.Name.Length == 0 ? "noGpu" : "noSensor");
        var why = PcStats.Reasons(stats, _load.Problem, cpuTemp, gpuWhy, _ram.Problem, _diskPart.Problem);
        return stats with { Why = why };
    }

    /// <summary>Reads until every source has answered (the first sensor read takes seconds), at most for the given time.</summary>
    public PcStats ReadSettled(TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        var stats = Read();
        do
        {
            Thread.Sleep(500);
            stats = Read();
        }
        while (clock.Elapsed < limit && States.Any(s => s.Problem == "wait"));
        return stats;
    }

    public IReadOnlyList<SensorState> States =>
    [
        new(_load.Name, _load.Problem, _load.ErrorType), new(_ram.Name, _ram.Problem, _ram.ErrorType),
        new(_cpu.Name, _cpu.Problem, _cpu.ErrorType), new(_gpu.Name, _gpu.Problem, _gpu.ErrorType),
        new(_engineLoad.Name, _engineUsed ? _engineLoad.Problem : "unused", _engineLoad.ErrorType), new(_diskPart.Name, _diskPart.Problem, _diskPart.ErrorType),
    ];

    public static bool DriverInstalled
    {
        get
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return key is not null;
        }
    }

    private CpuStats ReadCpu()
    {
        if (!_driverStarted)
        {
            _driverStarted = true;
            try { StartSensorDriver(); }
            catch (Exception e) { Log.Write($"sensor driver PawnIO: {e.Message}"); }
        }
        _cpuComputer ??= Opened(new Computer { IsCpuEnabled = true });
        var cpu = _cpuComputer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu is null) return new CpuStats(null, null, null);
        cpu.Update();
        var clocks = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("Core #") && !s.Name.Contains("Effective") && s.Value is > 0)
            .Select(s => s.Value!.Value).ToList();
        return new CpuStats(
            null,
            Positive(Value(cpu, SensorType.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core Average")),
            clocks.Count > 0 ? clocks.Max() : null);
    }

    private GpuStats? ReadGpu()
    {
        _gpuComputer ??= Opened(new Computer { IsGpuEnabled = true });
        var gpu = _card ??= ChooseCard(_gpuComputer);
        if (gpu is null) return null;
        // Only the shown card: every update of the others costs CPU for nothing.
        gpu.Update();
        return new GpuStats(
            gpu.Name,
            Value(gpu, SensorType.Load, "GPU Core", "D3D 3D"),
            Value(gpu, SensorType.Temperature, "GPU Core"),
            Value(gpu, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used"),
            Value(gpu, SensorType.SmallData, "GPU Memory Total"),
            Value(gpu, SensorType.Power, "GPU Package"));
    }

    // NVIDIA first (a PC may also have an AMD iGPU); among the rest the one with the most memory.
    private static IHardware? ChooseCard(Computer computer)
    {
        var cards = computer.Hardware
            .Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel).ToList();
        // Memory sizes are only known after one update.
        if (cards.Count > 1) foreach (var card in cards) card.Update();
        return cards.OrderBy(h => h.HardwareType == HardwareType.GpuNvidia ? 0 : 1)
            .ThenByDescending(h => Value(h, SensorType.SmallData, "GPU Memory Total") ?? 0)
            .FirstOrDefault();
    }

    private static Computer Opened(Computer computer)
    {
        computer.Open();
        return computer;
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

    /// <summary>All sensors, for the self test.</summary>
    public IReadOnlyList<string> Dump()
    {
        var computer = Opened(new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true });
        try
        {
            var hardware = computer.Hardware.ToList();
            foreach (var h in hardware) h.Update();
            return hardware.SelectMany(h => h.Sensors.Select(s => $"{h.HardwareType} | {h.Name} | {s.SensorType} | {s.Name} | {s.Value}")).ToList();
        }
        finally { computer.Close(); }
    }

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

    public void Dispose()
    {
        // A source that still hangs keeps its objects: closing them under its feet could crash.
        if (!_cpu.Busy) _cpuComputer?.Close();
        if (!_gpu.Busy) _gpuComputer?.Close();
        if (!_engineLoad.Busy) _engines.Dispose();
    }
}
#endif
