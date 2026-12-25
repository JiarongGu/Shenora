using System.Diagnostics;
using System.Runtime.CompilerServices;
using Shenora.Engine.Update;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Io;

/// <summary>
/// A launch that reached the app itself, and whether the installed launcher gets it. Over real folders and a real stage, with what the machine
/// runs and what is started made up. The launcher's own half is <c>launcher-conformance.mjs</c>'s, and both together, in both shells,
/// <c>dev.mjs consumer new</c>'s.
/// </summary>
public sealed class LaunchTransferTests : IDisposable
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";
    private readonly TempDir _temp = TempDir.Create();
    private readonly List<ProcessStartInfo> _started = [];

    public LaunchTransferTests()
    {
        _temp.WriteFile("Notes" + Exe, "a launcher: \0SHENORA_HANDOVER\0");
        _temp.WriteFile("app/Notes" + Exe, "the app");
        _temp.WriteFile("app/manifest.json", """{"version":"1.0.0","files":[]}""");
        _temp.WriteFile(".update/ready.json", """{"pending":true,"version":"1.1.0","stagedAt":"2026-12-25T09:12:33+00:00"}""");
    }

    public void Dispose()
    {
        LaunchTransfer.Arrived = false;
        Environment.SetEnvironmentVariable(LaunchTransfer.Variable, null);
        _temp.Dispose();
    }

    private string Program(string name = "Notes") => _temp.Combine("app", name + Exe);

    private bool HandOver(string[]? arguments = null, bool sole = true, string? program = null, string[]? others = null, Action<ProcessStartInfo>? start = null) =>
        LaunchTransfer.TryHandOver(
            ShenoraPaths.Resolve(new ShenoraPathsOptions { ExplicitRoot = _temp.Root }), sole, log: null,
            new LaunchTransfer.Launch(program ?? Program(), arguments ?? [], _ => others ?? [], start ?? _started.Add));

    [Fact]
    public void With_a_stage_waiting_the_launcher_gets_the_launch_as_it_was()
    {
        string[] arguments = ["--open", @"C:\My notes\a ""b"" 中文.txt", "", @"ends\"];
        Assert.True(HandOver(arguments));

        var started = Assert.Single(_started);
        Assert.Equal(_temp.Combine("Notes" + Exe), started.FileName);
        Assert.Equal(arguments, started.ArgumentList);
        Assert.Equal($"{Environment.ProcessId}|{Environment.CurrentDirectory}", started.Environment[LaunchTransfer.Variable]);
        // Not the app's folder, which the launcher is about to write in.
        Assert.Equal(_temp.Root, started.WorkingDirectory);
    }

    // The window it names goes with this process, and an app told of one draws none of its own.
    [Fact]
    public void The_startup_screen_this_process_was_started_behind_is_not_passed_on()
    {
        Assert.True(HandOver(["--startup-screen", "123", "a.txt", "--startup-screen=456"]));
        Assert.Equal(["a.txt"], Assert.Single(_started).ArgumentList);
    }

    [Fact]
    public void Nothing_is_handed_over_without_a_verified_stage()
    {
        _temp.WriteFile(".update/ready.json", "half a mar");
        Assert.False(HandOver());
        File.Delete(_temp.Combine(".update", "ready.json"));
        Assert.False(HandOver());
        Assert.Empty(_started);
    }

    // Or a stage the launcher cannot apply would have the two start each other for ever.
    [Fact]
    public void A_launch_that_came_from_the_launcher_starts_the_app()
    {
        Assert.False(HandOver(["--app-root", _temp.Root]));
        LaunchTransfer.Arrived = true;   // one that passes no --app-root
        Assert.False(HandOver());
        Assert.Empty(_started);
    }

    [Fact]
    public void A_launcher_that_does_not_know_the_handover_is_left_alone()
    {
        _temp.WriteFile("Notes" + Exe, "the launcher of 0.25.0");
        Assert.False(HandOver());
        Assert.Empty(_started);
    }

    [Fact]
    public void An_app_that_is_not_installed_under_a_launcher_of_its_name_starts()
    {
        Assert.False(HandOver(program: Program("Other")));                      // no launcher called that
        Assert.False(HandOver(program: _temp.Combine("Notes" + Exe)));          // not in app/
        Assert.False(HandOver(program: _temp.Combine("app-old", "Notes" + Exe)));
        Assert.Empty(_started);
    }

    // Without the scope nobody has asked the others: any of them may be somebody's window. With it, one of this program ends, or waits.
    [Theory]
    [InlineData(false, "Notes", false)]
    [InlineData(true, "Notes", true)]
    [InlineData(false, "tool", false)]
    [InlineData(true, "tool", false)]
    public void An_app_in_use_keeps_the_stage_waiting(bool sole, string other, bool handedOver)
    {
        Assert.Equal(handedOver, HandOver(sole: sole, others: [Program(other)]));
        Assert.Equal(handedOver ? 1 : 0, _started.Count);
    }

    [Fact]
    public void A_launcher_that_does_not_start_costs_the_update_and_not_the_launch() =>
        Assert.False(HandOver(start: _ => throw new System.ComponentModel.Win32Exception(5)));

    [Fact]
    public void Started_again_the_app_is_where_the_launch_was_and_passes_nothing_on()
    {
        var was = Environment.CurrentDirectory;
        try
        {
            Environment.SetEnvironmentVariable(LaunchTransfer.Variable, $"1234|{_temp.Combine("app")}");
            ShenoraApplication.CreateBuilder(["notes.txt"]);
            Assert.Equal(_temp.Combine("app"), Environment.CurrentDirectory);
            Assert.True(LaunchTransfer.Arrived);
            Assert.Null(Environment.GetEnvironmentVariable(LaunchTransfer.Variable));

            // The folder went meanwhile.
            Environment.SetEnvironmentVariable(LaunchTransfer.Variable, $"1234|{_temp.Combine("gone")}");
            ShenoraApplication.CreateBuilder();
            Assert.Equal(_temp.Combine("app"), Environment.CurrentDirectory);
        }
        finally { Environment.CurrentDirectory = was; }
    }

    [Fact]
    public void The_programs_other_processes_run_from_a_folder_are_found()
    {
        var tool = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "PING.EXE") : "/bin/sleep";
        var copy = _temp.Combine("app", Path.GetFileName(tool));
        File.Copy(tool, copy);
        Assert.Empty(LaunchTransfer.ProgramsIn(_temp.Combine("app")));
        using var running = Process.Start(new ProcessStartInfo(copy, OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60") { CreateNoWindow = true })!;
        try
        {
            Assert.Equal([copy], LaunchTransfer.ProgramsIn(_temp.Combine("app")), StringComparer.OrdinalIgnoreCase);
            Assert.Empty(LaunchTransfer.ProgramsIn(_temp.Combine("ap")));
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
    }

    // The app looks for the name in the launcher's file, so a launcher that called it otherwise would never be handed anything.
    [Fact]
    public void The_launcher_reads_the_variable_the_app_writes() =>
        Assert.Contains($"kHandover[] = \"{LaunchTransfer.Variable}\"", File.ReadAllText(Path.Combine(Here(), "..", "..", "..", "src", "Shenora.Launcher", "include", "shenora", "platform.hpp")));

    private static string Here([CallerFilePath] string here = "") => Path.GetDirectoryName(here)!;
}
