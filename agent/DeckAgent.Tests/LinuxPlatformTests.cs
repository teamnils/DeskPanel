using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Platform;

namespace DeckAgent.Tests;

/// <summary>The pure parts of the Linux platform layer; they run on any OS.</summary>
public class LinuxPlatformTests
{
    [Fact]
    public void DataDirFollowsXdgAndFallsBackToDotConfig()
    {
        Assert.Equal(Path.Combine("/x/cfg", "deskpanel"), PlatformPaths.LinuxDataDir("/x/cfg", "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".config", "deskpanel"), PlatformPaths.LinuxDataDir("", "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".config", "deskpanel"), PlatformPaths.LinuxDataDir("relative/path", "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".config", "autostart", "deskpanel.desktop"), PlatformPaths.AutostartFile("", "/home/u"));
    }

    [Fact]
    public void PluginsFolderStaysNextToTheConfig() =>
        Assert.Equal(Path.Combine("d", "plugins"), PlatformPaths.PluginsDir("d"));

    [Theory]
    [InlineData("Volume: front-left: 32768 /  50% / -18.06 dB,   front-right: 32768 /  50% / -18.06 dB", 50)]
    [InlineData("Volume: mono: 65536 / 100% / 0.00 dB", 100)]
    [InlineData("Volume: front-left: 70000 / 107% / 1.0 dB", 100)]
    public void PactlVolumeIsRead(string output, int expected) => Assert.Equal(expected, LinuxParsers.PactlVolume(output));

    [Fact]
    public void PactlVolumeWithoutPercentIsNull() => Assert.Null(LinuxParsers.PactlVolume("garbage"));

    [Theory]
    [InlineData("Mute: yes\n", true)]
    [InlineData("Mute: no\n", false)]
    [InlineData("Stumm: ja\n", true)]
    [InlineData("nothing", null)]
    public void PactlMuteIsRead(string output, bool? expected) => Assert.Equal(expected, LinuxParsers.PactlMute(output));

    [Fact]
    public void OnlyRealMicrophonesAreListed()
    {
        const string output = "1\talsa_output.pci.analog-stereo.monitor\tPipeWire\ts16le\tIDLE\n2\talsa_input.usb-Mic.mono\tPipeWire\ts16le\tIDLE\n";
        Assert.Equal([("alsa_input.usb-Mic.mono", "alsa_input.usb-Mic.mono")], LinuxParsers.PactlSources(output));
    }

    [Theory]
    [InlineData("ctrl+shift+esc", "ctrl+shift+Escape")]
    [InlineData("alt+f4", "alt+F4")]
    [InlineData("win+d", "super+d")]
    [InlineData("ctrl+pagedown", "ctrl+Next")]
    [InlineData("ctrl+a", "ctrl+a")]
    public void HotkeysBecomeXdotoolChords(string combo, string expected) =>
        Assert.Equal(expected, LinuxParsers.XdotoolChord(HotkeyParser.Parse(combo)));

    [Fact]
    public void MediaAndVolumeKeysHaveXf86Names()
    {
        Assert.Equal("XF86AudioPlay", LinuxParsers.XdotoolKey(InputSender.MediaPlayPause));
        Assert.Equal("XF86AudioNext", LinuxParsers.XdotoolKey(InputSender.MediaNext));
        Assert.Equal("XF86AudioMute", LinuxParsers.XdotoolKey(InputSender.VolumeMute));
        Assert.Equal("XF86AudioRaiseVolume", LinuxParsers.XdotoolKey(InputSender.VolumeUp));
    }

    [Fact]
    public void UnknownKeyIsRejected() => Assert.Throws<FormatException>(() => LinuxParsers.XdotoolKey(new Key(0xFF)));

    [Fact]
    public void CpuLoadFromProcStat()
    {
        // 100 ticks passed, 25 of them idle
        var load = LinuxParsers.CpuLoad("cpu  100 0 100 700 0 0 0 0", "cpu  150 0 125 725 50 0 0 0");
        Assert.Equal(50f, load!.Value, 1);
        Assert.Null(LinuxParsers.CpuLoad("cpu  1 0 1 1 0", "cpu  1 0 1 1 0"));
    }

    [Fact]
    public void MeminfoGivesUsedAndTotalGb()
    {
        var m = LinuxParsers.Meminfo("MemTotal:       16777216 kB\nMemFree: 1 kB\nMemAvailable:    8388608 kB\n");
        Assert.Equal(16f, m!.Value.Total, 2);
        Assert.Equal(8f, m.Value.Used, 2);
        Assert.Null(LinuxParsers.Meminfo("nothing"));
    }

    [Fact]
    public void DesktopEntryHasExecAndAutostartFlag()
    {
        var text = LinuxParsers.DesktopEntry("/opt/DeskPanel.AppImage");
        Assert.Contains("Exec=/opt/DeskPanel.AppImage\n", text);
        Assert.StartsWith("[Desktop Entry]\n", text);
    }

    [Fact]
    public void AutostartEntryIsWrittenAndRemoved()
    {
        var file = Path.Combine(Path.GetTempPath(), "dp-test-" + Guid.NewGuid().ToString("N"), "autostart", "deskpanel.desktop");
        try
        {
            Autostart.Enable("deskpanel", file);
            Assert.True(File.Exists(file));
            Autostart.Disable(file);
            Assert.False(File.Exists(file));
            Autostart.Disable(file); // twice is fine
        }
        finally { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(file))!, true); }
    }

    [Fact]
    public void DefaultEditorPrefersTheFirstInstalledOne()
    {
        Assert.Equal("gedit", LinuxParsers.DefaultTextEditor(p => p is "gedit" or "kate"));
        Assert.Equal("xdg-open", LinuxParsers.DefaultTextEditor(_ => false));
    }

    [Fact]
    public void UnsupportedFeaturesSayWindowsOnly()
    {
        Assert.Equal("Virtual display: Vorerst nur unter Windows", Unsupported.Feature("Virtual display").Message);
        try
        {
            Lang.Force("en");
            Assert.Equal("Virtual display: Windows only for now", Unsupported.Feature("Virtual display").Message);
        }
        finally { Lang.Force("de"); }
    }
}
