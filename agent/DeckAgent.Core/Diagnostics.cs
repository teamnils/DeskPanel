using System.Globalization;
using System.Text;

namespace DeckAgent.Core;

public sealed record SensorRow(string Id, bool Ok, string? Reason);

/// <summary>A short report to paste into a GitHub issue. Only states and versions: nothing personal.</summary>
public static class Diagnostics
{
    private static readonly string[] Rows = ["cpu", "cpuTemp", "gpu", "gpuTemp", "vram", "ram", "ssd", "hdd"];

    /// <summary>Per row of the PC tab: ok, or why there is no value.</summary>
    public static IReadOnlyList<SensorRow> Sensors(PcStats? stats) => Rows.Select(row =>
        stats is null ? new SensorRow(row, false, "noValues")
        : stats.Why?.TryGetValue(row, out var why) == true ? new SensorRow(row, false, why)
        : new SensorRow(row, true, null)).ToList();

    public static string Text(PcStats? stats, IReadOnlyList<SensorState> sources, long appVersionCode)
    {
        var text = new StringBuilder();
        void Line(string name, object value) => text.Append(name).Append(": ").Append(value).Append('\n');
        var version = typeof(Diagnostics).Assembly.GetName().Version;
        Line("DeskPanel agent", version is null ? "?" : $"{version.Major}.{version.Minor}.{version.Build}");
        Line("Stats format", PcStats.CurrentFormat);
        Line("App versionCode", appVersionCode > 0 ? appVersionCode : "no phone connected since the start");
        Line("Admin", Environment.IsPrivilegedProcess ? "yes" : "no");
        Line("System", Environment.OSVersion.VersionString);
        Line("System language", CultureInfo.InstalledUICulture.Name);
#if WINDOWS
        Line("PawnIO driver", LhmStatsSource.DriverInstalled ? "installed" : "not installed");
#endif
        text.Append('\n');
        foreach (var row in Sensors(stats))
            Line(row.Id, row.Ok ? "ok" : $"not available ({(row.Reason == "noValues" ? "no values" : row.Reason)})");
        if (sources.Count > 0) text.Append('\n');
        foreach (var source in sources)
            Line(source.Name, source.Problem is null ? "ok" : $"{source.Problem} {source.ErrorType}".TrimEnd());
        return text.ToString();
    }
}
