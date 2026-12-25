#if CEF_WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Shenora.Chromium.Host;

/// <summary>
/// Windows ending this app: the session ends (a log-off, a shutdown, a restart for an update), or an installer closes
/// what holds its files, through the Restart Manager, which sends the same two messages.
/// <para>
/// 🔴 Chromium has a hidden window of its own that exits the process on <c>WM_ENDSESSION</c>, there and then, with exit
/// code 0 (measured, CEF 154: <c>Chrome_StatusTrayWindow</c>). The app's stop hooks never ran and its window's place was not
/// saved, with nothing in any log. So the message is kept from every window of CEF's UI thread, and the app ends its own way.
/// </para>
/// <para>
/// Windows asks every top-level window of a process (<c>WM_QUERYENDSESSION</c>) before it tells any. This one, hidden, is
/// asked too, and takes that moment to put itself in front of the others, whichever Chromium has made by then: no class
/// name of Chromium's is relied on. The end may still be called off, by another app.
/// </para>
/// </summary>
internal sealed unsafe class WindowsSessionEnd : IDisposable
{
    private const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_NCDESTROY = 0x0082, WS_POPUP = 0x80000000;
    private const int GWLP_USERDATA = -21;
    private const nuint ShieldId = 1;
    private static ushort _class;

    private readonly Action _ending;
    private readonly ILogger? _log;
    private readonly HashSet<nint> _shielded = [];
    private readonly HashSet<nint> _untold = [];   // asked, and not yet told how it ended
    private readonly ManualResetEventSlim _allTold = new(initialState: true);
    private GCHandle _self;
    private nint _window;
    private bool _ended;

    private WindowsSessionEnd(Action ending, ILogger? log)
    {
        _ending = ending;
        _log = log;
    }

    /// <summary>
    /// Listen, on CEF's UI thread, which this is called on. <paramref name="ending"/> runs there once, inside the message:
    /// Windows may end the process any time after it returns, so what must not be lost is done in it. Null, and logged, when
    /// the window could not be made: the app then ends as Chromium ends it.
    /// </summary>
    public static WindowsSessionEnd? Create(Action ending, ILogger? log)
    {
        var me = new WindowsSessionEnd(ending, log);
        me._self = GCHandle.Alloc(me);
        // Top-level: a message-only window is asked nothing.
        me._window = CreateWindowExW(0, WindowClass(), 0, WS_POPUP, 0, 0, 0, 0, 0, 0, GetModuleHandleW(null), 0);
        if (me._window == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            me._self.Free();
            AppCallback.Log(log, () => $"[Shenora.Chromium] The end of the Windows session cannot be heard ({error}): Chromium will then end the app without its stop hooks",
                LogLevel.Warning);
            return null;
        }
        SetWindowLongPtrW(me._window, GWLP_USERDATA, GCHandle.ToIntPtr(me._self));
        return me;
    }

    /// <summary>
    /// For a host that shuts CEF down from another thread: wait until every window that was asked has been told, since the host's
    /// own form, told first, has it here before CEF's are. At once when nothing was asked. False past <paramref name="atMost"/>.
    /// </summary>
    public bool WaitUntilTold(TimeSpan atMost) => _allTold.Wait(atMost);

    /// <summary>
    /// Stop listening, on the thread that listens, and as late as it can: until then CEF's windows are kept from the message.
    /// 🔴 But before that thread ends. Windows destroys what windows a thread has left as it ends, and a managed window
    /// procedure called then, after .NET has let go of the thread, is a failed assertion in the runtime and a process that
    /// hangs on it (measured, with the input method's windows on CEF's thread).
    /// </summary>
    public void Dispose()
    {
        if (_window == 0) return;
        SetWindowLongPtrW(_window, GWLP_USERDATA, 0);
        DestroyWindow(_window);
        _window = 0;
        foreach (var window in _shielded) RemoveWindowSubclass(window, &ShieldProc, ShieldId);
        _shielded.Clear();
        _self.Free();
    }

    private void Shield()
    {
        EnumThreadWindows(GetCurrentThreadId(), &ShieldWindow, GCHandle.ToIntPtr(_self));
        _untold.Clear();
        _untold.UnionWith(_shielded);
        _untold.Add(_window);
        _allTold.Reset();
    }

    // UI thread: this window has been told, that the session ends or that it does not, or it is gone.
    private void Told(nint window)
    {
        _untold.Remove(window);
        if (_untold.Count == 0) _allTold.Set();
    }

    private void End()
    {
        if (_ended) return;
        _ended = true;
        AppCallback.Log(_log, () => "[Shenora.Chromium] Windows is ending the app: the session ends, or an installer closes it");
        AppCallback.Run(_ending, ex => AppCallback.Log(_log, () => "[Shenora.Chromium] Ending the app with the Windows session failed", LogLevel.Error, ex));
    }

    [UnmanagedCallersOnly]
    private static int ShieldWindow(nint window, nint self)
    {
        var me = (WindowsSessionEnd)GCHandle.FromIntPtr(self).Target!;
        if (window != me._window && SetWindowSubclass(window, &ShieldProc, ShieldId, (nuint)self) != 0) me._shielded.Add(window);
        return 1;
    }

    [UnmanagedCallersOnly]
    private static nint ShieldProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint self)
    {
        var me = (WindowsSessionEnd)GCHandle.FromIntPtr((nint)self).Target!;
        if (message == WM_ENDSESSION)
        {
            if (wParam != 0) me.End();
            me.Told(window);
            if (wParam != 0) return 0;
        }
        if (message == WM_NCDESTROY)
        {
            RemoveWindowSubclass(window, &ShieldProc, ShieldId);
            me._shielded.Remove(window);
            me.Told(window);
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint window, uint message, nint wParam, nint lParam)
    {
        if (message is WM_QUERYENDSESSION or WM_ENDSESSION && GetWindowLongPtrW(window, GWLP_USERDATA) is var self and not 0)
        {
            var me = (WindowsSessionEnd)GCHandle.FromIntPtr(self).Target!;
            if (message == WM_QUERYENDSESSION)
            {
                me.Shield();
                return 1;
            }
            if (wParam != 0) me.End();
            me.Told(window);
            return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private static nint WindowClass()
    {
        if (_class != 0) return _class;
        fixed (char* name = "ShenoraChromiumSessionEnd")
        {
            var definition = new WNDCLASSW { lpfnWndProc = &WindowProc, hInstance = GetModuleHandleW(null), lpszClassName = name };
            return _class = RegisterClassW(&definition);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSW
    {
        public uint style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
    }

    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", SetLastError = true)] private static extern ushort RegisterClassW(WNDCLASSW* definition);
    [DllImport("user32", SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, nint className, nint title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern int DestroyWindow(nint window);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32")] private static extern int EnumThreadWindows(uint thread, delegate* unmanaged<nint, nint, int> each, nint state);
    [DllImport("comctl32")]
    private static extern int SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [DllImport("comctl32")]
    private static extern int RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}

/// <summary>
/// Tells a close another program asked a window for from a person's: the update launcher, the Task Manager and
/// <c>taskkill</c> post <c>WM_CLOSE</c>, while the title bar's X, Alt+F4 and the taskbar go through the system menu's Close,
/// which sends it. WinForms draws the same line (<c>CloseReason.TaskManagerClosing</c>).
/// <para>
/// 🔴 Taken for a person's, the launcher's close only hid an app that closes to its tray: the update waited out the
/// launcher's 10 s and the app was killed without its stop hooks.
/// </para>
/// </summary>
internal sealed unsafe class WindowsCloseRequests : IDisposable
{
    private const uint WM_CLOSE = 0x0010, WM_NCDESTROY = 0x0082, WM_SYSCOMMAND = 0x0112;
    private const nint SC_CLOSE = 0xF060, SystemCommand = 0xFFF0;
    private const nuint Id = 1;

    private readonly nint _window;
    private readonly GCHandle _self;
    private bool _bySystemMenu;
    private bool _disposed;

    private WindowsCloseRequests(nint window)
    {
        _window = window;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>Watch <paramref name="window"/>, on its own thread. Null, and logged, when it cannot be: every close is then
    /// taken for a person's.</summary>
    public static WindowsCloseRequests? Attach(nint window, ILogger? log)
    {
        if (window == 0) return null;
        var me = new WindowsCloseRequests(window);
        if (SetWindowSubclass(window, &Proc, Id, (nuint)GCHandle.ToIntPtr(me._self)) != 0) return me;
        me._self.Free();
        AppCallback.Log(log, () => "[Shenora.Chromium] Could not subclass the window for its close: another program's is taken for a person's", LogLevel.Warning);
        return null;
    }

    /// <summary>True while a close is being handled that another program asked for. The window's thread.</summary>
    public bool FromOutside { get; private set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveWindowSubclass(_window, &Proc, Id);
        _self.Free();
    }

    [UnmanagedCallersOnly]
    private static nint Proc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint self)
    {
        var me = (WindowsCloseRequests)GCHandle.FromIntPtr((nint)self).Target!;
        switch (message)
        {
            case WM_SYSCOMMAND when (wParam & SystemCommand) == SC_CLOSE:
                me._bySystemMenu = true;
                try { return DefSubclassProc(window, message, wParam, lParam); }
                finally { me._bySystemMenu = false; }
            case WM_CLOSE when !me._bySystemMenu:
                me.FromOutside = true;
                try { return DefSubclassProc(window, message, wParam, lParam); }
                finally { me.FromOutside = false; }
            case WM_NCDESTROY:
                RemoveWindowSubclass(window, &Proc, Id);
                break;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    [DllImport("comctl32")]
    private static extern int SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [DllImport("comctl32")]
    private static extern int RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
#endif
