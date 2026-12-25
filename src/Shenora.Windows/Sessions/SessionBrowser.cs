using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Shenora.Core.Events;
using Shenora.Core.Sessions;
using Shenora.Core.WebView;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Shenora.Windows;

/// <summary>
/// A session browser's options with what only WebView2 has: the app's own bundle served into the session, disk-folder
/// hosts, and browser arguments per session. Pass it where a session takes <see cref="SessionBrowserOptions"/>; the
/// Chromium shell refuses these fields, since CEF has no per-browser arguments and serves the app's bundle its own way.
/// </summary>
public sealed record WebView2SessionBrowserOptions : SessionBrowserOptions
{
    /// <summary>Extra Chromium arguments appended after the session preset, for this session's environment.</summary>
    public string? AdditionalBrowserArguments { get; init; }

    /// <summary>
    /// Virtual host the app's OWN packaged bundle is served on inside this session, via <see cref="ResourceProvider"/>:
    /// the same pair, with the same names, as <c>WebViewHostOptions.VirtualHost</c>/<c>ResourceProvider</c>. Both halves
    /// or neither: either alone throws at initialization. Without it a session can only reach NETWORK-reachable URLs
    /// (D38).
    /// </summary>
    public string? VirtualHost { get; init; }

    /// <summary>
    /// The packaged-bundle provider behind <see cref="VirtualHost"/>. Pass the SAME instance the shell's
    /// <c>WebViewHost</c> uses, so the session's requests hit a warm cache.
    /// <para>
    /// ⚠ <b>Only on a session that renders YOUR pages.</b> Bundle responses carry <c>Access-Control-Allow-Origin: *</c>,
    /// so script in whatever page this session is on could <c>fetch</c> your whole bundle; give a co-browse session its
    /// own options without them (D38).
    /// </para>
    /// </summary>
    public IWebViewResourceProvider? ResourceProvider { get; init; }

    /// <summary>
    /// Disk-folder virtual hosts for this session (<c>SetVirtualHostNameToFolderMapping</c>), for an app whose bundle or
    /// media lives on disk rather than embedded.
    /// </summary>
    public IReadOnlyList<WebViewFolderMapping> FolderMappings { get; init; } = [];

    /// <summary>
    /// True in development: re-appends <c>WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS</c> so a session browser is reachable
    /// over CDP. Required because setting <c>AdditionalBrowserArguments</c> at all makes WebView2 IGNORE that variable.
    /// </summary>
    public bool IsDevelopment { get; init; }
}

/// <summary>
/// The ONE place a session browser gets configured: creates a per-profile
/// <see cref="CoreWebView2Environment"/>, attaches it, and applies the session hardening (no
/// devtools/status bar/password autosave, muted). Distinct from <c>WebViewHost</c>, which hosts ONE app
/// frontend; sessions are many short-lived browsers over arbitrary pages with per-profile isolation.
/// </summary>
internal static class SessionBrowser
{
    // Standard Chromium quiet-start flags: no first-run noise, no default-browser nag, no
    // SmartScreen/Translate UI popups over an off-screen page.
    private const string BaseArgs =
        "--no-first-run --no-default-browser-check --disable-features=msSmartScreenProtection,TranslateUI";

    private const string MuteArgs = " --mute-audio --autoplay-policy=document-user-activation-required";

    // For an OFF-SCREEN browser: keep JS running while nothing shows (occlusion + timer
    // throttling would pause it).
    private const string BackgroundArgs =
        " --disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding";

    // ERROR_INVALID_STATE, WebView2's answer to a second set of arguments on a profile in use; and how long the browser that
    // has it may take to go. A session that is still open keeps it for good, so this is short of InitTimeout.
    private const int ProfileHasOtherArguments = unchecked((int)0x8007139F);
    private static readonly TimeSpan ProfileHandover = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Create the profile's environment, attach the core, and harden the settings. Call on the UI thread that owns the
    /// control. Reuses <paramref name="environmentCache"/>'s shared environment when the caller makes SEVERAL browsers on
    /// one profile (a pool's group); see <see cref="SessionEnvironmentCache"/> for why it is owner-scoped.
    /// </summary>
    /// <param name="web">The control to attach a configured browser to.</param>
    /// <param name="options">Profile, hardening and diagnostics configuration; a <see cref="WebView2SessionBrowserOptions"/>
    /// adds what only WebView2 has.</param>
    /// <param name="onProcessFailed">
    /// Called when this browser's RENDER process dies (crash, OOM, kill). Per-INSTANCE rather than an options field,
    /// because one options object is shared across a pool's instances. ⚠ Sessions run unattended off-screen, so without
    /// it a dead renderer is INVISIBLE.
    /// </param>
    /// <param name="sessionScope">
    /// This session's identity, the SCOPE of everything published on <see cref="SessionBrowserOptions.Events"/>. ⚠ Null =
    /// an unscoped GLOBAL broadcast, correct only when there is exactly one session. A FUNCTION, not a string, because a
    /// pooled browser outlives the lease that borrowed it and is read per emit.
    /// </param>
    /// <param name="environmentCache">The group's shared environment, or null for a browser of its own.</param>
    /// <param name="cancellationToken">Abandons the WAIT for initialization, NOT the creation itself; see the body.</param>
    /// <param name="handover">Abandons the wait for a profile another browser still has, where nothing is being made yet.</param>
    internal static async Task InitializeAsync(WebView2Control web, SessionBrowserOptions options,
                                               Action<CoreWebView2ProcessFailedEventArgs>? onProcessFailed,
                                               Func<string?>? sessionScope,
                                               SessionEnvironmentCache? environmentCache,
                                               CancellationToken cancellationToken = default,
                                               CancellationToken handover = default)
    {
        ArgumentNullException.ThrowIfNull(web);
        ArgumentNullException.ThrowIfNull(options);

        // A non-positive InitTimeout makes both WaitAsync calls below expire immediately, so init fails
        // instantly with the profile-LOCK diagnosis — sending the caller after a zombie msedgewebview2
        // process that does not exist.
        if (options.InitTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options),
                $"{nameof(SessionBrowserOptions.InitTimeout)} must be positive.");

        AssertBundleConfigured(options);
        var webView2 = options as WebView2SessionBrowserOptions;

        Directory.CreateDirectory(options.ProfileDirectory);

        // Composed through Shenora.Windows's owner so each features switch appears exactly ONCE (a
        // caller's own --disable-features cannot silently discard the preset) and the dev CDP arguments
        // are re-appended, without which a session browser is unreachable over CDP.
        var arguments = BrowserArguments.Compose(
            preset: BaseArgs
                + (options.MuteAudio ? MuteArgs : string.Empty)
                + (options.KeepAliveInBackground ? BackgroundArgs : string.Empty),
            isDevelopment: webView2?.IsDevelopment ?? false,
            devExtraArguments: Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"),
            additionalArguments: webView2?.AdditionalBrowserArguments);

        var envOptions = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = arguments };
        Task<CoreWebView2Environment> CreateEnvironment() =>
            CoreWebView2Environment.CreateAsync(null, options.ProfileDirectory, envOptions);

        CoreWebView2Environment env;
        var asked = Stopwatch.StartNew();
        BrowserStarts.Began();
        while (true)
        {
            try
            {
                // The timeout wraps BOTH steps: a profile-lock stall most often hangs environment creation,
                // not just the core attach.
                //
                // ⚠ WaitAsync abandons the AWAIT, not the creation. Without a cache the next attempt starts a
                // SECOND CreateAsync against the same locked profile, orphaning another browser process onto
                // the lock its own error message blames; with one, the retry joins the attempt in flight.
                //
                // THE TOKEN GATES THE AWAIT ONLY: with a cache the environment task is SHARED across every
                // instance the pool is building on that profile, so cancelling the creation for one caller
                // would break all the others.
                var creation = environmentCache is null ? CreateEnvironment() : environmentCache.GetOrCreate(CreateEnvironment);
                env = await creation.WaitAsync(options.InitTimeout, cancellationToken).ConfigureAwait(true);
                await web.EnsureCoreWebView2Async(env).WaitAsync(options.InitTimeout, cancellationToken).ConfigureAwait(true);
                BrowserStarts.Finished();
                break;
            }
            // 🔴 One profile has one browser process, and one set of arguments. The last session's process outlives its window by
            // up to 2 s, and a session with other arguments is refused until it has gone: a silent refresh and then the
            // window for the person, on the same profile, failed every time (measured, 6 of 6). So it is asked again.
            catch (COMException ex) when (ex.HResult == ProfileHasOtherArguments)
            {
                if (asked.Elapsed >= ProfileHandover)
                    throw new InvalidOperationException(
                        $"The profile '{options.ProfileDirectory}' is open in another session with other browser arguments "
                        + $"({nameof(SessionBrowserOptions.KeepAliveInBackground)}, {nameof(SessionBrowserOptions.MuteAudio)} or "
                        + $"{nameof(WebView2SessionBrowserOptions.AdditionalBrowserArguments)}), which WebView2 allows only one set of at a time. "
                        + "Close that one first, or give the two the same options.", ex);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handover);
                await Task.Delay(100, either.Token).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"Session browser failed to initialize within {options.InitTimeout.TotalSeconds:0}s. " +
                    $"The usual cause is a leftover WebView2 process holding the profile lock " +
                    $"('{options.ProfileDirectory}') — end stray msedgewebview2 processes, or delete the folder.");
            }
        }

        var core = web.CoreWebView2;
        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        // Script dialogs OFF: a session browser is parked off-screen at opacity 0, so an alert()/confirm()
        // renders inside an invisible window nobody can dismiss — and it BLOCKS the page's JS thread, so
        // every later script or CDP call for that instance never completes.
        settings.AreDefaultScriptDialogsEnabled = false;
        if (options.MuteAudio)
            core.IsMuted = true; // belt-and-suspenders with --mute-audio

        // POLICIES are the hooks — one owner, a decision the browser obeys. EVENTS are observation, with
        // many subscribers and no say. Separate methods keep the next handler from becoming both.
        WireSessionPolicies(core, options, onProcessFailed);
        WireSessionEvents(core, options, sessionScope);
        AttachResourceHandling(core, env, options);
    }

    /// <summary>
    /// <see cref="WebView2SessionBrowserOptions.VirtualHost"/> and
    /// <see cref="WebView2SessionBrowserOptions.ResourceProvider"/> are both-or-neither: either alone serves
    /// nothing, and the symptom would be the session showing "can't reach this page". Fail at
    /// composition instead. Internal + static so the rule is testable without a live browser process.
    /// </summary>
    internal static void AssertBundleConfigured(SessionBrowserOptions options)
    {
        if (options is not WebView2SessionBrowserOptions webView2) return;
        var hasHost = webView2.VirtualHost is { Length: > 0 };
        var hasProvider = webView2.ResourceProvider is not null;
        if (hasHost == hasProvider) return;

        var missing = hasHost
            ? nameof(WebView2SessionBrowserOptions.ResourceProvider)
            : nameof(WebView2SessionBrowserOptions.VirtualHost);
        var present = hasHost
            ? nameof(WebView2SessionBrowserOptions.VirtualHost)
            : nameof(WebView2SessionBrowserOptions.ResourceProvider);
        throw new InvalidOperationException(
            $"{nameof(WebView2SessionBrowserOptions)}.{present} is set but {missing} is not, so this session "
            + "would serve no bundle at all and a navigation to the app's own origin would come up as "
            + "WebView2's 'can't reach this page'. Set both (pass the same provider instance the "
            + "shell's WebViewHost uses), or neither.");
    }

    /// <summary>What a session browser does with one intercepted request.</summary>
    internal enum SessionRequestAction
    {
        /// <summary>Not ours — let WebView2 fetch it.</summary>
        Pass,

        /// <summary>The app's <see cref="SessionBrowserOptions.RequestFilter"/> refused it: empty 403.</summary>
        Block,

        /// <summary>It addresses the app's own bundle: serve it from the resource provider.</summary>
        ServeBundle,
    }

    /// <summary>
    /// The request-layer DECISION for a session browser, split out of the event handler so the rule is
    /// unit-testable. THE ORDER IS THE INVARIANT: the filter is consulted BEFORE the bundle, so serving
    /// from our own provider can never override a policy the app stated. ONE decision rather than two
    /// handlers, because two <c>WebResourceRequested</c> subscriptions both assigning
    /// <c>args.Response</c> is last-writer-wins by subscription order.
    /// </summary>
    /// <param name="requestUri">The raw <c>e.Request.Uri</c>.</param>
    /// <param name="pageSource">The raw <c>core.Source</c> — may be empty or <c>about:blank</c>.</param>
    /// <param name="filter">The app's blocking policy, or null.</param>
    /// <param name="bundlePrefix">The virtual-host prefix from <c>WebViewBundleServing.Prefix</c>, or null.</param>
    /// <param name="onFilterError">Receives a throw from <paramref name="filter"/>; the request is then allowed.</param>
    internal static SessionRequestAction DecideRequest(string? requestUri, string? pageSource,
                                                       Func<Uri, Uri?, bool>? filter, string? bundlePrefix,
                                                       Action<Exception>? onFilterError = null)
    {
        if (filter is not null && SessionPolicy.ShouldBlockRequest(requestUri, pageSource, filter, onFilterError))
            return SessionRequestAction.Block;

        if (bundlePrefix is not null && requestUri is not null
            && requestUri.StartsWith(bundlePrefix, StringComparison.OrdinalIgnoreCase))
            return SessionRequestAction.ServeBundle;

        return SessionRequestAction.Pass;
    }

    /// <summary>
    /// Wire the ONE <c>WebResourceRequested</c> handler this session needs: the app's blocking filter
    /// and/or its own packaged bundle, plus any disk-folder mappings. UI-thread hot path.
    /// </summary>
    private static void AttachResourceHandling(CoreWebView2 core, CoreWebView2Environment env,
                                               SessionBrowserOptions options)
    {
        var webView2 = options as WebView2SessionBrowserOptions;
        // Handled by WebView2 itself — no interception, so no ordering questions against the below.
        foreach (var mapping in webView2?.FolderMappings ?? [])
            core.SetVirtualHostNameToFolderMapping(mapping.HostName, mapping.FolderPath, mapping.AccessKind);

        var filter = options.RequestFilter;
        var bundlePrefix = WebViewBundleServing.Prefix(webView2?.VirtualHost, webView2?.ResourceProvider);
        if (filter is null && bundlePrefix is null) return;

        // ONE filter registration, widened only as far as needed: a blocking policy must see every
        // request; a bundle alone only needs its own prefix.
        core.AddWebResourceRequestedFilter(
            filter is not null ? "*" : bundlePrefix + "*", CoreWebView2WebResourceContext.All);

        // ONCE per session. The filter runs on every subresource of every page, so a predicate that
        // throws for one shape would otherwise write a log line per image on the page.
        var filterErrorReported = 0;
        void ReportFilterError(Exception ex)
        {
            if (Interlocked.Exchange(ref filterErrorReported, 1) != 0) return;
            SessionLog.Try(options.Log, l => l.LogError(ex,
                "The session's RequestFilter threw and the request was ALLOWED (fail-open). Every later "
                + "throw from it is also allowed and will not be logged again — if this filter is your "
                + "blocking policy, it is not blocking."));
        }

        core.WebResourceRequested += (_, e) =>
        {
            var uri = e.Request.Uri;
            switch (DecideRequest(uri, core.Source, filter, bundlePrefix, ReportFilterError))
            {
                case SessionRequestAction.Block:
                    e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
                    break;
                case SessionRequestAction.ServeBundle:
                    // The SAME implementation the app shell serves its frontend with. The log sink is the
                    // session's own, guarded, because this body runs inside a WebView2 event.
                    WebViewBundleServing.Serve(e, env, webView2!.ResourceProvider!, uri, bundlePrefix!,
                        message => SessionLog.Try(options.Log, l => l.LogDebug("{Message}", message())));
                    break;
            }
        };
    }

    /// <summary>
    /// The session's own event policies. <c>WebViewHost</c>'s versions must NOT be shared: an app shell
    /// opens external links in the system browser, an unattended session opens nothing at all.
    /// </summary>
    private static void WireSessionPolicies(CoreWebView2 core, SessionBrowserOptions options,
                                            Action<CoreWebView2ProcessFailedEventArgs>? onProcessFailed)
    {
        // A pooled/off-screen page calling window.open() would otherwise get a REAL, visible WebView2
        // popup in an app that has no session UI. Every diagnostic below goes through SessionLog: these
        // bodies run inside WebView2 events with no caller on the stack, so an app logger that throws IS
        // an unhandled UI-thread exception.
        core.NewWindowRequested += (_, e) =>
        {
            var request = SessionPolicy.Decide(options.OnWindowRequest,
                new SessionWindowRequest(e.Uri ?? string.Empty, e.IsUserInitiated),
                ex => SessionLog.Try(options.Log, l => l.LogError(ex, "OnWindowRequest threw; suppressing.")));

            if (request.Allow) return;   // leaving it unhandled is what lets the browser open it
            e.Handled = true;
            SessionLog.Try(options.Log, l => l.LogDebug("Session browser suppressed a new-window request for {Uri}.", e.Uri));
        };

        // 🔴 THE THREE THAT WEDGE. Each is HANDLED even when the app supplies no hook, and that is the
        // whole point: leaving any of them unhandled makes WebView2 raise its OWN modal prompt, and a
        // session's window is off-screen, so nothing can dismiss it and the page stops for good. The
        // defaults are the safe answer to "nobody is watching" — dismiss, cancel, cancel.
        core.ScriptDialogOpening += (_, e) =>
        {
            var dialog = new SessionScriptDialog(
                e.Kind.ToString(), e.Uri ?? string.Empty, e.Message ?? string.Empty,
                e.DefaultText ?? string.Empty);

            SessionPolicy.Decide(options.OnScriptDialog, dialog,
                ex => SessionLog.Try(options.Log, l => l.LogError(ex, "OnScriptDialog threw; dismissing.")));

            if (dialog.Accept)
            {
                if (e.Kind == CoreWebView2ScriptDialogKind.Prompt) e.ResultText = dialog.ResultText;
                e.Accept();
            }
            // Not calling Accept() IS the dismiss.
            //
            // 🔴 THERE IS NO `Handled` ON THIS EVENT — measured against the SDK, its members are
            // Kind/Uri/Message/DefaultText/ResultText/Accept/GetDeferral and nothing else. SUBSCRIBING
            // is what suppresses WebView2's own dialog. So a handler that looks like it does nothing is
            // doing the load-bearing thing, and deleting it as dead code brings the wedge back.
        };

        core.BasicAuthenticationRequested += (_, e) =>
        {
            var challenge = new SessionAuthRequest(e.Uri ?? string.Empty, e.Challenge ?? string.Empty);
            SessionPolicy.Decide(options.OnAuthRequest, challenge,
                ex => SessionLog.Try(options.Log, l => l.LogError(ex, "OnAuthRequest threw; cancelling.")));

            if (challenge.UserName is not null && challenge.Password is not null)
            {
                e.Response.UserName = challenge.UserName;
                e.Response.Password = challenge.Password;
            }
            else
            {
                e.Cancel = true;
            }
            // No `Handled` here either — same rule as the dialog above: subscribing is the suppression.
        };

        core.ClientCertificateRequested += (_, e) =>
        {
            var offered = e.MutuallyTrustedCertificates;
            var request = new SessionCertificateRequest(e.Host ?? string.Empty, e.Port,
                [.. offered.Select(c => c.Subject ?? string.Empty)]);
            SessionPolicy.Decide(options.OnCertificateRequest, request,
                ex => SessionLog.Try(options.Log, l => l.LogError(ex, "OnCertificateRequest threw; cancelling.")));

            if (request.SelectedIndex is { } index && index >= 0 && index < offered.Count)
            {
                e.SelectedCertificate = offered[index];
            }
            else
            {
                // Cancel rather than "continue without one": continuing prompts the user on some
                // servers, which is the hang again by another route.
                e.Cancel = true;
            }
            e.Handled = true;
        };

        core.PermissionRequested += (_, e) =>
        {
            var request = SessionPolicy.Decide(options.OnPermissionRequest,
                new SessionPermissionRequest(e.PermissionKind.ToString(), e.Uri ?? string.Empty, e.IsUserInitiated),
                ex => SessionLog.Try(options.Log, l => l.LogError(ex, "OnPermissionRequest threw; denying.")));

            e.State = request.Allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            e.Handled = true;
            SessionLog.Try(options.Log, l => l.LogDebug("Session browser {Decision} permission {Kind}.",
                request.Allow ? "granted" : "denied", e.PermissionKind));
        };

        // A dead renderer is otherwise INVISIBLE here (see onProcessFailed's docs).
        core.ProcessFailed += (_, e) =>
        {
            // 🔴 EVERYTHING is logged; only a TERMINAL kind is reported. `ProcessFailed` fires for the
            // whole Chromium process tree, and most of it is routine and self-healing: a GPU-driver TDR
            // raises GpuProcessExited on a perfectly live page, and RenderProcessUnresponsive fires while
            // a renderer is merely busy. Treating those as "the renderer died" throws away a whole warm
            // pool. The DIAGNOSTIC fields go in the line because sessions run unattended, so this is the
            // only signal an adopter gets.
            SessionLog.Try(options.Log, l => l.LogWarning(
                "Session browser process failed: {Kind} ({Reason}), exit code {ExitCode}, process '{Process}'"
                + ", failing module '{Module}'.",
                e.ProcessFailedKind, e.Reason, e.ExitCode,
                string.IsNullOrWhiteSpace(e.ProcessDescription) ? "(unnamed)" : e.ProcessDescription,
                string.IsNullOrWhiteSpace(e.FailureSourceModulePath) ? "(none)" : e.FailureSourceModulePath));

            if (!IsTerminal(e.ProcessFailedKind)) return;

            try { onProcessFailed?.Invoke(e); }
            catch (Exception ex)
            {
                // Reporting a crash must not itself crash the UI thread.
                SessionLog.Try(options.Log, l => l.LogError(ex, "OnProcessFailed callback threw."));
            }
        };
    }

    /// <summary>
    /// Forward what the browser REPORTS onto the app's bus, scoped by this instance's id. Wires nothing
    /// when no bus is configured.
    /// <para>
    /// ⚠ <b>Observation only — no handler here changes what the browser does.</b> Policy lives in
    /// <see cref="WireSessionPolicies"/>; a session type that also wants to act on an event subscribes
    /// its own handler alongside.
    /// </para>
    /// </summary>
    private static void WireSessionEvents(CoreWebView2 core, SessionBrowserOptions options,
                                          Func<string?>? sessionScope)
    {
        if (options.Events is not { } bus) return;

        // ONE guard for every site below: reading the args can throw (a disposed response view, a
        // non-string web message), and an escape from a WebView2 event is fatal (see SessionLog). The
        // bus isolates a throwing SUBSCRIBER; what it cannot protect is building the payload.
        void Publish(string type, Func<object?> payload, bool coalesce = false)
        {
            try
            {
                bus.Emit(new EventMessage
                {
                    Module = SessionEvents.Module,
                    Type = type,
                    Scope = sessionScope?.Invoke(),
                    Payload = payload(),
                    // Only for the two whose payload is a full SNAPSHOT of "where am I"; the others are
                    // discrete happenings and coalescing them would lose events.
                    CoalesceKey = coalesce ? type : null,
                });
            }
            catch (Exception ex)
            {
                SessionLog.Try(options.Log, l => l.LogError(ex, "Publishing session event {Type} failed.", type));
            }
        }

        // Read from `core`, not the event args: NavigationCompleted's args carry no Uri at all, and
        // after a redirect chain the address the navigation started for is not where the page ended up.
        SessionSource Where() => new(core.Source ?? string.Empty, core.DocumentTitle ?? string.Empty);

        core.NavigationStarting += (_, e) => Publish(SessionEvents.NavigationStarting,
            () => new SessionSource(e.Uri ?? string.Empty, core.DocumentTitle ?? string.Empty));

        core.NavigationCompleted += (_, e) => Publish(SessionEvents.NavigationCompleted,
            () => new SessionNavigationResult(core.Source ?? string.Empty, e.IsSuccess, e.WebErrorStatus.ToString()));

        core.DOMContentLoaded += (_, _) => Publish(SessionEvents.DomContentLoaded, () => Where());

        core.SourceChanged += (_, _) => Publish(SessionEvents.SourceChanged, () => Where(), coalesce: true);

        core.DocumentTitleChanged += (_, _) => Publish(SessionEvents.TitleChanged, () => Where(), coalesce: true);

        core.WindowCloseRequested += (_, _) => Publish(SessionEvents.WindowCloseRequested, () => null);

        core.WebMessageReceived += (_, e) =>
        {
            // Prefer the string form, FALL BACK to raw JSON: a page posting an object rather than a
            // string is ordinary — `postMessage({type:'x'})`.
            string? message = null;
            try { message = e.TryGetWebMessageAsString(); }
            catch (ArgumentException)
            {
                try { message = e.WebMessageAsJson; } catch (ArgumentException) { /* neither form */ }
            }
            if (message is null) return;
            Publish(SessionEvents.WebMessage, () => new SessionWebMessage(message));
        };

        core.DownloadStarting += (_, e) => Publish(SessionEvents.DownloadStarting, () =>
        {
            var name = Path.GetFileName(e.ResultFilePath ?? string.Empty);
            return new DownloadHit(e.DownloadOperation.Uri, string.IsNullOrEmpty(name) ? null : name);
        });

        // Published for EVERY kind, unlike the onProcessFailed callback; `Terminal` separates the two.
        core.ProcessFailed += (_, e) => Publish(SessionEvents.ProcessFailed,
            () => new SessionProcessReport(e.ProcessFailedKind.ToString(), e.Reason.ToString(), e.ExitCode,
                                           IsTerminal(e.ProcessFailedKind)));

        if (options.ObserveResponse is not { } wanted) return;

        core.WebResourceResponseReceived += (_, e) =>
        {
            // The predicate runs OUTSIDE Publish's guard: it is app code on the per-subresource path, so
            // it gets its own guard and a throw means "do not report" rather than "report everything".
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;
            try { if (!wanted(uri)) return; }
            catch (Exception ex)
            {
                SessionLog.Try(options.Log, l => l.LogError(ex, "ObserveResponse threw; not reporting {Uri}.", uri));
                return;
            }

            if (options.ResponseBodySample <= 0)
            {
                Publish(SessionEvents.ResponseReceived, () => Describe(e, string.Empty));
                return;
            }

            // Fire-and-forget: the body arrives asynchronously, so the event is published LATER than the
            // header-only one, and nothing awaits it — the method guards itself throughout.
            _ = PublishWithBodyAsync(e, Math.Min(options.ResponseBodySample, SessionPolicy.MaxBodySample));
        };

        // Headers materialised EAGERLY: the response view is only valid while the handler (and the
        // synchronous head of the async read) is on the stack, so a lazy sequence handed to a subscriber
        // would read freed COM state.
        SessionResponse Describe(CoreWebView2WebResourceResponseReceivedEventArgs args, string body)
        {
            var response = args.Response;
            List<KeyValuePair<string, string>> headers = [.. response.Headers];
            return new SessionResponse(args.Request.Uri, response.StatusCode,
                                       response.ReasonPhrase ?? string.Empty, headers, body);
        }

        async Task PublishWithBodyAsync(CoreWebView2WebResourceResponseReceivedEventArgs args, int limit)
        {
            try
            {
                // BEFORE the first await, so it still runs inside the event's own window.
                var described = Describe(args, string.Empty);
                var body = string.Empty;
                try
                {
                    await using var stream = await args.Response.GetContentAsync().ConfigureAwait(true);
                    if (stream is not null)
                    {
                        using var reader = new StreamReader(stream);
                        var buffer = new char[limit];
                        var read = await reader.ReadBlockAsync(buffer, 0, limit).ConfigureAwait(true);
                        body = new string(buffer, 0, read);
                    }
                }
                catch (Exception ex)
                {
                    // Content already consumed, or still streaming. Report the response ANYWAY with an
                    // empty sample — the URL, status and headers are what most subscribers came for.
                    SessionLog.Try(options.Log, l => l.LogDebug(ex, "No body sample for {Uri}.", args.Request.Uri));
                }

                Publish(SessionEvents.ResponseReceived, () => described with { BodySample = body });
            }
            catch (Exception ex)
            {
                // Nothing observes this task, so an escape here would be an unobserved exception.
                SessionLog.Try(options.Log, l => l.LogError(ex, "Publishing a response with its body failed."));
            }
        }
    }

    /// <summary>
    /// Does this failure mean the SESSION is dead, as opposed to something Chromium recovers from by
    /// itself? An allow-list of two: everything else in the enum is either auxiliary (GPU, utility,
    /// sandbox helper, plugin) or recoverable — an unresponsive renderer is ALIVE, and an
    /// out-of-process iframe dying leaves the main document running.
    /// </summary>
    internal static bool IsTerminal(CoreWebView2ProcessFailedKind kind) =>
        kind is CoreWebView2ProcessFailedKind.RenderProcessExited
             or CoreWebView2ProcessFailedKind.BrowserProcessExited;

}
