using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Shenora.Core.Shell;
using Shenora.Engine.Files;

namespace Shenora.Engine.Update;

/// <summary>
/// A launch that reached the app itself (a taskbar pin, a file association), handed to the install's launcher because a staged update waits:
/// the launcher applies it, and starts the app again with this launch's arguments, in its working directory. Both desktop shells ask before
/// they start the app; a runner of your own asks once it knows that no other instance takes the launch.
/// <para>
/// The launcher is the file above <c>app/</c> with this program's name, as <c>Shenora.Launcher</c>'s release lays it out. The design is in
/// <c>docs/design/update.md</c>.
/// </para>
/// </summary>
public static class LaunchTransfer
{
    /// <summary>The variable the launch travels in: <c>&lt;this process&gt;|&lt;the working directory&gt;</c>. The launcher's <c>kHandover</c>.</summary>
    internal const string Variable = "SHENORA_HANDOVER";

    // A program beside the app that ends with it (Chromium's subprocesses) gets this long to be gone.
    private static readonly TimeSpan OthersLeaving = TimeSpan.FromSeconds(2);

    /// <summary>This process was started by a launcher that was handed the launch: it starts the app, whatever still waits.</summary>
    internal static bool Arrived { get; set; }

    /// <summary>Take the launch over from the process that handed it to the launcher: back into its working directory, which a relative path
    /// among the arguments is meant from. The variable goes, or whatever the app starts would seem handed over too.</summary>
    internal static void Arrive()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } from) return;
        Environment.SetEnvironmentVariable(Variable, null);
        Arrived = true;
        try
        {
            Environment.CurrentDirectory = from[(from.IndexOf('|') + 1)..];
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Gone, or no longer this user's: the app runs where the launcher put it.
        }
    }

    /// <summary>
    /// Hand this launch over, if there is a verified stage and nobody uses the app. True: the launcher has it, so exit without starting
    /// anything. False: start as ever. Never throws, and closes nothing.
    /// <para>
    /// False as well for a launch that came from the launcher (<see cref="AppRootArgument.Flag"/>), and where the installed launcher is older
    /// than this: an update never replaces it, and it would close an instance that is in use. There the stage waits for a start by the launcher.
    /// </para>
    /// </summary>
    /// <param name="paths">The app's layout; its root is the install.</param>
    /// <param name="soleInstance">Whether this launch holds the install's single-instance scope. Another process of this program is then one that
    /// ends, or a later launch that will ask in its turn, and not an app in use. Without it, any process from the app's folder is.</param>
    /// <param name="log">Where it says what it did with a stage.</param>
    public static bool TryHandOver(ShenoraPaths paths, bool soleInstance, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return TryHandOver(paths, soleInstance, log, new Launch(Environment.ProcessPath, Environment.GetCommandLineArgs()[1..], ProgramsIn, Start));
    }

    /// <summary>Tests: the program and its arguments, the programs other processes run from a folder, and what starts the launcher.</summary>
    internal sealed record Launch(string? Program, string[] Arguments, Func<string, IReadOnlyList<string>> ProgramsIn, Action<ProcessStartInfo> Start);

    internal static bool TryHandOver(ShenoraPaths paths, bool soleInstance, ILogger? log, Launch launch)
    {
        try
        {
            if (Arrived || AppRootArgument.Resolve(launch.Arguments, string.Empty).Length > 0) return false;
            var app = Path.Combine(paths.RootDir, "app");
            if (launch.Program is not { } program || LauncherOf(paths.RootDir, app, program) is not { } launcher) return false;
            var stage = new UpdateStage(new UpdateStageOptions { Root = Path.Combine(paths.RootDir, ".update"), Log = log });
            if (stage.GetStatus() is not { Pending: true } staged) return false;

            if (File.ReadAllBytes(launcher).AsSpan().IndexOf("SHENORA_HANDOVER"u8) < 0)
            {
                AppCallback.Log(log, () => $"[Shenora.Engine.Update] {staged.Version} is staged, and waits for a start by the launcher: the installed one is "
                    + "too old to be handed a launch", LogLevel.Information);
                return false;
            }
            if (InUse(app, program, launcher, soleInstance, launch.ProgramsIn))
            {
                AppCallback.Log(log, () => $"[Shenora.Engine.Update] {staged.Version} is staged, and waits: the app is in use", LogLevel.Information);
                return false;
            }

            var start = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = paths.RootDir };
            foreach (var argument in WithoutScreen(launch.Arguments)) start.ArgumentList.Add(argument);
            start.Environment[Variable] = $"{Environment.ProcessId}|{Environment.CurrentDirectory}";
            launch.Start(start);
            AppCallback.Log(log, () => $"[Shenora.Engine.Update] {staged.Version} is staged: the launcher applies it, and has this launch", LogLevel.Information);
            return true;
        }
        catch (Exception ex)
        {
            AppCallback.Log(log, () => "[Shenora.Engine.Update] This launch could not be handed to the launcher; the app starts, and the stage waits",
                LogLevel.Warning, ex);
            return false;
        }
    }

    private static string? LauncherOf(string root, string app, string program)
    {
        if (!PathClaims.IsContained(app, program)) return null;
        var name = Path.GetFileName(program);
        // Behind its startup screen a Linux app is <App>.App, and <App> is the starter that shows it (D103).
        if (!OperatingSystem.IsWindows() && name.EndsWith(".App", StringComparison.Ordinal)) name = name[..^4];
        var launcher = Path.Combine(root, name);
        return File.Exists(launcher) ? launcher : null;
    }

    private static bool InUse(string app, string program, string launcher, bool soleInstance, Func<string, IReadOnlyList<string>> programsIn)
    {
        var (own, starter) = (Path.GetFileName(program), Path.GetFileName(launcher));
        bool Counts(string other)
        {
            var name = Path.GetFileName(other);
            // A starter is there for as long as its app is, and this launch's own is among them.
            if (string.Equals(name, starter, PathComparison.ForPaths) && !string.Equals(own, starter, PathComparison.ForPaths)) return false;
            return !(soleInstance && string.Equals(name, own, PathComparison.ForPaths));
        }
        for (var began = Stopwatch.GetTimestamp(); ;)
        {
            if (!programsIn(app).Any(Counts)) return false;
            if (!soleInstance || Stopwatch.GetElapsedTime(began) >= OthersLeaving) return true;
            Thread.Sleep(100);
        }
    }

    // The startup screen this process was started behind (D103) ends with it, and the next one has its own.
    private static IEnumerable<string> WithoutScreen(string[] arguments)
    {
        for (var i = 0; i < arguments.Length; i++)
        {
            if (string.Equals(arguments[i], StartupScreen.Flag, StringComparison.OrdinalIgnoreCase)) i++;
            else if (!arguments[i].StartsWith(StartupScreen.Flag + "=", StringComparison.OrdinalIgnoreCase)) yield return arguments[i];
        }
    }

    private static void Start(ProcessStartInfo launcher)
    {
        // This launch may take the foreground, and what comes after it only when told.
        if (OperatingSystem.IsWindows()) _ = AllowSetForegroundWindow(-1);
        Process.Start(launcher)?.Dispose();
    }

    /// <summary>The programs other processes run from <paramref name="folder"/>. One this user may not ask about is not among them, nor can the
    /// launcher see it.</summary>
    internal static IReadOnlyList<string> ProgramsIn(string folder)
    {
        var programs = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id != Environment.ProcessId && ProgramOf(process.Id) is { } program && PathClaims.IsContained(folder, program))
                    programs.Add(program);
            }
        }
        return programs;
    }

    // Not Process.MainModule: on Windows it asks for more rights than the name of the program needs, and throws without them.
    private static string? ProgramOf(int process)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { return new FileInfo($"/proc/{process}/exe").LinkTarget; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, 0, process);
        if (handle == 0) return null;
        try
        {
            var name = new char[32 * 1024];
            var length = name.Length;
            return QueryFullProcessImageNameW(handle, 0, name, ref length) != 0 ? new string(name, 0, length) : null;
        }
        finally { _ = CloseHandle(handle); }
    }

    [DllImport("kernel32")] private static extern nint OpenProcess(uint access, int inherit, int process);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] name, ref int length);
    [DllImport("kernel32")] private static extern int CloseHandle(nint handle);
    [DllImport("user32")] private static extern int AllowSetForegroundWindow(int process);
}
