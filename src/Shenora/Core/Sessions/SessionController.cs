using System.Diagnostics;
using Shenora.Core.Shell;

namespace Shenora.Core.Sessions;

/// <summary>How far a page had got when <see cref="SessionController.NavigateAsync"/> or
/// <see cref="SessionController.NavigateUntilInteractiveAsync"/> came back. The page goes on loading either way.</summary>
public enum SessionPageState
{
    /// <summary>The page loaded, with everything it asked for.</summary>
    Loaded,

    /// <summary>The navigation ended without the page: the address failed, was refused, or was a download.
    /// <see cref="SessionEvents.NavigationCompleted"/> carries the engine's reason.</summary>
    Failed,

    /// <summary>The page can be read and used; something it asked for has not arrived, such as one image from a server
    /// that does not answer.</summary>
    Interactive,

    /// <summary>The server is slow: it has not sent the page yet, or not all of it.</summary>
    Loading,

    /// <summary>The page is there and does not answer a script: its own script is stuck, or busy for seconds on end.</summary>
    Unresponsive,
}

/// <summary>
/// The primitives a session driver drives over the live browser; an off-screen co-browse host reuses the SAME
/// controller. Every browser call marshals to the shell's UI thread, so the driver can call them from any continuation
/// with plain await.
///
/// 🔴 It DRIVES; it does not report. What the browser does arrives on the app's
/// <see cref="Shenora.Core.Events.IEventBus"/> as <see cref="SessionEvents"/>, scoped by <see cref="Id"/>.
///
/// A FOREGROUND controller (a real interactive window) adds two window behaviours the off-screen co-browse host must NOT
/// have: the user's close is HELD so the driver gets a final cookie read (<see cref="WindowClosed"/> fires instead),
/// and <see cref="Reveal"/>/<see cref="FitToBox"/> manage the on-screen window. On a background host those are inert: a
/// hidden infrastructure window vetoing its own close would veto the app's exit, and its viewport is driven by the
/// DevTools protocol rather than by the window size.
/// </summary>
public sealed class SessionController
{
    private readonly IUiDispatcher _ui;   // the one marshal owner (D19/D20)
    private readonly ISessionBrowser _browser;
    private readonly ISessionWindow? _window;   // a real interactive window, or null for an off-screen co-browse host
    private readonly Func<Uri, CancellationToken, Task<bool>>? _navigationGuard;
    private readonly Action<bool>? _onLoading;
    private readonly Task _over;
    private readonly CancellationTokenSource _closed = new();
    private bool _finishing;
    private bool _held;      // the one grace veto has been spent
    private volatile bool _seen;   // the window has been on screen, where a person can close it
    private readonly Waits _waits;

    /// <summary>How long the controller waits for a page; a test shortens them.</summary>
    internal sealed record Waits
    {
        /// <summary>
        /// The soft cap on one navigation, matching <see cref="RenderSessionPoolOptions.NavigationTimeout"/>'s default.
        /// <para>
        /// 🔴 <b>Without it a navigate could wait forever</b> on a page that never finishes loading. A renderer that dies
        /// mid-load is not what it is for: the session hears of that and fails the call at once
        /// (<see cref="SessionEndedException"/>).
        /// </para>
        /// <para>
        /// ⚠ SOFT, as the pool's is: the cap completes the wait rather than throwing, because "the load is taking a while" is
        /// not an error, and the answer says how far the page got (<see cref="SessionPageState"/>). A caller who wants to
        /// give up passes a token, which still surfaces as cancellation.
        /// </para>
        /// </summary>
        public TimeSpan Navigation { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>A page that leaves a script unanswered this long is not answering. A live one answers in
        /// milliseconds, and one busy for 3 s answers after them (measured on both engines).</summary>
        public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>The same in a window never shown. Nobody can close it, so a stuck page there held the session, and
        /// its busy gate, for the life of the app. ⚠ Only there: on screen the person decides how long a page may take.</summary>
        public TimeSpan Unseen { get; init; } = TimeSpan.FromSeconds(30);
    }

    // over: completes when the session has ended, after which nothing here is answered.
    internal SessionController(IUiDispatcher ui, ISessionBrowser browser, ISessionWindow? window,
        Func<Uri, CancellationToken, Task<bool>>? navigationGuard, Action<bool>? onLoading, string id, Task over, Waits? waits = null)
    {
        Id = id;
        _over = over;
        _waits = waits ?? new Waits();
        _seen = window?.IsRevealed ?? true;
        _ui = ui;
        _browser = browser;
        _window = window;
        _navigationGuard = navigationGuard;
        _onLoading = onLoading;

        if (_window is not null)
        {
            // A real interactive window: HOLD the user's close so the driver can do its final read.
            // A background co-browse host must NEVER do this: it would veto the app's exit.
            _window.Closing = byUser =>
            {
                if (!ShouldHoldClose(_finishing, byUser, _held)) return true;
                _held = true;           // hold the browser alive so the flow can capture cookies…
                if (!_closed.IsCancellationRequested) _closed.Cancel(); // …then wrap up via WindowClosed
                return false;
            };
        }
        // 🔴 POLICY ONLY. Observing what the browser does is SessionEvents' job; this class reports nothing.
        //
        // The browser's own download is CANCELLED: an interactive session hands the URL to the app, which fetches it
        // with its own progress and resume. The event still reaches subscribers as DOWNLOAD_STARTING.
        _browser.CancelDownloads = true;
        // ⚠ The new-window policy is NOT set here, and must not be: overruling the browser's own hook would silently
        // defeat an app that set OnWindowRequest to allow a popup, on exactly the session type a human is looking at.
        // One owner: the hook.
    }

    /// <summary>
    /// This session's identity: the SCOPE its browser publishes every <see cref="SessionEvents"/> under. Subscribe with
    /// it to hear only this session: <c>bus.SubscribeToModule(SessionEvents.Module, controller.Id, handler)</c>.
    /// </summary>
    public string Id { get; }

    /// <summary>Fires when the user closed the window (the close itself is held; see the class doc). A background
    /// co-browse host never holds a close, so this only fires for a foreground window.</summary>
    public CancellationToken WindowClosed => _closed.Token;

    /// <summary>Called by the host once the flow returns, so the real close is allowed.</summary>
    internal void Finish() => _finishing = true;

    /// <summary>
    /// Should this close be HELD, so the driver gets its final cookie read?
    /// <para>
    /// 🔴 <b>ONCE, and only for a close a PERSON asked for.</b> Vetoing the app's exit or the OS's shutdown lets a
    /// session window keep the whole app alive; vetoing EVERY attempt leaves a modal window the user cannot close by any
    /// means when a driver awaits something that never completes. So the grace is spent after one use: the first close
    /// asks the driver to wrap up, and a second means the user has said it twice.
    /// </para>
    /// <para>
    /// ⚠ On Windows a programmatic <c>form.Close()</c> also counts as the user's (<c>winforms-shell.md</c>), which is
    /// correct here rather than a hazard: the host's own close is already excluded by <paramref name="finishing"/>, so
    /// anything else closing this window is a caller the driver should get one chance to answer.
    /// </para>
    /// </summary>
    /// <param name="finishing">The flow returned and the host is closing the window itself.</param>
    /// <param name="byUser">A person (or code acting for one) is closing it, rather than the app or the OS ending.</param>
    /// <param name="alreadyHeld">A close has already been held once.</param>
    internal static bool ShouldHoldClose(bool finishing, bool byUser, bool alreadyHeld) =>
        !finishing && !alreadyHeld && byUser;

    /// <summary>
    /// Navigate: http(s) only, and through the options' navigation guard when set, since the URLs are data-driven and
    /// this browser both DISCLOSES the rendered page and accepts input, so an unguarded navigate at a loopback or LAN
    /// host is full interactive exposure. Completes when the navigation completes, or after 30 s with how far it got. ⚠ One
    /// image whose server never answers is enough for the 30 s: <see cref="NavigateUntilInteractiveAsync"/> does not wait
    /// for it.
    /// </summary>
    public Task<SessionPageState> NavigateAsync(string url, CancellationToken cancellationToken = default) =>
        OnUiAsync(() => NavigateOnUiAsync(url, untilInteractive: false, cancellationToken), cancellationToken);   // a UI thread busy with something else must not hold a caller that has given up

    /// <summary>
    /// <see cref="NavigateAsync"/>, back as soon as a person could use the page: its document is read and its own scripts
    /// have run (<c>DOMContentLoaded</c>), whatever images, frames and late scripts are still to come. What a sign-in page
    /// is shown on; a driver that needs all of the page wants <see cref="NavigateAsync"/>. On a host of your own whose
    /// browser does not raise <see cref="ISessionBrowser.DocumentStarted"/>, the two are the same.
    /// </summary>
    public Task<SessionPageState> NavigateUntilInteractiveAsync(string url, CancellationToken cancellationToken = default) =>
        OnUiAsync(() => NavigateOnUiAsync(url, untilInteractive: true, cancellationToken), cancellationToken);

    private async Task<SessionPageState> NavigateOnUiAsync(string url, bool untilInteractive, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("url must be an absolute http(s) URL", nameof(url));
        if (_navigationGuard is { } guard && !await guard(uri, cancellationToken).ConfigureAwait(true))
            throw new InvalidOperationException($"Navigation refused by the navigation guard: {uri.Host}");

        var done = new TaskCompletionSource<SessionPageState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNav(SessionNavigationResult result) => done.TrySetResult(result.Success ? SessionPageState.Loaded : SessionPageState.Failed);
        var progress = new PageProgress(_browser);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(_waits.Navigation);   // a page may never finish loading
        // A person closed the window: a driver may be on its last page, and gets a moment for it, not the rest of the cap.
        using var closing = _closed.Token.Register(() => overall.CancelAfter(_waits.Answer));
        _browser.NavigationCompleted += OnNav;
        _browser.DocumentStarted += progress.DocumentStarted;
        try
        {
            _browser.Navigate(uri.ToString());
            // Asked near the cap only, unless the answer ends the wait: what the page is doing then is what is reported.
            var interactive = progress.WatchAsync(untilInteractive ? TimeSpan.Zero : _waits.Navigation - _waits.Answer, overall.Token);
            var ended = Task.Delay(Timeout.Infinite, overall.Token);
            // WhenAny never throws, and the ways it completes MEAN different things: the cap is a soft "carry on and look at
            // the page", the caller's own token is "I gave up" and must surface so it cannot be mistaken for a page.
            await (untilInteractive ? Task.WhenAny(done.Task, interactive, ended) : Task.WhenAny(done.Task, ended)).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            return done.Task.IsCompleted ? await done.Task.ConfigureAwait(true) : progress.State(_waits.Answer);
        }
        finally
        {
            overall.Cancel();   // the watch ends with the wait
            _browser.NavigationCompleted -= OnNav;   // on cancellation too, or it leaks until the next navigation
            _browser.DocumentStarted -= progress.DocumentStarted;
        }
    }

    /// <summary>
    /// How far a navigation's page has got, by the two things that tell a slow page from a stuck one: whether its document
    /// has arrived, and whether it answers a script. ⚠ Neither alone does. A script asked before the server has answered
    /// waits with it, so silence there is the server's (measured on both engines). UI thread.
    /// </summary>
    private sealed class PageProgress(ISessionBrowser browser)
    {
        // DOMContentLoaded has run. readyState is "interactive" before it, while deferred scripts are still to come.
        private const string Interactive =
            "(() => { const n = performance.getEntriesByType('navigation')[0];"
            + " return document.readyState === 'complete' || (n ? n.domContentLoadedEventEnd > 0 : false); })()";

        private static readonly TimeSpan Again = TimeSpan.FromMilliseconds(100);
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _arrived;
        private bool _interactive;
        private long? _askedAt;   // a question the page has not answered

        /// <summary>A document has arrived, which may replace one already asked: that one answers nothing more.</summary>
        public void DocumentStarted()
        {
            (_arrived, _interactive, _askedAt) = (true, false, null);
            var next = _next;
            _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            next.TrySetResult();
        }

        /// <summary>Completes once the page is interactive; cancelled by <paramref name="stop"/>.</summary>
        public async Task WatchAsync(TimeSpan from, CancellationToken stop)
        {
            if (from > TimeSpan.Zero) await Task.Delay(from, stop).ConfigureAwait(true);
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                var next = _next.Task;
                if (!_arrived)
                {
                    await next.WaitAsync(stop).ConfigureAwait(true);
                    continue;
                }
                _askedAt = Environment.TickCount64;
                var answer = AskAsync();
                if (await Task.WhenAny(answer, next).WaitAsync(stop).ConfigureAwait(true) != answer) continue;
                _askedAt = null;
                if (await answer.ConfigureAwait(true) == "true")
                {
                    _interactive = true;
                    return;
                }
                await Task.Delay(Again, stop).ConfigureAwait(true);
            }
        }

        public SessionPageState State(TimeSpan answer) =>
            _interactive ? SessionPageState.Interactive
            // Four fifths: the watch and the cap are two timers, and a busy machine starts the watch late.
            : _askedAt is { } at && Environment.TickCount64 - at >= answer.TotalMilliseconds * 0.8 ? SessionPageState.Unresponsive
            : SessionPageState.Loading;

        // A refusal (the document going as it was asked) is no answer, and never a fault nobody observes.
        private async Task<string?> AskAsync()
        {
            try { return await browser.ExecuteScriptAsync(Interactive).ConfigureAwait(true); }
            catch { return null; }
        }
    }

    /// <summary>
    /// Run script on the live page; returns its value JSON-encoded. A page whose own script is stuck answers none, and on
    /// screen this waits for as long as the person lets it. Throws a <see cref="TimeoutException"/> where nobody can end
    /// that: 5 s after it was asked once the person has closed the window (<see cref="WindowClosed"/>), and 30 s after it in
    /// a window never revealed. <see cref="GetCookiesAsync"/> does not need the page and still answers.
    /// </summary>
    // WaitAsync: a driver cancelled mid-call must stop waiting even though the browser call runs on.
    public Task<string?> ExecuteScriptAsync(string javaScript, CancellationToken cancellationToken = default) =>
        AnsweredAsync(OnUiAsync(() => _browser.ExecuteScriptAsync(javaScript))).WaitAsync(cancellationToken);

    private async Task<string?> AnsweredAsync(Task<string?> call)
    {
        if (_window is null) return await call.ConfigureAwait(false);
        var asked = Stopwatch.StartNew();
        while (!call.IsCompleted)
        {
            var closed = _closed.IsCancellationRequested;
            TimeSpan? limit = closed ? _waits.Answer : _seen ? null : _waits.Unseen;
            var left = limit - asked.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                // Nobody waits for it any more, so its fault is taken here.
                _ = call.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new PageUnresponsiveException(limit!.Value);
            }
            // Until it answers, the limit passes, or a person closes the window, which brings the limit nearer.
            using var wait = closed ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            await Task.WhenAny(call, Task.Delay(left ?? Timeout.InfiniteTimeSpan, wait.Token)).ConfigureAwait(false);
            wait.Cancel();
        }
        return await call.ConfigureAwait(false);
    }

    // What a driver may catch as a TimeoutException, and the session tells from the driver's own.
    private sealed class PageUnresponsiveException(TimeSpan waited)
        : TimeoutException($"The page did not answer a script within {waited.TotalSeconds:0.#} s.");

    /// <summary>Whether <paramref name="failure"/> is the page's silence, however the driver wrapped it.</summary>
    internal static bool IsUnresponsive(Exception failure)
    {
        for (Exception? ex = failure; ex is not null; ex = ex.InnerException)
            if (ex is PageUnresponsiveException) return true;
        return false;
    }

    /// <summary>
    /// The cookies visible from <paramref name="origin"/>. ⚠ The origin is a SEPARATE knob from the navigated URL:
    /// session cookies often live on a PARENT domain the host can't see, so read from the API origin the app will
    /// actually call.
    /// </summary>
    public Task<IReadOnlyList<SessionCookie>> GetCookiesAsync(string origin, CancellationToken cancellationToken = default) =>
        OnUiAsync(() => _browser.GetCookiesAsync(origin)).WaitAsync(cancellationToken);

    /// <summary>
    /// Bring a silent-refresh window on screen: interaction is needed after all. Idempotent, and INERT on a background
    /// co-browse host. Centres on the display, activates, and focuses the page so keyboard input goes there at once.
    /// </summary>
    public void Reveal()
    {
        if (_window is not { } window) return;
        _seen = true;
        PostUi(window.Reveal);
    }

    /// <summary>
    /// Size the window to the content box the driver measured IN THE PAGE (CSS px), within the display; sub-plausible
    /// sizes are ignored. INERT on a background co-browse host.
    /// </summary>
    public void FitToBox(int cssWidth, int cssHeight)
    {
        if (_window is not { } window || cssWidth < 100 || cssHeight < 100) return;
        PostUi(() => window.FitToContent(cssWidth, cssHeight));
    }

    /// <summary>Toggle the app's loading overlay (routes to <see cref="InteractiveSessionOptions.OnLoading"/>).</summary>
    public void SetLoading(bool loading) => PostUi(() => _onLoading?.Invoke(loading));

    /// <summary>Marshal a browser call to the shell's UI thread (a driver continuation may resume off it), through the
    /// ONE owner, which answers a thread that is not running with a faulted task. The call ends with the session: an engine
    /// answers nothing for a renderer that died or a browser that closed, and a script had no other end.</summary>
    private async Task<T> OnUiAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        if (!_over.IsCompleted)
        {
            var running = _ui.InvokeAsync(work, cancellationToken);
            await Task.WhenAny(running, _over).ConfigureAwait(false);
            // Over by the time it answered is over: what the engine says for a dead page then is no answer. The caller's own
            // cancel still is one.
            if (running.IsCanceled || !_over.IsCompleted) return await running.ConfigureAwait(false);
            // Nobody waits for it any more, so its fault is taken here.
            _ = running.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        throw new SessionEndedException("The session ended, and its browser answers nothing more.");
    }

    private void PostUi(Action work) => _ui.Post(work);
}
