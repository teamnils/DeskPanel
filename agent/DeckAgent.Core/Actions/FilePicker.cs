namespace DeckAgent.Core.Actions;

/// <summary>
/// "Browse..." for the editor. The dialog runs in a helper process without admin rights:
/// an elevated file dialog would let anything started from it run elevated.
/// </summary>
public static class FilePicker
{
    public const string Switch = "--pick-file";

    private static readonly Lock Gate = new();
    private static string? _open; // result file of the dialog that is currently shown
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    public static async Task<string?> PickAsync(CancellationToken ct = default)
    {
        var result = Path.Combine(Path.GetTempPath(), $"deskpanel-pick-{Guid.NewGuid():N}.txt");
        lock (Gate)
        {
            // A forgotten or hidden dialog must not block the next one: close it.
            if (_open is not null) Cancel(_open);
            _open = result;
        }
        UserLauncher.StartSelf(Switch, result);
        var deadline = DateTime.UtcNow + Limit;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, ct);
            if (!File.Exists(result)) continue;
            var path = await File.ReadAllTextAsync(result, ct);
            File.Delete(result);
            return path.Length is > 0 and < 1000 ? path : null;
        }
        return null;
    }

    internal static void Cancel(string resultFile) => File.WriteAllText(resultFile + ".cancel", "");

    /// <summary>The helper side. Must run on an STA thread.</summary>
    public static int RunHelper(string resultFile)
    {
        if (Environment.IsPrivilegedProcess) return 2;
        using var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen };
        owner.Show();
        owner.Activate();
        using var dialog = new OpenFileDialog
        {
            Title = Lang.T("Programm oder Datei wählen"),
            Filter = "Programme (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|Alle Dateien (*.*)|*.*",
            DereferenceLinks = false,
        };
        // Windows does not give a process started by the elevated agent the foreground by itself.
        // The timer runs inside the dialog's message loop: bring it to the front, and close it on request.
        var started = DateTime.UtcNow;
        var fronted = 0;
        using var timer = new System.Windows.Forms.Timer { Interval = 150 };
        timer.Tick += (_, _) =>
        {
            var popup = GetLastActivePopup(owner.Handle);
            if (popup == owner.Handle) return;
            if (File.Exists(resultFile + ".cancel") || DateTime.UtcNow - started > Limit)
            {
                PostMessageW(popup, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            if (fronted++ >= 5) return; // a few tries, then leave the user's focus alone
            SetWindowPos(popup, -1 /* topmost */, 0, 0, 0, 0, 0x0001 | 0x0002 /* keep size and place */);
            ProgramToggle.Activate(popup);
        };
        timer.Start();
        var path = dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileName : "";
        timer.Stop();
        File.Delete(resultFile + ".cancel");
        // Write then rename, so the agent never reads half a path.
        File.WriteAllText(resultFile + ".tmp", path);
        File.Move(resultFile + ".tmp", resultFile, overwrite: true);
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
