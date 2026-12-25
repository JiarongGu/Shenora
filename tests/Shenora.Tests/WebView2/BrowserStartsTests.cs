using System.Diagnostics;
using System.Runtime.InteropServices;
using Shenora.Windows;

namespace Shenora.Tests.WebView2;

/// <summary>
/// WebView2 makes its browser process suspended and lets it run a moment later, from a thread of the app's process: an app that
/// ended between the two left it behind for good. <c>ping</c> stands in for that process, made the same way. The real one is
/// the consumer's to show (<c>dev.mjs consumer webview2</c>).
/// </summary>
public class BrowserStartsTests
{
    private const string Image = "ping.exe";
    private static readonly TimeSpan NoGrace = TimeSpan.Zero;

    [Fact]
    public void A_process_still_being_started_is_waited_for_and_left_to_run()
    {
        using var child = new Suspended();
        var resumed = Task.Run(async () => { await Task.Delay(400); child.Resume(); return Stopwatch.GetTimestamp(); });

        BrowserStarts.Settle(Image, NoGrace, TimeSpan.FromSeconds(20));

        Assert.True(resumed.IsCompleted, "it did not wait for the process to be let go");
        Assert.False(child.Process.HasExited, "it ended a process that runs");
    }

    [Fact]
    public void One_that_nobody_lets_run_is_ended()
    {
        using var child = new Suspended();

        BrowserStarts.Settle(Image, NoGrace, TimeSpan.FromMilliseconds(300));

        Assert.True(child.Process.WaitForExit(5000), "a process nobody is left to start stayed behind");
    }

    [Fact]
    public void A_running_one_costs_nothing()
    {
        using var child = new Suspended();
        child.Resume();
        var clock = Stopwatch.StartNew();

        BrowserStarts.Settle(Image, NoGrace, TimeSpan.FromSeconds(20));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"it waited {clock.Elapsed} for a process that was already running");
        Assert.False(child.Process.HasExited);
    }

    // Another app's, or another one's of this machine: none of this process's business.
    [Fact]
    public void A_process_of_another_name_is_left_alone()
    {
        using var child = new Suspended();

        BrowserStarts.Settle("msedgewebview2.exe", NoGrace, TimeSpan.FromMilliseconds(100));

        Assert.False(child.Process.HasExited);
    }

    // The browser process is asked for on a thread of WebView2's own, and may not be there yet as the app ends.
    [Fact]
    public void One_that_comes_within_the_grace_is_waited_for_too()
    {
        Suspended? child = null;
        var made = Task.Run(async () => { await Task.Delay(150); child = new Suspended(); await Task.Delay(300); child.Resume(); });

        BrowserStarts.Settle(Image, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20));

        using (child)
        {
            Assert.True(made.IsCompleted, "it left before the process was made, or before it was let go");
            Assert.False(child!.Process.HasExited);
        }
    }

    private sealed class Suspended : IDisposable
    {
        private const uint CREATE_SUSPENDED = 0x4, CREATE_NO_WINDOW = 0x08000000;
        private readonly PROCESS_INFORMATION _made;

        public Suspended()
        {
            var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            var line = Path.Combine(Environment.SystemDirectory, "PING.EXE") + " -n 60 127.0.0.1";
            if (!CreateProcessW(null, new System.Text.StringBuilder(line), 0, 0, false, CREATE_SUSPENDED | CREATE_NO_WINDOW, 0, null, ref startup, out _made))
                throw new System.ComponentModel.Win32Exception();
            Process = Process.GetProcessById(_made.dwProcessId);
            _ = Process.Handle;
        }

        public Process Process { get; }

        public void Resume() => ResumeThread(_made.hThread);

        public void Dispose()
        {
            try { Process.Kill(); } catch (InvalidOperationException) { /* ended */ }
            Process.Dispose();
            CloseHandle(_made.hThread);
            CloseHandle(_made.hProcess);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, System.Text.StringBuilder line, nint process, nint thread, bool inherit, uint flags,
        nint environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION made);
    [DllImport("kernel32")] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
