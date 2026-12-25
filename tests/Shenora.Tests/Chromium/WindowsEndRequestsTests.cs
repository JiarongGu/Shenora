using System.Runtime.InteropServices;
using Shenora.Chromium.Host;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Chromium;

/// <summary>
/// How the Chromium shell is told to end by something other than a person: Windows ending the session, an installer's
/// Restart Manager, the update launcher. Forms stand in for CEF's windows, on one thread as they are there; what a real CEF
/// does with the same messages is the consumer's to show (<c>dev.mjs consumer chromium</c>).
/// </summary>
public class WindowsEndRequestsTests
{
    private const int WM_CLOSE = 0x0010, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_SYSCOMMAND = 0x0112;
    private const nint SC_CLOSE = 0xF060, ENDSESSION_CLOSEAPP = 0x1;

    // CEF has hidden windows of its own, and one of them exits the process on WM_ENDSESSION, there and then: whichever of the
    // thread's windows is told first, the app ends its own way and that window never hears it.
    [Fact]
    public void The_app_ends_before_any_window_of_the_thread_acts_on_the_sessions_end() => Sta.Run(() =>
    {
        using var chromiums = new Recorder();
        using var second = new Recorder();
        var ended = 0;
        using var listener = WindowsSessionEnd.Create(() => ended++, null);
        Assert.NotNull(listener);

        Assert.All(AskAll(ENDSESSION_CLOSEAPP), answer => Assert.NotEqual(0, answer));
        SendMessage(chromiums.Handle, WM_ENDSESSION, 1, ENDSESSION_CLOSEAPP);
        Assert.Equal(1, ended);
        SendMessage(second.Handle, WM_ENDSESSION, 1, ENDSESSION_CLOSEAPP);

        Assert.Equal(1, ended);
        Assert.DoesNotContain(WM_ENDSESSION, chromiums.Received);
        Assert.DoesNotContain(WM_ENDSESSION, second.Received);
    });

    // Another app refused: Windows says so with the same message and wParam 0, and the app goes on.
    [Fact]
    public void A_session_that_does_not_end_after_all_ends_nothing_and_can_end_later() => Sta.Run(() =>
    {
        using var chromiums = new Recorder();
        var ended = 0;
        using var listener = WindowsSessionEnd.Create(() => ended++, null);

        AskAll(0);
        SendMessage(chromiums.Handle, WM_ENDSESSION, 0, 0);
        Assert.Equal(0, ended);
        Assert.Contains(WM_ENDSESSION, chromiums.Received);   // CEF's to hear, as any other message

        AskAll(0);
        SendMessage(chromiums.Handle, WM_ENDSESSION, 1, 0);
        Assert.Equal(1, ended);
    });

    // The host that runs CEF on another thread shuts it down as soon as its own form is told, and CEF's windows may be told after
    // that: one told with nothing before it exits the process in the middle of the shutdown.
    [Fact]
    public void A_host_can_wait_until_every_window_that_was_asked_has_been_told() => Sta.Run(() =>
    {
        using var first = new Recorder();
        using var second = new Recorder();
        using var listener = WindowsSessionEnd.Create(() => { }, null);
        Assert.True(listener!.WaitUntilTold(TimeSpan.Zero), "it waits though nothing was asked");

        AskAll(0);
        Assert.False(listener.WaitUntilTold(TimeSpan.Zero));
        SendMessage(first.Handle, WM_ENDSESSION, 1, 0);
        Assert.False(listener.WaitUntilTold(TimeSpan.Zero));
        TellAll(1);
        Assert.True(listener.WaitUntilTold(TimeSpan.Zero));

        AskAll(0);
        TellAll(0);   // called off
        Assert.True(listener.WaitUntilTold(TimeSpan.Zero));
    });

    // CEF's thread ends with windows still on it (the input method's), and a managed procedure left on one was called after .NET
    // had let go of the thread: a failed assertion in the runtime, and a process that hung on it.
    [Fact]
    public void Nothing_of_it_is_left_on_a_window_once_it_is_disposed_whether_or_not_the_session_ended() => Sta.Run(() =>
    {
        using var chromiums = new Recorder();
        var ended = 0;
        var listener = WindowsSessionEnd.Create(() => ended++, null);
        AskAll(0);
        SendMessage(chromiums.Handle, WM_ENDSESSION, 1, 0);
        Assert.Empty(chromiums.Received);

        listener!.Dispose();
        SendMessage(chromiums.Handle, WM_ENDSESSION, 1, 0);

        Assert.Equal([WM_ENDSESSION], chromiums.Received);
        Assert.Equal(1, ended);
    });

    [Fact]
    public void An_ending_that_throws_does_not_unwind_into_the_window_procedure() => Sta.Run(() =>
    {
        using var chromiums = new Recorder();
        var ran = false;
        using var listener = WindowsSessionEnd.Create(() => { ran = true; throw new InvalidOperationException("an app's stop"); }, null);

        AskAll(0);
        SendMessage(chromiums.Handle, WM_ENDSESSION, 1, 0);

        Assert.True(ran);
    });

    // The title bar's X, Alt+F4 and the taskbar go through the system menu's Close; the update launcher, the Task Manager and
    // taskkill post WM_CLOSE. WinForms tells them apart the same way (CloseReason.TaskManagerClosing).
    [Fact]
    public void A_close_another_program_posts_is_told_from_a_persons() => Sta.Run(() =>
    {
        using var window = new Recorder();
        using var requests = WindowsCloseRequests.Attach(window.Handle, null);
        Assert.NotNull(requests);
        var seen = new List<bool>();
        window.OnClose = () => seen.Add(requests.FromOutside);

        SendMessage(window.Handle, WM_SYSCOMMAND, SC_CLOSE, 0);
        SendMessage(window.Handle, WM_CLOSE, 0, 0);
        SendMessage(window.Handle, WM_SYSCOMMAND, SC_CLOSE, 0);

        Assert.Equal([false, true, false], seen);
        Assert.False(requests.FromOutside);
    });

    // As Windows does: every top-level window is asked before any is told.
    private static List<nint> AskAll(nint reason)
    {
        var answers = new List<nint>();
        EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            answers.Add(SendMessage(window, WM_QUERYENDSESSION, 0, reason));
            return true;
        }, 0);
        return answers;
    }

    private static void TellAll(nint ends) => EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
    {
        SendMessage(window, WM_ENDSESSION, ends, 0);
        return true;
    }, 0);

    private sealed class Recorder : Form
    {
        public Recorder()
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(100, 100, 300, 200);
            _ = Handle;
        }

        public List<int> Received { get; } = [];

        public Action? OnClose;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg is WM_QUERYENDSESSION) { m.Result = 1; return; }
            if (m.Msg is WM_ENDSESSION) { Received.Add(m.Msg); return; }
            if (m.Msg is WM_CLOSE) { OnClose?.Invoke(); return; }
            base.WndProc(ref m);
        }
    }

    private delegate bool EachWindow(nint window, nint state);

    [DllImport("user32")] private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EachWindow each, nint state);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
}
