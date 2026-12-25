using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Shenora;

namespace Notes;

/// <summary>
/// What no app has, and this one only for its driver (devtools/scripts/consumer.mjs): a log where it has no output of the
/// driver's, and what others do to an app from outside, done to this process's own windows and processes and nobody else's.
/// </summary>
internal static class Driven
{
    private static readonly TaskCompletionSource<string> Launched = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Start(CommandLine line)
    {
        // Started by the launcher, or by itself, it has no pipe of the driver's: a file per process, in the order they began.
        if (Environment.GetEnvironmentVariable("CONSUMER_LOGS") is { Length: > 0 } folder)
            Console.SetOut(new StreamWriter(Path.Combine(folder, $"{DateTime.UtcNow.Ticks}-{Environment.ProcessId}.log")) { AutoFlush = true });
        // Which kit runs, on whose .NET, and whether a startup screen was up before it: what its page cannot see.
        Console.WriteLine("CONSUMER: host " + JsonSerializer.Serialize(new
        {
            kit = typeof(ShenoraApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0],
            runtime = RuntimeEnvironment.GetRuntimeDirectory(),
            startupScreen = line.Has("--startup-screen"),
        }));
        if (line.Has("--closed-at-once") && OperatingSystem.IsWindows()) InTheBackground(CloseAsAPerson);
    }

    /// <summary>The app's own start, on the Chromium shell.</summary>
    public static void Starting(CommandLine line)
    {
        if (line.Has("--start-fails")) throw new InvalidOperationException("CONSUMER: the app's own start failed");
        if (line.Has("--closed-at-once") && !OperatingSystem.IsWindows()) TellToEnd();
    }

    /// <summary>A later launch handed itself to this one.</summary>
    public static void Activated(IReadOnlyList<string> arguments)
    {
        Console.WriteLine($"CONSUMER: activated {string.Join(' ', arguments)}");
        Launched.TrySetResult("");
    }

    /// <summary>The page has used the app: what happens to it now, if anything does. True when the page is to leave it open.</summary>
    public static async Task<bool> PageIsDoneAsync(CommandLine line)
    {
        if (line.Has("--until-launched-again")) await Launched.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (line.Has("--session-ends"))
        {
            InTheBackground(OperatingSystem.IsWindows() ? EndTheSession : TellToEnd);
            return true;
        }
        if (line.Has("--browser-dies") && !_browserDied)
        {
            _browserDied = true;
            InTheBackground(EndTheBrowser);
            return true;
        }
        return false;
    }

    private static bool _browserDied;

    private static void InTheBackground(Action work) => new Thread(() => work()) { IsBackground = true }.Start();

    // The title bar's X as soon as there is one: what its button sends, posted.
    private static void CloseAsAPerson()
    {
        nint window;
        while ((window = Windows().FirstOrDefault(IsNotes)) == 0) Thread.Sleep(5);
        PostMessageW(window, WM_SYSCOMMAND, SC_CLOSE, 0);
        Console.WriteLine("CONSUMER: a person closed it");

        static bool IsNotes(nint window)
        {
            var title = new StringBuilder(16);
            return IsWindowVisible(window) && GetWindowTextW(window, title, 16) > 0 && title.ToString() == "Notes";
        }
    }

    // What the update launcher, a session or service manager and `kill` send on Linux and macOS.
    private static void TellToEnd()
    {
        kill(Environment.ProcessId, SIGTERM);
        Console.WriteLine("CONSUMER: told to end");
    }

    [DllImport("libc")] private static extern int kill(int process, int signal);
    private const int SIGTERM = 15;

    // What an installer's Restart Manager and a log-off send: every top-level window is asked, then every one is told. Once the
    // last has answered, Windows may end the process.
    private static void EndTheSession()
    {
        var windows = Windows();
        foreach (var window in windows) SendMessageTimeoutW(window, WM_QUERYENDSESSION, 0, ENDSESSION_CLOSEAPP, SMTO_ABORTIFHUNG, 30_000, out _);
        foreach (var window in windows)
        {
            SendMessageTimeoutW(window, WM_ENDSESSION, 1, ENDSESSION_CLOSEAPP, SMTO_ABORTIFHUNG, 30_000, out _);
            Console.WriteLine("CONSUMER: told of the session's end");   // each, for the app may be gone before the last is
        }
    }

    // WebView2's browser process, which this process started: a crash, a driver's fault, the Task Manager. It is there, since the
    // page is; looked for until it is found, for a scanner may refuse a look at it.
    private static void EndTheBrowser()
    {
        for (; ; Thread.Sleep(50))
        {
            foreach (var process in Process.GetProcessesByName("msedgewebview2"))
            {
                using (process)
                {
                    if (ParentOf(process.Id) != Environment.ProcessId) continue;
                    process.Kill();
                    Console.WriteLine("CONSUMER: its browser process ended");
                    return;
                }
            }
        }
    }

    // 0 for one that cannot be asked: gone meanwhile, or another user's.
    private static int ParentOf(int id)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, id);
        if (process == 0) return 0;
        var information = new nint[6];   // PROCESS_BASIC_INFORMATION, whose last member is the parent's id
        var asked = NtQueryInformationProcess(process, 0, information, information.Length * nint.Size, out _) == 0;
        CloseHandle(process);
        return asked ? (int)information[5] : 0;
    }

    private static List<nint> Windows()
    {
        var windows = new List<nint>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId) windows.Add(window);
            return true;
        }, 0);
        return windows;
    }

    private const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_SYSCOMMAND = 0x0112, SMTO_ABORTIFHUNG = 0x0002,
        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const nint SC_CLOSE = 0xF060, ENDSESSION_CLOSEAPP = 0x1;

    private delegate bool EachWindow(nint window, nint state);
    [DllImport("user32")] private static extern bool EnumWindows(EachWindow each, nint state);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder text, int size);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint w, nint l);
    [DllImport("user32")] private static extern nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint milliseconds, out nint result);
    [DllImport("kernel32")] private static extern nint OpenProcess(uint access, bool inherit, int process);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("ntdll")] private static extern int NtQueryInformationProcess(nint process, int what, nint[] information, int size, out int needed);
}
