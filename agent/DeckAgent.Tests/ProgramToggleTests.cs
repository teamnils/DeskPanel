using System.Windows.Forms;
using DeckAgent.Core.Actions;

namespace DeckAgent.Tests;

public class ProgramToggleTests
{
    [Fact]
    public void Starts_activates_or_minimizes()
    {
        Assert.Equal(ProgramToggle.Step.Start, ProgramToggle.Decide([], false));
        Assert.Equal(ProgramToggle.Step.Start, ProgramToggle.Decide([], true)); // tray only
        Assert.Equal(ProgramToggle.Step.Activate, ProgramToggle.Decide([1, 2], false));
        Assert.Equal(ProgramToggle.Step.Minimize, ProgramToggle.Decide([1, 2], true));
        Assert.Equal("notepad.exe", Path.GetFileName(ProgramToggle.Resolve("notepad.exe")));
        Assert.True(Path.IsPathRooted(ProgramToggle.Resolve("notepad.exe")));
    }

    [Fact]
    public void Finds_minimizes_and_restores_a_real_window()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new Form { Text = "DeskPanel toggle test", ShowInTaskbar = true, Width = 200, Height = 80 };
                form.Show();
                Application.DoEvents();
                var windows = ProgramToggle.Windows(new HashSet<int> { Environment.ProcessId });
                Assert.Contains(form.Handle, windows);
                ProgramToggle.Minimize([form.Handle]);
                Application.DoEvents();
                Assert.True(ProgramToggle.IsMinimized(form.Handle));
                Assert.Contains(form.Handle, ProgramToggle.Windows(new HashSet<int> { Environment.ProcessId }));
                ProgramToggle.Activate(form.Handle);
                Application.DoEvents();
                Assert.False(ProgramToggle.IsMinimized(form.Handle));
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}
