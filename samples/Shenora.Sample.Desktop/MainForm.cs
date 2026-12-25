using Shenora;
using Shenora.Windows;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;
using Shenora.Core.Events;
using Shenora.Core.Sessions;
using Shenora.Core.Shell;
using Shenora.Core.Ipc;
using Shenora.Sample.Logic;

namespace Shenora.Sample.Desktop;

/// <summary>
/// The sample main window — since P4 a FRAMELESS <see cref="OptimizedForm"/>: the page renders
/// its own title bar and drives the window over the <c>WINDOW</c> IPC module
/// (<see cref="WindowCommandModule"/>); drop zones overlay page elements
/// (<see cref="DropZoneManager"/>); a tray icon (launcher-style, no close-to-tray so the e2e's
/// graceful close still exits) rounds out the native surface. The IPC bridge keeps its intended
/// order — construct before init (event buffering), attach after init, before navigation.
/// </summary>
public sealed class MainForm : OptimizedForm
{
    /// <summary>One background everywhere — form, WebView2, splash, page CSS, and the DWM border.</summary>
    public static readonly Color Background = Color.FromArgb(31, 31, 31);

    private readonly WebViewHost _host;
    private readonly SplashPanel _splash;
    private readonly WebView2Control _webView;
    private readonly WebViewIpcBridge _bridge;
    private readonly DropZoneManager _dropZones;
    private readonly TrayIcon _tray;
    private readonly RenderSessionPool _renderPool;

    private readonly StreamModule _streams;
    private readonly System.Windows.Forms.Timer _tickTimer;
    private int _tickCount;

    public MainForm(WebViewHostOptions hostOptions, IMessageDispatcher dispatcher, IEventBus eventBus, ShenoraPaths paths,
        ISessionHost sessionHost)
        : base(new OptimizedFormOptions
        {
            FramelessChrome = true,
            BackColor = Background,
            DwmBorderColor = Background, // border line matches the app edge → no visible frame
            // P5.6 hybrid chrome: the window owns the three caption-button pixels and paints them.
            NativeCaptionButtons = true,
        })
    {
        Text = "Shenora Sample";
        MinimumSize = new Size(640, 420);

        _webView = new WebView2Control { Dock = DockStyle.Fill };
        Controls.Add(_webView);

        // P5.6 hybrid chrome. The page keeps its title bar, its drag and its theme; only the
        // three-button cluster stops being page-drawn — the window cuts that rect out of whatever
        // covers it, so the OS routes real mouse input to the form, which is the whole reason Snap
        // Layouts works at all.
        //
        // The kit paints the buttons; these colours are ours (D13 — same split as TrayMenuColors).
        // Surface MUST match the page's title-bar background (#252525 in App.tsx) or the cut-out
        // shows as a visible seam beside the buttons.
        CaptionButtonColors = new CaptionButtonColors
        {
            Surface = Color.FromArgb(37, 37, 37),
            Hover = Color.FromArgb(47, 47, 47),
            Pressed = Color.FromArgb(58, 58, 58),
            Glyph = Color.FromArgb(236, 234, 242),
            CloseHover = Color.FromArgb(196, 43, 28),
            ClosePressed = Color.FromArgb(163, 36, 23),
            CloseGlyphHot = Color.White,
        };
        // Until the page reports its rects, the window holds the system's own cluster at its top right, so
        // the buttons are live behind the SPLASH and a slow or failing page still leaves a closable window.

        _splash = new SplashPanel(new SplashPanelOptions { BackColor = Background });
        Controls.Add(_splash);
        _splash.BringToFront();

        // Native events → React: a 1 Hz tick emitted on the app's event bus; the bridge forwards
        // it to the page as a batched notification. Started on the client's ready handshake so
        // the first tick is never wasted on an unsubscribed page.
        _tickTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _tickTimer.Tick += (_, _) => _ = eventBus.EmitAsync("SAMPLE", "TICK",
            new { Count = ++_tickCount, At = DateTimeOffset.Now.ToString("HH:mm:ss") });

        // Drop zones: transparent overlays synced to the page's zone elements (real OS paths).
        _dropZones = new DropZoneManager(new DropZoneManagerOptions
        {
            WebView = _webView,
            ParentForm = this,
            EventBus = eventBus,
        });

        // P5: a pool of driveable OFF-SCREEN browser sessions anchored on this form's UI thread.
        // Its own profile directory — never the main WebView2's user-data folder (two
        // environments over one folder fight for the browser lock). The guard demonstrates the
        // SSRF policy seam: session URLs are data-driven, and this demo only renders local pages.
        _renderPool = new RenderSessionPool(new RenderSessionPoolOptions
        {
            // The shell's browsers: UseWindows registered WebView2 ones, on this window's thread (D91).
            Host = sessionHost,
            // WebView2's own options, since this session serves the app's own bundle (below).
            Browser = new WebView2SessionBrowserOptions
            {
                ProfileDirectory = Path.Combine(paths.DataArea("sessions"), "render"),
                KeepAliveInBackground = true, // off-screen pages must keep their JS running
                // E1: hand the session the SAME bundle the shell serves, so a PACKAGED build can
                // render its own frontend off-screen. Without it the session browser has its own
                // environment with no serving at all, and `https://sample.local/...` came up as
                // WebView2's "can't reach this page" — see the STREAM session below for the same pair.
                VirtualHost = hostOptions.VirtualHost,
                ResourceProvider = hostOptions.ResourceProvider,
            },
            Capacity = 2,
            // Same fix as the STREAM guard below, same bug: `IsLoopback` alone refuses this app's own
            // packaged origin, so the demo was silently dev-only.
            NavigationGuard = (uri, _) =>
                Task.FromResult(uri.IsLoopback || uri.Host == "sample.local"),
        });

        // The window-facing facades need the live form, so they map HERE — late registration is
        // supported and safe while requests are in flight (the dispatcher rebuilds its pipeline under a
        // lock). No downcast: every mapping helper composes on IMessageDispatcher itself.
        //
        // This used to read `if (dispatcher is MessageDispatcher concrete) { … }` with no else, because
        // the interface exposed only dispatch/send. That silently dropped all three modules below for
        // any composition that registered a different IMessageDispatcher or wrapped it in a decorator —
        // and the symptom was the frameless title bar simply not working, with no error anywhere.
        {
            dispatcher.MapModule(new WindowCommandModule(new WindowCommandOptions
            {
                Window = this,
                ToggleMaximize = ToggleMaximize,      // the frameless manual work-area path
                IsMaximized = () => AppPlacement == WindowPlacement.Maximized,   // WindowState never reflects it
                // P5.6: let the OS treat the page-drawn caption buttons as real ones, so Windows 11
                // offers Snap Layouts on maximize. The page reports its rects in CSS px relative to
                // the WebView2; the facade converts and this hands them to the window.
                CoordinateSpace = _webView,
                SetCaptionButtons = SetCaptionButtons,
            }));
            dispatcher.MapModule(new DropZoneModule(_dropZones));

            dispatcher.MapRenderProbe(_renderPool);

            // ── P5.5 H9.5: the SEAM TEST for StreamingSession ────────────────────────────────────
            // The routes are portable app logic (StreamModule); what only this shell can say is here: its browser,
            // its profile, its bundle and where a stream may go.
            _streams = new StreamModule(sessionHost, new WebView2SessionBrowserOptions
            {
                ProfileDirectory = Path.Combine(paths.DataArea("sessions"), "stream"),
                KeepAliveInBackground = true, // off-screen, but it must keep painting
                // E1, and this is the demo that FOUND it: with the navigation guard fixed
                // the session navigated happily to the packaged app's own virtual host and
                // then rendered WebView2's "can't reach this page", because a session
                // browser's environment carries none of the shell's serving. Passing the
                // shell's own pair through is the whole adopter recipe — note it is the
                // SAME provider instance, so the session's requests hit a warm cache.
                VirtualHost = hostOptions.VirtualHost,
                ResourceProvider = hostOptions.ResourceProvider,
                // A blocking policy AND the app's own bundle on one session — the
                // combination, because it takes a DIFFERENT code path: with a filter the
                // host intercepts every request ("*") rather than just the bundle prefix,
                // and the filter is consulted FIRST. So this doubles as the test that a
                // sane policy stays QUIET on the app's own origin: block cross-host
                // subresources, which is the shape an adopter actually writes. If the
                // order or the wide registration were wrong, the pane would go blank.
                RequestFilter = (request, page) =>
                    page is not null
                    && !string.Equals(request.Host, page.Host, StringComparison.OrdinalIgnoreCase),
            },
            // Allow the app's OWN origin, whichever it is — loopback while the dev server
            // is serving, the virtual host once packaged. `IsLoopback` alone was the bug:
            // it silently made this demo dev-only, and `dev.mjs sample` runs PACKAGED by
            // default, so the button answered STREAM_REFUSED with no reason anywhere.
            // An adopter copying this guard would inherit exactly that.
            (uri, _) => Task.FromResult(uri.IsLoopback || uri.Host == "sample.local"),
            eventBus, AppCallback.Logger(Console.WriteLine));
            dispatcher.MapModule(_streams);
        }

        // Construct the bridge BEFORE InitializeAsync — bus buffering starts here, so events
        // emitted during the (slow) WebView2 init survive to the first post-ready batch.
        _bridge = new WebViewIpcBridge(_webView, new WebViewIpcBridgeOptions
        {
            Dispatcher = dispatcher,
            EventBus = eventBus,
            Log = AppCallback.Logger(Console.WriteLine),
            // The other end of the MAUI sample's declaration — SAME page contract, different answer.
            // Every name below is something THIS composition actually registered a few lines up
            // (WindowCommandModule, DropZoneModule, SecondaryWindows, TrayIcon, the STA dialogs), which
            // is the discipline the descriptor demands: advertising one the app never mapped renders a
            // button that throws when pressed. The mobile shell answers `[filePicker]` to the same
            // handshake, and one bundle renders correctly against both.
            Shell = new ShellInfo
            {
                Name = "winforms",
                Capabilities =
                [
                    ShellCapability.WindowChrome, ShellCapability.DropZones,
                    ShellCapability.FilePicker, ShellCapability.FolderPicker, ShellCapability.SavePicker,
                    ShellCapability.SecondaryWindows, ShellCapability.Tray,
                ],
            },
            // The parameter is NAMED rather than discarded: the body below needs  for a real
            // discard, and a  lambda parameter shadows it (CS0029 on assignment).
            OnClientReady = readyRequest =>
            {
                // No _dropZones.ClearAll() here any more: the kit clears zones on DOCUMENT CHANGE,
                // which cannot race the page the way a handshake-time reset did. The stream's reset
                // is keyed the same way (ContentLoading, in OnLoadAsync).
                _tickTimer.Start();
                if (LifecycleProbe.On) LifecycleProbe.Start(this, _webView, Path.Combine(paths.DataArea("sessions"), "stream"));
                else _ = RunResourceSeamProbesAsync();

                // There used to be a CaptionButtonStateChanged handler here, pushing hot/pressed to
                // the page as a CAPTION_BUTTON_STATE event so its CSS could render the affordance.
                // P5.6's hybrid retired it: the window now CLIPS those pixels out of the WebView2 and
                // paints the buttons itself (see CaptionButtonClip below), so anything the page drew
                // there is invisible and the state is the window's own business. The kit keeps the
                // callback for the un-clipped mode — a form whose caption strip no web view covers.
            },
        });

        // Launcher-style tray (no close-to-tray: closing exits — keeps the e2e's graceful close).
        _tray = new TrayIcon(new TrayIconOptions
        {
            Window = this,
            CloseToTray = false,
            MenuColors = new TrayMenuColors
            {
                Surface = Background,
                Hover = Color.FromArgb(50, 50, 50),
                Border = Color.FromArgb(60, 60, 60),
                Accent = Color.FromArgb(127, 209, 140),
                Text = Color.FromArgb(236, 237, 242),
                DisabledText = Color.FromArgb(150, 151, 168),
            },
        });

        // The pipeline the APP declared (Program.cs, after Build()) is already on this host's interceptor:
        // it travelled with `hostOptions.Pipeline` and was applied during construction, before anything
        // can navigate. The probe's file route used to be registered HERE, per window — which is what
        // `app.Use…()` replaced (D64), and why this line is now the whole of it.
        _host = new WebViewHost(_webView, hostOptions);

        Load += OnLoadAsync;
    }

    private async Task RunResourceSeamProbesAsync()
    {
        var core = _webView.CoreWebView2;
        if (core is null)
        {
            Console.WriteLine("RANGE SEAM: SKIPPED");
            Console.WriteLine("INTERCEPTOR SEAM: SKIPPED");
            // Said here too, because `dev.mjs media-mse` WAITS for this line: without it a webview that
            // never came up reads as a probe that hung, and costs the caller its whole timeout.
            Console.WriteLine("SEGMENT MSE: SKIPPED - the webview never came up");
            return;
        }

        // Both seams the desktop serves resources through: the app-scheme one (P6.6/P7.1) and the portable
        // interceptor pipeline (D45). Sequentially, because each polls the page for its own global and
        // interleaving them would make a timeout ambiguous.
        try { Console.WriteLine(await RangeSchemeProbe.RunAsync(core).ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"RANGE SEAM: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }

        try { Console.WriteLine(await InterceptorProbe.RunAsync(core).ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"INTERCEPTOR SEAM: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }

        // Whether an ABANDONED response body is disposed — a leak question the range probe cannot answer,
        // because all four of its requests are drained. After it, so a 32 MiB body cannot skew its timings.
        try { Console.WriteLine(await BodyDisposalProbe.RunAsync(core).ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"BODY DISPOSAL: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }

        // Whether a real MediaSource ACCEPTS the fragments the segment tier writes. Everything else that
        // asks about them reads boxes, and ffmpeg — which `dev.mjs media-decode` uses — repairs what it can,
        // so it accepts streams a browser refuses. SKIPPED unless the dev loop named its artifacts.
        try { Console.WriteLine(await SegmentMediaSourceProbe.RunAsync(core).ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"SEGMENT MSE: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }

        // The system media transport surface. Unrelated to the webview, but it belongs on the same
        // startup self-check for the same reason: it is only provable against the real OS.
        try { Console.WriteLine(await PlaybackSessionProbe.RunAsync().ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"PLAYBACK SESSION: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }

        // The host-owned player (D54), for the same reason as the line above: Media Foundation is only
        // provable against the real platform. AFTER the transport probe, because both touch the audio
        // stack and two of them at once would make either result unreadable.
        try { Console.WriteLine(await MediaPlayerProbe.RunAsync().ConfigureAwait(true)); }
        catch (Exception ex) { Console.WriteLine($"MEDIA PLAYER: FAIL - probe threw {ex.GetType().Name}: {ex.Message}"); }
    }

    private async void OnLoadAsync(object? sender, EventArgs e)
    {
        // Actionable install prompt instead of an obscure EnsureCoreWebView2Async failure.
        if (!WebViewEnvironment.IsRuntimeAvailable())
        {
            MessageBox.Show(
                "The WebView2 Runtime is not installed.\n\n" +
                "Install the Evergreen WebView2 Runtime from Microsoft and start the app again.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        try
        {
            await _host.InitializeAsync();
            // Attach after init (the core must exist), BEFORE Navigate — hooking after
            // navigation would lose the page's earliest messages.
            _bridge.Attach();
            // A stream belongs to the page that STARTED it, and this is a new document.
            //
            // Found by RUNNING the sample: the viewer's React unmount cleanup is NOT enough,
            // because effect cleanups DO NOT RUN on a full page reload (F5, a Vite HMR reload,
            // a navigation) — the page simply goes away. The session kept streaming into a
            // channel nobody read, and every later START answered STREAM_ALREADY_RUNNING for
            // the rest of the process. Only the host can observe a reload; the page can only
            // report an in-page unmount.
            _webView.CoreWebView2.ContentLoading += (_, _) => _streams.PageGone();
            _webView.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (_splash.IsDisposed) return;
                Controls.Remove(_splash);
                _splash.Dispose();
                if (!args.IsSuccess)
                {
                    // Never leave a silent dark window with a spinning splash — say what failed
                    // (typical: Vite not running in dev, or an empty wwwroot in a fresh clone).
                    MessageBox.Show(
                        $"The frontend failed to load ({args.WebErrorStatus}).\n\n" +
                        "Dev mode needs the Vite server (dev.mjs vite); packaged mode needs the " +
                        "bundle built (npm run build in samples/Shenora.Sample.Web) before the app build.",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            _host.Navigate();
        }
        catch (OperationCanceledException)
        {
            // The window was closed while WebView2 started: no failure, and nobody to show a box to.
        }
        catch (Exception ex)
        {
            // The init-timeout guard and navigation config errors both land here with actionable
            // messages — surface them instead of leaving a silent dark window.
            MessageBox.Show(ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Stop the flush timer + detach before the WebView goes down (the source app's
            // transport once kept posting into a torn-down WebView for the process lifetime).
            _tickTimer.Dispose();
            _dropZones.Dispose();
            _bridge.Dispose();
            _tray.Dispose();
            _renderPool.Dispose();
            // Fire-and-forget is right on the UI teardown path: DisposeAsync completes the frame
            // channel FIRST (so the pump below unwinds) and only then posts the UI cleanup, which a
            // stopped message loop may never run — awaiting it here could hang the close.
            _streams.PageGone();
        }
        base.Dispose(disposing);
    }
}
