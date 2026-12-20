using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DeckAgent.Core;

namespace DeckAgent.Tests;

/// <summary>Needs the real desktop: shows a white window for a few seconds, on the virtual display if there
/// is one (which is then also the mirror's default source). Nothing is clicked.</summary>
public class MirrorPrivacyTests
{
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    private static (Form Form, Thread Thread) Show(string title, Point at)
    {
        Form? form = null;
        using var shown = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            form = new Form
            {
                Text = title, StartPosition = FormStartPosition.Manual, Location = at,
                Size = new Size(600, 400), BackColor = Color.White, TopMost = true, ShowInTaskbar = false,
            };
            form.Shown += (_, _) =>
            {
                // A test runner is not the foreground program: without this another always-on-top window stays in front.
                SetWindowPos(form.Handle, new IntPtr(-1) /* topmost */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* no size, move, activation */);
                shown.Set();
            };
            Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        shown.Wait(TimeSpan.FromSeconds(10));
        return (form!, thread);
    }

    [Theory]
    [InlineData("Harmless test window", false)]
    [InlineData("DeskPanel Editor - test", true)]
    public async Task The_editor_is_blacked_out_and_takes_no_input(string title, bool secret)
    {
        SetProcessDPIAware();
        Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", "1");
        var logDir = Path.Combine(Path.GetTempPath(), $"deskpanel-privacy-{Guid.NewGuid():N}");
        // The monitor that is not the primary one, so that the user's own windows are not in the way.
        var screen = (Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen!).Bounds;
        var (form, thread) = Show(title, new Point(screen.X + 100, screen.Y + 100));
        try
        {
            Log.Init(logDir);
            await using var rig = new PluginRig("spiegel");
            string? picture = null;
            bool? touch = null;
            rig.Plugins.PageData += (_, data) => { picture = data["jpg"]?.ToString() ?? picture; touch = (bool?)data["touch"]; };
            await rig.StartAsync("spiegel", new() { ["source"] = "auto" });
            Assert.True((await rig.Plugins.TestAsync("spiegel", default)).Ok);
            const string page = "plugin:spiegel:main";
            rig.Plugins.PageOpen(page, true);
            await Task.Delay(1500);
            picture = null;
            await PluginRig.Until(() => picture is not null, "picture");

            using var image = new Bitmap(new MemoryStream(Convert.FromBase64String(picture!)));
            Assert.Equal((double)screen.Width / screen.Height, (double)image.Width / image.Height, 0.02); // the expected screen
            var pixel = image.GetPixel(400 * image.Width / screen.Width, 300 * image.Height / screen.Height);
            if (secret) Assert.True(pixel.R < 40 && pixel.G < 40 && pixel.B < 40, $"editor visible: {pixel}");
            else Assert.True(pixel.R > 200 && pixel.G > 200 && pixel.B > 200, $"control window not seen: {pixel}");

            await rig.Plugins.RunPageActionAsync(page, "touch", default);
            await PluginRig.Until(() => touch == true, "touch on");
            rig.Plugins.RunPageInput(page, "tap", 400.0 / (screen.Width - 1), 300.0 / (screen.Height - 1), 0);
            string Logged() => string.Concat(Directory.GetFiles(logDir, "*", SearchOption.AllDirectories).Select(f =>
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return new StreamReader(stream).ReadToEnd();
            }));
            var expected = secret ? "input blocked tap" : "input tap";
            await PluginRig.Until(() => Logged().Contains(expected), expected);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", null);
            form.Invoke(form.Close);
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
