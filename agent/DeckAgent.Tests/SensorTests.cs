using DeckAgent.Core;

namespace DeckAgent.Tests;

public sealed class SensorTests
{
    [Fact]
    public void A_failing_source_reports_its_error_type_and_leaves_the_others_alone()
    {
        var good = new SensorPart<string>("good", () => "value");
        var bad = new SensorPart<string>("bad", () => throw new UnauthorizedAccessException(@"C:\Users\somebody\secret"));
        Assert.Null(bad.Read());
        Assert.Equal("error", bad.Problem);
        Assert.Equal("UnauthorizedAccessException", bad.ErrorType);
        Assert.Equal("value", good.Read());
        Assert.Null(good.Problem);
    }

    [Fact]
    public void A_hanging_source_does_not_hold_up_the_caller()
    {
        using var release = new ManualResetEventSlim();
        var stuck = new SensorPart<string>("stuck", () => { release.Wait(); return "late"; });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(stuck.Read());
        Assert.Null(stuck.Read());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"{clock.Elapsed}");
        Assert.Equal("wait", stuck.Problem);
        release.Set();
        SpinWait.SpinUntil(() => !stuck.Busy, TimeSpan.FromSeconds(5));
        Assert.Equal("late", stuck.Read());
    }

    [Fact]
    public void Missing_values_get_a_reason_and_present_ones_none()
    {
        var stats = new PcStats(new CpuStats(3, null, null), null, new RamStats(4, 16), new DiskStats(1, 2));
        var why = PcStats.Reasons(stats, null, "noAdmin", "noGpu", null, null);
        Assert.Equal(["cpuTemp", "gpu", "gpuTemp", "hdd", "vram"], why.Keys.Order());
        Assert.Equal("noAdmin", why["cpuTemp"]);
        Assert.Equal("noDisk", why["hdd"]);
    }

    [Fact]
    public void The_diagnostics_text_names_states_but_nothing_personal()
    {
        var stats = new PcStats(null, null, null) { Why = new Dictionary<string, string> { ["cpu"] = "error" } };
        var text = Diagnostics.Text(stats, [new SensorState("graphics card", "error", "IOException")], 14);
        Assert.Contains("cpu: not available (error)", text);
        Assert.Contains("ram: ok", text);
        Assert.Contains("graphics card: error IOException", text);
        Assert.Contains("App versionCode: 14", text);
        Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@":\", text);
        Assert.DoesNotMatch(@"\b(10|192\.168|172)\.\d+\.\d+\b(?!\.0)", text.Replace(Environment.OSVersion.VersionString, ""));
    }

    [Fact]
    public async Task Windows_gives_load_and_memory_without_driver_or_admin_rights()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ram = SystemLoad.Ram();
        Assert.InRange(ram.UsedGb!.Value, 0.1f, ram.TotalGb!.Value);
        var cpu = SystemLoad.CpuLoad();
        await Task.Delay(500);
        Assert.InRange(cpu().Load!.Value, 0, 100);
    }

    [Fact]
    public async Task Cpu_load_and_ram_arrive_even_when_every_sensor_library_fails_or_hangs()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var release = new ManualResetEventSlim();
        using var source = new LhmStatsSource(
            cpuSensors: () => { release.Wait(); return new CpuStats(null, null, null); },
            graphicsCard: () => throw new DllNotFoundException("driver"),
            gpuCounter: @"\No Such Object(*)\Nothing");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        source.Read();
        await Task.Delay(600);
        var stats = source.Read();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"{clock.Elapsed}");
        Assert.NotNull(stats.Cpu!.Load);
        Assert.NotNull(stats.Ram!.UsedGb);
        Assert.Null(stats.Gpu);
        Assert.Equal("wait", stats.Why!["cpuTemp"]);
        Assert.Equal("error", stats.Why["gpu"]);
        Assert.DoesNotContain("cpu", stats.Why.Keys);
        Assert.DoesNotContain("ram", stats.Why.Keys);
        release.Set();
    }

    /// <summary>Reads the real sensors of this machine and keeps the report for a look.</summary>
    [Fact]
    public async Task The_real_sensors_give_load_and_memory()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new LhmStatsSource();
        PcStats stats = source.Read();
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(1000);
            stats = source.Read();
        }
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "deskpanel-sensors.txt"),
            System.Text.Json.JsonSerializer.Serialize(stats) + "\n" + Diagnostics.Text(stats, source.States, 0));
        Assert.NotNull(stats.Cpu!.Load);
        Assert.NotNull(stats.Ram!.UsedGb);
    }

    [Fact]
    public async Task The_gpu_counter_works_by_its_english_name_and_a_wrong_name_is_an_error()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var good = new GpuEngineLoad();
        Assert.Null(good.Read());
        await Task.Delay(500);
        var load = good.Read();
        if (load is not null) Assert.InRange(load.Value, 0, 100);
        using var bad = new GpuEngineLoad(@"\No Such Object(*)\Nothing");
        Assert.Throws<InvalidOperationException>(() => bad.Read());
        // The localized German names are not accepted: only the English ones are used, on every Windows.
        using var german = new GpuEngineLoad(@"\Prozessor(_Total)\Prozessorzeit (%)");
        Assert.Throws<InvalidOperationException>(() => german.Read());
        using var english = new GpuEngineLoad(@"\Processor(_Total)\% Processor Time");
        Assert.Null(english.Read());
    }
}
