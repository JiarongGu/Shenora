using Shenora.Core.Sessions;
using Shenora.Tests.TestSupport;

namespace Shenora.Tests.Sessions;

/// <summary>
/// The interactive session's flow over a host with no engine (D91): what the window's closing does to the driver, the
/// outcome and the busy gate. The WebView2 window itself is the desktop sample's to run.
/// </summary>
public class InteractiveSessionFlowTests
{
    private static InteractiveSession Session(FakeSessionHost host) => new(new InteractiveSessionOptions
    {
        Host = host,
        Browser = new SessionBrowserOptions { ProfileDirectory = Path.Combine(Path.GetTempPath(), "shenora-tests", "interactive-flow") },
    });

    private static async Task<FakeSessionWindow> WindowOf(FakeSessionHost host)
    {
        for (var i = 0; i < 200 && host.LastWindow is null; i++) await Task.Delay(10);
        return host.LastWindow ?? throw new TimeoutException("the session opened no window");
    }

    /// <summary>
    /// 🔴 A close that is not held (the app exiting, the OS, a close no person asked for) takes the window without
    /// cancelling <see cref="SessionController.WindowClosed"/>. A driver waiting on the page must not then keep the
    /// session, and its gate, open with no window: the flow ends with the window, cancelled, and the driver's token says
    /// so.
    /// </summary>
    [Fact]
    public async Task A_window_closed_under_a_waiting_driver_ends_the_flow_and_frees_the_gate()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host);
        var driverCancelled = new TaskCompletionSource<bool>();

        var run = session.RunAsync(async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { driverCancelled.TrySetResult(true); throw; }
            return null;
        });
        var window = await WindowOf(host);
        Assert.True(session.IsBusy);

        Assert.True(await window.CloseByAsync(byUser: false));   // not a person's: nothing holds it

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InteractiveSessionErrorCodes.Cancelled, result.ErrorCode);
        Assert.False(session.IsBusy);
        Assert.True(await driverCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>A person's close is held once, so the driver gets its final read, and the session ends with it.</summary>
    [Fact]
    public async Task A_persons_close_is_held_once_and_the_driver_gets_its_final_read()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host);

        var run = session.RunAsync(async (controller, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (controller.WindowClosed.IsCancellationRequested) { return "final-read"; }
            return null;
        });
        var window = await WindowOf(host);

        Assert.False(await window.CloseByAsync(byUser: true));   // held: the window stays for the driver's last read

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(result.Success);
        Assert.Equal("final-read", result.Blob);
        Assert.True(window.Closed.IsCompleted);   // the host closed it once the flow was done
        Assert.False(session.IsBusy);
    }

    /// <summary>The hold is spent after one use: a second close from a person goes through, and the flow ends.</summary>
    [Fact]
    public async Task A_second_close_from_a_person_goes_through()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host);

        // A driver that ignores its token: only the window's going ends it.
        var run = session.RunAsync(async (_, _) => { await Task.Delay(Timeout.Infinite); return null; });
        var window = await WindowOf(host);

        Assert.False(await window.CloseByAsync(byUser: true));
        Assert.True(await window.CloseByAsync(byUser: true));

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InteractiveSessionErrorCodes.Cancelled, result.ErrorCode);
        Assert.False(session.IsBusy);
    }

    // ── the browser dies under it, or the caller gives up ──────────────────────────────────────────────

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);   // well inside the 30 s a navigation may take

    // The page answers nothing more, and the driver has a call under way that it gave no token.
    private static Task CallAsync(SessionController controller, string call) => call switch
    {
        "navigate" => controller.NavigateAsync("https://stand-in.test/"),
        "script" => controller.ExecuteScriptAsync("1"),
        _ => throw new ArgumentOutOfRangeException(nameof(call)),
    };

    private static async Task<(FakeSessionWindow Window, Task Call)> UnderACall(FakeSessionHost host, TaskCompletionSource<SessionController> driving, string call)
    {
        var controller = await driving.Task.WaitAsync(Soon);
        var window = await WindowOf(host);
        window.Page.CompletesNavigations = false;
        window.Page.Script = _ => new TaskCompletionSource<string?>().Task;
        return (window, CallAsync(controller, call));
    }

    /// <summary>
    /// 🔴 Nobody told an interactive session that its browser had died: a navigation waited 30 s and then came back as
    /// though it had loaded, a script never came back, and a dead window kept the app's input and the gate. Now the
    /// call fails, the flow ends whatever the driver is doing, and the caller learns that another run works.
    /// </summary>
    [Theory]
    [InlineData("navigate")]
    [InlineData("script")]
    public async Task A_browser_that_dies_ends_the_call_the_flow_and_the_window(string call)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host);
        var driving = new TaskCompletionSource<SessionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Waits for a person, on nothing of the page's: only the flow's own end can end it.
        var run = session.RunAsync(async (controller, ct) =>
        {
            using var registration = ct.Register(() => told.TrySetResult());
            driving.TrySetResult(controller);
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return null;
        });
        var (window, waiting) = await UnderACall(host, driving, call);

        await window.DieAsync();

        await Assert.ThrowsAsync<SessionEndedException>(() => waiting.WaitAsync(Soon));
        Assert.Equal(InteractiveSessionErrorCodes.BrowserGone, (await run.WaitAsync(Soon)).ErrorCode);
        await told.Task.WaitAsync(Soon);
        Assert.True(window.Closed.IsCompleted);
        Assert.False(session.IsBusy);
    }

    /// <summary>What a driver makes of its failed call does not hide what ended the session.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dead_browser_is_named_whether_the_driver_wraps_the_failure_or_swallows_it(bool wraps)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var driving = new TaskCompletionSource<SessionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Session(host).RunAsync(async (controller, _) =>
        {
            driving.TrySetResult(controller);
            try { await await call.Task; }
            catch (Exception ex) when (wraps) { throw new InvalidDataException("the driver's own", ex); }
            catch { /* and answers that nothing came of it */ }
            return null;
        });
        var (window, waiting) = await UnderACall(host, driving, "script");
        call.SetResult(waiting);

        await window.DieAsync();

        Assert.Equal(InteractiveSessionErrorCodes.BrowserGone, (await run.WaitAsync(Soon)).ErrorCode);
    }

    /// <summary>A person closed it first: that is what the caller hears, and the driver's last read still ends.</summary>
    [Fact]
    public async Task A_browser_that_dies_after_a_person_closed_the_window_is_still_their_close()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var driving = new TaskCompletionSource<SessionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Session(host).RunAsync(async (controller, _) => { driving.TrySetResult(controller); await await call.Task; return null; });
        var (window, waiting) = await UnderACall(host, driving, "script");
        call.SetResult(waiting);
        Assert.False(await window.CloseByAsync(byUser: true));   // held for that read

        await window.DieAsync();

        Assert.Equal(InteractiveSessionErrorCodes.Cancelled, (await run.WaitAsync(Soon)).ErrorCode);
        Assert.True(window.Closed.IsCompleted);
    }

    /// <summary>
    /// The caller is answered at once either way; the WINDOW used to stay up, with the app's input and the gate, for as
    /// long as a driver that ignored its token went on waiting for the page.
    /// </summary>
    [Fact]
    public async Task A_cancelled_session_closes_its_window_whatever_the_driver_waits_for()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host);
        using var stop = new CancellationTokenSource();
        var driving = new TaskCompletionSource<SessionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.RunAsync(async (controller, _) =>
        {
            driving.TrySetResult(controller);
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return null;
        }, stop.Token);
        var (window, waiting) = await UnderACall(host, driving, "navigate");

        stop.Cancel();

        Assert.Equal(InteractiveSessionErrorCodes.Cancelled, (await run.WaitAsync(Soon)).ErrorCode);
        await window.Closed.WaitAsync(Soon);
        await Assert.ThrowsAsync<SessionEndedException>(() => waiting.WaitAsync(Soon));
        for (var i = 0; i < 200 && session.IsBusy; i++) await Task.Delay(10);
        Assert.False(session.IsBusy);
    }

    /// <summary>A call given the token hears its own cancel, not that the session ended with it.</summary>
    [Fact]
    public async Task A_call_cancelled_as_the_session_ends_says_cancelled()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var driving = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Session(host).RunAsync(async (controller, ct) =>
        {
            host.LastWindow!.Page.CompletesNavigations = false;
            var waiting = controller.NavigateAsync("https://stand-in.test/", ct);
            driving.TrySetResult(waiting);
            await waiting;
            return null;
        });
        var waiting = await driving.Task.WaitAsync(Soon);

        Assert.True(await (await WindowOf(host)).CloseByAsync(byUser: false));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Soon));
    }

    /// <summary>Opening takes seconds: what ended the session in them ends it before its driver starts.</summary>
    [Theory]
    [InlineData(true, InteractiveSessionErrorCodes.BrowserGone)]
    [InlineData(false, InteractiveSessionErrorCodes.Cancelled)]
    public async Task A_session_that_ended_while_its_window_opened_never_starts_its_driver(bool dies, string code)
    {
        using var ui = new TestUiThread();
        using var stop = new CancellationTokenSource();
        var host = new FakeSessionHost(ui)
        {
            Opening = definition =>
            {
                if (dies) definition.OnGone?.Invoke(new SessionProcessReport("RenderProcessExited", "crashed", 1, Terminal: true));
                else stop.Cancel();
            },
        };
        var session = Session(host);
        var driven = false;

        var result = await session.RunAsync((_, _) => { driven = true; return Task.FromResult<string?>("captured"); }, stop.Token).WaitAsync(Soon);

        Assert.Equal(code, result.ErrorCode);
        for (var i = 0; i < 200 && session.IsBusy; i++) await Task.Delay(10);
        Assert.False(session.IsBusy);
        Assert.False(driven);
        Assert.True(host.LastWindow!.Closed.IsCompleted);
    }

    // ── the page is slow, half there or stuck, with its engine alive ───────────────────────────────────

    // The real waits, shortened: what is told apart is the same.
    private static readonly SessionController.Waits Short = new()
    {
        Navigation = TimeSpan.FromSeconds(2.5), Answer = TimeSpan.FromSeconds(1), Unseen = TimeSpan.FromSeconds(2),
    };

    private static InteractiveSession Session(FakeSessionHost host, bool shown, Reasons? log = null) => new(new InteractiveSessionOptions
    {
        Host = host,
        RevealImmediately = shown,
        Browser = new SessionBrowserOptions { ProfileDirectory = Path.Combine(Path.GetTempPath(), "shenora-tests", "interactive-flow"), Log = log },
    }) { Waits = Short };

    /// <summary>
    /// A navigation came back after its cap with nothing to say, whether the server was slow, one image was missing or
    /// the page was stuck, and a driver could not tell a page to wait for from one to give up on.
    /// </summary>
    [Theory]
    [InlineData("no answer", SessionPageState.Loading)]        // the server is slow, and a script waits with it
    [InlineData("half read", SessionPageState.Loading)]        // the page answers that it is still being read
    [InlineData("an image missing", SessionPageState.Interactive)]
    [InlineData("stuck", SessionPageState.Unresponsive)]
    public async Task A_navigation_that_runs_out_says_how_far_the_page_got(string page, SessionPageState expected)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        SessionPageState? state = null;
        var run = Session(host, shown: true).RunAsync(async (controller, ct) =>
        {
            var browser = host.LastWindow!.Page;
            browser.CompletesNavigations = false;
            browser.Script = _ => page is "half read" ? Task.FromResult<string?>("false")
                : page is "an image missing" ? Task.FromResult<string?>("true") : new TaskCompletionSource<string?>().Task;
            var going = controller.NavigateAsync("https://stand-in.test/", ct);
            if (page != "no answer") await ui.InvokeAsync(browser.Arrive);
            state = await going;
            return "captured";
        });

        Assert.True((await run.WaitAsync(Soon)).Success);   // a soft cap: nothing is ended for it
        Assert.Equal(expected, state);
    }

    /// <summary>What a person is shown does not wait for the last image, and an ordinary load still says so.</summary>
    [Theory]
    [InlineData(false, SessionPageState.Interactive)]
    [InlineData(true, SessionPageState.Loaded)]
    public async Task A_page_that_can_be_used_is_handed_over_at_once(bool loads, SessionPageState expected)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var took = System.Diagnostics.Stopwatch.StartNew();
        SessionPageState? state = null;
        var session = Session(host, shown: true);
        session.Waits = new SessionController.Waits();   // the real 30 s
        await session.RunAsync(async (controller, ct) =>
        {
            var browser = host.LastWindow!.Page;
            (browser.CompletesNavigations, browser.Script) = (loads, _ => Task.FromResult<string?>("true"));
            took.Restart();
            var going = controller.NavigateUntilInteractiveAsync("https://stand-in.test/", ct);
            if (!loads) await ui.InvokeAsync(browser.Arrive);
            state = await going;
            return "captured";
        }).WaitAsync(Soon);

        Assert.Equal(expected, state);
        Assert.True(took.Elapsed < Soon, $"it took {took.Elapsed}");
    }

    private static Task<string?> Unanswered(FakeSessionHost host, SessionController controller)
    {
        host.LastWindow!.Page.Script = _ => new TaskCompletionSource<string?>().Task;
        return controller.ExecuteScriptAsync("1");   // given no token
    }

    /// <summary>
    /// 🔴 A person's close is held for the driver's last read, and a stuck page never answers one: the X did nothing until it
    /// was pressed again. And a session their close ended is theirs, whatever the driver throws.
    /// </summary>
    [Fact]
    public async Task A_person_closing_a_stuck_page_needs_to_ask_once()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var log = new Reasons();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Session(host, shown: true, log).RunAsync(async (controller, _) =>
        {
            var script = Unanswered(host, controller);
            asked.SetResult();
            try { return await script; }
            catch (TimeoutException ex) { throw new InvalidDataException("the sign-in did not finish", ex); }
        });
        await asked.Task.WaitAsync(Soon);
        Assert.False(await host.LastWindow!.CloseByAsync(byUser: true));

        Assert.Equal(InteractiveSessionErrorCodes.Cancelled, (await run.WaitAsync(Soon)).ErrorCode);
        Assert.True(host.LastWindow.Closed.IsCompleted);
        Assert.Contains(log.Lines, e => e.Contains("the sign-in did not finish"));
    }

    /// <summary>A page already silent for that long is known to be stuck: the close waits for nothing more. And a slow one's
    /// navigation gets a moment, not the rest of its cap.</summary>
    [Theory]
    [InlineData("script", 0, 800)]
    [InlineData("navigate", 900, 4000)]
    public async Task A_person_closing_the_window_bounds_a_call_given_no_token(string call, int atLeast, int atMost)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host, shown: true);
        session.Waits = Short with { Navigation = TimeSpan.FromSeconds(30) };
        var driving = new TaskCompletionSource<SessionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        var under = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.RunAsync(async (controller, _) => { driving.TrySetResult(controller); await await under.Task; return null; });
        var (window, waiting) = await UnderACall(host, driving, call);
        under.SetResult(waiting);
        await Task.Delay(Short.Answer + TimeSpan.FromMilliseconds(200));
        Assert.False(run.IsCompleted);   // on screen, nobody has asked for an end yet

        var took = System.Diagnostics.Stopwatch.StartNew();
        await window.CloseByAsync(byUser: true);
        await run.WaitAsync(Soon);

        Assert.InRange(took.ElapsedMilliseconds, atLeast, atMost);
    }

    /// <summary>An HttpClient that timed out throws a cancellation nobody asked for: a failure, not the person's doing.</summary>
    [Fact]
    public async Task A_drivers_own_timeout_is_not_a_cancel()
    {
        using var ui = new TestUiThread();
        var result = await Session(new FakeSessionHost(ui), shown: true)
            .RunAsync((_, _) => throw new TaskCanceledException("the request timed out", new TimeoutException())).WaitAsync(Soon);

        Assert.Equal(InteractiveSessionErrorCodes.Error, result.ErrorCode);
    }

    /// <summary>🔴 In a window nobody sees, nobody can close a stuck page: the session kept its gate for the life of the app.</summary>
    [Fact]
    public async Task A_stuck_page_in_a_window_never_shown_ends_the_session()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host, shown: false);

        var result = await session.RunAsync((controller, _) => Unanswered(host, controller)).WaitAsync(Soon);

        Assert.Equal(InteractiveSessionErrorCodes.Unresponsive, result.ErrorCode);
        Assert.False(session.IsBusy);
    }

    /// <summary>⚠ On screen the person decides: a page that is busy for longer than any limit here is waited for, from the
    /// start or once a silent window is revealed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_on_screen_may_take_as_long_as_it_likes(bool shown)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var result = await Session(host, shown).RunAsync(async (controller, _) =>
        {
            var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.LastWindow!.Page.Script = _ => answer.Task;
            var script = controller.ExecuteScriptAsync("1");
            controller.Reveal();
            await Task.Delay(Short.Unseen + Short.Answer);
            Assert.False(script.IsCompleted);
            answer.SetResult("\"captured\"");
            return await script;
        }).WaitAsync(Soon);

        Assert.True(result.Success, result.ErrorCode);
    }

    // ── why it failed ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>What the host's log says, with what threw.</summary>
    private sealed class Reasons : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{level} {formatter(state, error)} {error}");
    }

    /// <summary>
    /// 🔴 SESSION_ERROR said its details were in the host's log, and nothing wrote them. They are there now, and behind the
    /// exception the app throws, and still not on the wire.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_failed_is_in_the_log_and_never_on_the_wire(bool beforeTheWindow)
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui) { Opening = _ => { if (beforeTheWindow) throw new InvalidDataException("the secret reason"); } };
        var log = new Reasons();

        var result = await Session(host, shown: true, log).RunAsync((_, _) => throw new InvalidDataException("the secret reason")).WaitAsync(Soon);

        Assert.Equal(InteractiveSessionErrorCodes.Error, result.ErrorCode);
        Assert.Contains(log.Lines, e => e.Contains("the secret reason"));
        var thrown = Assert.Throws<Shenora.Core.Ipc.ShenoraException>(result.ThrowIfFailed);
        Assert.IsType<InvalidDataException>(thrown.InnerException);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(thrown.ToError()));
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(result));
    }

    /// <summary>A cancelled session's window is on its way out: the next run waits for it, where it was told BUSY.</summary>
    [Fact]
    public async Task A_run_right_after_a_cancel_opens()
    {
        using var ui = new TestUiThread();
        var host = new FakeSessionHost(ui);
        var session = Session(host, shown: true);
        for (var i = 0; i < 20; i++)
        {
            using var stop = new CancellationTokenSource();
            var run = session.RunAsync(async (_, _) => { stop.CancelAfter(1); await Task.Delay(Timeout.Infinite); return null; }, stop.Token);
            Assert.Equal(InteractiveSessionErrorCodes.Cancelled, (await run.WaitAsync(Soon)).ErrorCode);

            var next = await session.RunAsync((_, _) => Task.FromResult<string?>("captured")).WaitAsync(Soon);

            Assert.True(next.Success, next.ErrorCode);
        }
    }

    /// <summary>The wipe right after a session waits for its browser to let go of the files.</summary>
    [Fact]
    public async Task ClearProfileAsync_waits_for_a_file_still_held()
    {
        var profile = Path.Combine(AppContext.BaseDirectory, "login-tests", "held-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var held = new FileStream(Path.Combine(profile, "Cookies"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.False(InteractiveSession.ClearProfile(profile));
        var wiping = InteractiveSession.ClearProfileAsync(profile);
        await Task.Delay(300);
        Assert.False(wiping.IsCompleted);

        held.Dispose();

        Assert.True(await wiping.WaitAsync(Soon));
        Assert.False(Directory.Exists(profile));
    }
}
