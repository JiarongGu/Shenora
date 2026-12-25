using System.Diagnostics;
using System.Runtime.InteropServices;
using Shenora.Chromium.Host;

namespace Shenora.Tests.Linux;

/// <summary>
/// An app told to end by another program, as the update launcher, a session manager and <c>kill</c> tell it: on real CEF, which takes the
/// signals for itself as it starts and on <c>SIGTERM</c> ended the process with none of the app's stop hooks run.
/// </summary>
public class LinuxEndRequestsTests
{
    [DllImport("libc")] private static extern int kill(int process, int signal);
    private const int SIGHUP = 1, SIGINT = 2, SIGTERM = 15;

    // The sample behind its starter too: the signal goes to the process a service manager or the launcher knows, which passes it on.
    [Theory]
    [InlineData("SHENORA_LINUX_SAMPLE", SIGTERM)]
    [InlineData("SHENORA_LINUX_SAMPLE", SIGINT)]
    [InlineData("SHENORA_LINUX_SAMPLE", SIGHUP)]
    [InlineData("SHENORA_LINUX_SCREEN_SAMPLE", SIGTERM)]
    public async Task Told_to_end_the_app_keeps_its_windows_place_runs_its_stop_hooks_and_ends_by_itself(string sample, int signal)
    {
        var root = Directory.CreateTempSubdirectory("shenora-end-").FullName;
        try
        {
            using var run = new LinuxWebPanelTests.PanelRun(Environment.GetEnvironmentVariable(sample), new Dictionary<string, string>(), root);
            await run.WindowAsync();
            var place = Path.Combine(root, "data", "config", "window-state.json");
            Assert.False(File.Exists(place));

            var asked = Stopwatch.StartNew();
            Assert.Equal(0, kill(run.Id, signal));
            await run.ExitsAsync();

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("Shenora.Sample.Chromium: stopped", run.Output());
            Assert.True(File.Exists(place), $"the window's place was not saved ({place}):{Environment.NewLine}{run.Describe()}");
            // The update launcher ends an app by force after 10 s.
            Assert.True(asked.Elapsed < TimeSpan.FromSeconds(10), $"it took {asked.Elapsed}");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_signals_are_taken_once_and_the_app_ends_once_however_often_it_is_asked()
    {
        var requests = new PosixEndRequests();
        var taken = new List<PosixSignal>();
        Action<PosixSignal>? ask = null;
        IDisposable Hold(PosixSignal signal, Action<PosixSignal> asked) { taken.Add(signal); ask = asked; return Stream.Null; }

        requests.Take(Hold);
        requests.Take(Hold);
        Assert.Equal([PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP], taken);

        var ends = new List<PosixSignal>();
        Assert.False(requests.AskedOr(ends.Add));
        ask!(PosixSignal.SIGINT);   // Ctrl+C reaches the app from the terminal, and from its starter again
        ask(PosixSignal.SIGINT);
        ask(PosixSignal.SIGTERM);
        Assert.Equal([PosixSignal.SIGINT], ends);
    }

    [Fact]
    public void An_app_asked_to_end_before_it_began_is_told_so_and_not_ended_again()
    {
        var requests = new PosixEndRequests();
        Action<PosixSignal>? ask = null;
        requests.Take((_, asked) => { ask = asked; return Stream.Null; });
        ask!(PosixSignal.SIGTERM);
        Assert.True(requests.AskedOr(_ => Assert.Fail("it had not begun")));
        ask(PosixSignal.SIGTERM);
    }
}
