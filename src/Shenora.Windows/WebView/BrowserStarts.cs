using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Shenora.Windows;

/// <summary>
/// The WebView2 browser processes this process has asked for and not seen run, settled as it exits.
/// <para>
/// 🔴 WebView2 makes its browser process SUSPENDED, works on it from a thread of the app's own process, and only then lets it
/// run. An app that ends in between leaves it so, for good: a <c>msedgewebview2.exe</c> with no CPU time that nothing ends,
/// whose working directory is the app's folder, which then cannot be moved or removed. Closing the window of an app that is
/// only starting is enough, and an executable Windows has not seen before, as after an update, makes the moment long: 40 of
/// 40 such starts left one (measured, WebView2 159, with a virus scanner on).
/// </para>
/// </summary>
internal static class BrowserStarts
{
    private const string Browser = "msedgewebview2.exe";

    // How long after the app is done a browser process asked for before may still turn up, and how long one that is there may
    // take to be let go: past that, nothing is left that would.
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(500), AtMost = TimeSpan.FromSeconds(10);

    private static int _hooked;
    private static int _unfinished;

    /// <summary>A browser is about to be asked for. Pair it with <see cref="Finished"/> once there is one: a start that fails or
    /// is cut short has no such moment, and is what the exit waits for.</summary>
    public static void Began()
    {
        // The process's exit, not a runner's: an app may run its own message loop.
        if (Interlocked.Exchange(ref _hooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (Volatile.Read(ref _unfinished) > 0) AppCallback.Run(() => Settle(Browser, Grace, AtMost));
            };
        Interlocked.Increment(ref _unfinished);
    }

    /// <summary>The browser asked for runs.</summary>
    public static void Finished() => Interlocked.Decrement(ref _unfinished);

    /// <summary>
    /// Wait until no child of this process called <paramref name="image"/> is still to be let run, watching for a late one
    /// through <paramref name="grace"/>. One that is held past <paramref name="atMost"/> is ended: it has never run.
    /// </summary>
    internal static void Settle(string image, TimeSpan grace, TimeSpan atMost)
    {
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(20))
        {
            var held = ChildrenNamed(image).Where(HasNotBegun).ToArray();
            if (held.Length == 0 && clock.Elapsed >= grace) return;
            if (clock.Elapsed < atMost) continue;
            foreach (var id in held) End(id);
            return;
        }
    }

    // Suspended, or not even that yet: a process shows before its first thread is made, and that thread before it is parked (one
    // of 40 was looked at then, taken for a running one, and left behind).
    private static bool HasNotBegun(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.TotalProcessorTime == TimeSpan.Zero && process.Threads.Cast<ProcessThread>()
                .All(thread => thread.ThreadState is not System.Diagnostics.ThreadState.Wait || thread.WaitReason is ThreadWaitReason.Suspended);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;   // gone meanwhile, or not ours to ask
        }
    }

    private static void End(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Gone meanwhile.
        }
    }

    // A parent's id is kept when it ends and may be another's later, so a child is one only if it is younger than this process.
    private static List<int> ChildrenNamed(string image)
    {
        var found = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == -1) return found;
        try
        {
            using var self = Process.GetCurrentProcess();
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                if (entry.th32ParentProcessID == self.Id && string.Equals(entry.szExeFile, image, StringComparison.OrdinalIgnoreCase)
                    && IsYounger((int)entry.th32ProcessID, self.StartTime))
                    found.Add((int)entry.th32ProcessID);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return found;
    }

    private static bool IsYounger(int id, DateTime than)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.StartTime >= than;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
