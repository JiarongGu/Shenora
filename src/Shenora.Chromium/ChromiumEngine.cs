using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shenora.Chromium.Host;
using Shenora.Chromium.Interop;
using Shenora.Chromium.Serving;
using Shenora.Core.Events;
using Shenora.Core.Ipc;
using Shenora.Core.Shell;
using Shenora.Core.WebView;

namespace Shenora.Chromium;

/// <summary>
/// Inputs for <see cref="ChromiumEngine"/>. The names match <see cref="ChromiumHostOptions"/> where the concept is the
/// same: where the pages come from is the app's, whichever host shows them.
/// </summary>
public sealed class ChromiumEngineOptions
{
    /// <summary>
    /// The folder the app's bundle is served from, at <c>https://{VirtualHost}/</c>. Nothing outside it is reachable.
    /// This or <see cref="ResourceProvider"/>, unless every page comes from <see cref="DevUrl"/>.
    /// </summary>
    public string? ContentRoot { get; init; }

    /// <summary>
    /// The app's bundle from a provider — an <see cref="EmbeddedResourceProvider"/> serves one built into the app's
    /// assembly — at <c>https://{VirtualHost}/</c>, as <see cref="ContentRoot"/> serves a folder. One or the other. A
    /// file comes whole: byte ranges are <see cref="ContentRoot"/>'s.
    /// </summary>
    public IWebViewResourceProvider? ResourceProvider { get; init; }

    /// <summary>
    /// What a page load that finds nothing shows: this path in the bundle, answered with status 404. Null, or a bundle
    /// without it, shows the kit's page (<see cref="WebViewResourceResponse.NotFoundDocument"/>). A <c>fetch()</c>, a
    /// script or an image that finds nothing still gets the plain 404.
    /// </summary>
    public string? NotFoundPage { get; init; } = "404.html";

    /// <summary>The pages in development (a dev server such as Vite). Ignored outside development.</summary>
    public string? DevUrl { get; init; }

    /// <summary>The host of the app's own origin. The pages are served from <c>https://{VirtualHost}/</c>.</summary>
    public string VirtualHost { get; init; } = "app.local";

    /// <summary>Development: CEF reads command-line switches, and <see cref="DevToolsPort"/> opens. Null = the app's
    /// environment.</summary>
    public bool? IsDevelopment { get; init; }

    /// <summary>Chrome DevTools' port, in development only. 0 = none.</summary>
    public int DevToolsPort { get; init; }

    /// <summary>Where CEF keeps its profile, cache and log. Null = the app's data area <c>chromium</c>.</summary>
    public string? UserDataFolder { get; init; }

    /// <summary>The language of the pages (<c>navigator.language</c>, and <c>Intl</c>'s default) and of Chromium's own
    /// menus and dialogs, such as <c>zh-CN</c>. Null = the OS's UI language, as WebView2 follows it.</summary>
    public string? Locale { get; init; }

    /// <summary>What the ready handshake tells each page this host is and can do (D36).</summary>
    public ShellInfo? Shell { get; init; }

    /// <summary>Whether the user can zoom a page (Ctrl+wheel, Ctrl+plus, Ctrl+minus, Ctrl+0, a pinch). Off by default: the
    /// same name, default and meaning as <see cref="ChromiumHostOptions.AllowZoom"/>.</summary>
    public bool AllowZoom { get; init; }

    /// <summary>
    /// Replaces the default download policy for every page (downloads are CANCELED and logged, D84): the same hook, and the
    /// same contract, as <see cref="ChromiumHostOptions.OnDownloadStarting"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumDownloadRequest, bool>? OnDownloadStarting { get; init; }

    /// <summary>
    /// Tells the app how the page's downloads are going: each change in the bytes written or the state, and the last one,
    /// which is <see cref="ChromiumDownloadState.Complete"/>, <see cref="ChromiumDownloadState.Canceled"/> or
    /// <see cref="ChromiumDownloadState.Interrupted"/>. It never takes or refuses a download.
    /// <para>
    /// ⚠ A download <see cref="OnDownloadStarting"/> cancelled also reports, as <see cref="ChromiumDownloadState.Canceled"/>
    /// with an empty <see cref="ChromiumDownloadProgress.FilePath"/>, and the first update of any download can arrive before
    /// that hook runs. Tell yours apart by <see cref="ChromiumDownloadProgress.Id"/> and a path. A throw is logged and
    /// ignored. CEF's UI thread: return at once.
    /// </para>
    /// </summary>
    public Action<ChromiumDownloadProgress>? OnDownloadProgress { get; init; }

    /// <summary>
    /// Replaces the default permission policy for every page: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnPermissionRequested"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumPermissionRequest, bool>? OnPermissionRequested { get; init; }

    /// <summary>
    /// Told when a page's renderer process ends: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnProcessFailed"/>. CEF's UI thread.
    /// </summary>
    public Func<ChromiumProcessReport, bool>? OnProcessFailed { get; init; }

    /// <summary>
    /// Told that a page is gone (replaced by another document, its renderer ended, its browser closed): the same hook, and the
    /// same contract, as <see cref="ChromiumHostOptions.OnPageEnded"/>. CEF's UI thread, which is not the host's: return at once.
    /// </summary>
    public Action<ChromiumPageEnded>? OnPageEnded { get; init; }

    /// <summary>
    /// Asked when a page itself navigates to an address with a certificate error: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnCertificateError"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumCertificateError, bool>? OnCertificateError { get; init; }

    /// <summary>
    /// Asked when a page opens a file dialog: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnFileDialog"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumFileDialogRequest, bool>? OnFileDialog { get; init; }

    /// <summary>
    /// Asked when a page meets an HTTP authentication challenge: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnAuthRequest"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumAuthRequest, bool>? OnAuthRequest { get; init; }

    /// <summary>
    /// Asked when a page raises a script dialog: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnScriptDialog"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumScriptDialogRequest, bool>? OnScriptDialog { get; init; }

    /// <summary>
    /// Asked when a server wants a client certificate: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnClientCertificateRequest"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumClientCertificateRequest, bool>? OnClientCertificateRequest { get; init; }

    /// <summary>
    /// Asked when a page tries to open a window of its own: the same hook, and the same contract, as
    /// <see cref="ChromiumHostOptions.OnPopupRequested"/>. CEF's UI thread: answer at once.
    /// </summary>
    public Func<ChromiumPopupRequest, bool>? OnPopupRequested { get; init; }
}

/// <summary>
/// Chromium for a host that owns its own UI thread, a WinForms app above all (D83): CEF runs its message loop on a
/// thread of its own, the host's thread stays the host's, and each page's IPC is dispatched on it. Pages are
/// <see cref="ChromiumChildBrowser"/>s. The Chromium shell (<c>UseChromium</c>) does not use this; it runs CEF's loop
/// on the main thread itself.
/// <para>
/// ⚠ <b>Three calls, in order, on the app's main thread.</b> <see cref="RunIfSubprocess"/> first, before anything else
/// the app does; <see cref="Start"/> once, before any browser; and <see cref="Stop"/> last, once every browser has
/// closed, on the thread that called <see cref="Start"/>. CEF cannot start again in the same process.
/// </para>
/// </summary>
public sealed class ChromiumEngine
{
    private readonly ChromiumEngineOptions _options;
    private readonly ILogger<ChromiumEngine>? _log;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lock = new();
    private ChromiumApp? _cefApp;
#if CEF_WINDOWS
    private WindowsSessionEnd? _sessionEnd;
#endif
    private ShenoraApplication? _app;
    private bool _isDevelopment;
    private ChromiumPages? _pages;
    private ChromiumColorSchemes? _colorSchemes;   // the app's colour scheme on Chromium's context, when the host shell has one
    private readonly HashSet<ChromiumChildBrowser> _browsers = [];
    private int _state;   // 0 new, 1 running, 2 stopped

    /// <summary>How long <see cref="Stop"/> waits for browsers still closing.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <param name="options">Where the pages come from, where CEF keeps its cache, and development settings.</param>
    /// <param name="log">Diagnostics.</param>
    public ChromiumEngine(ChromiumEngineOptions options, ILogger<ChromiumEngine>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ContentRoot is not null && options.ResourceProvider is not null)
            throw new ArgumentException($"{nameof(ChromiumEngineOptions.ContentRoot)} and {nameof(ChromiumEngineOptions.ResourceProvider)} "
                + "are two sources for one bundle: set one.", nameof(options));
        _options = options;
        _log = log;
    }

    /// <summary>True between <see cref="Start"/> and <see cref="Stop"/>.</summary>
    public bool IsRunning => Volatile.Read(ref _state) == 1;

    /// <summary>Completes once CEF's context exists, when a browser can be created. Faults when CEF would not
    /// start.</summary>
    public Task Ready => _ready.Task;

    /// <summary>
    /// When THIS process is one of CEF's subprocesses, run as that and return true: the caller exits at once. False in
    /// the app itself. With the build's layout it is always false: started through CEF's launcher the kit's shim runs
    /// every subprocess without .NET, and started without it (<c>dotnet &lt;App&gt;.App.dll</c>, as an IDE may) CEF
    /// is pointed at that launcher for them. It matters for an app laid out some other way that runs an exe of its own
    /// (an apphost), which CEF then starts for each subprocess.
    /// <para>
    /// ⚠ Call it before anything else the app does. A subprocess that went on to run the app would, among other
    /// things, meet the app's single-instance gate and exit without ever rendering.
    /// </para>
    /// </summary>
    /// <param name="exitCode">The subprocess's exit code, when it was one.</param>
    public static bool RunIfSubprocess(out int exitCode)
    {
        exitCode = CefStartup.ExecuteIfSubprocess(new ChromiumApp(() => { }), log: null);
        return exitCode >= 0;
    }

    /// <summary>Start CEF on a message loop of its own. Once, on the app's main thread, before any browser.</summary>
    /// <param name="app">The app: its data area and environment, and the services each page's IPC uses (its
    /// <see cref="IMessageDispatcher"/> and <see cref="IUiDispatcher"/>, and when registered its
    /// <see cref="IEventBus"/> and <see cref="IUrlLauncher"/>).</param>
    /// <exception cref="InvalidOperationException">Started twice, or CEF would not start: the message names its log,
    /// or, when another process of the app owns the engine's data folder, says so (the Windows shell's
    /// single-instance gate normally turns such a launch away first).</exception>
    public void Start(ShenoraApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) throw new InvalidOperationException("The Chromium engine has already been started.");
        _app = app;
        _isDevelopment = _options.IsDevelopment ?? app.Environment.IsDevelopment;
        // A later launch CEF hands this process is answered, so Chromium opens no window of its own here; bringing the
        // app's window forward is the Windows shell's single-instance gate's to do.
        _cefApp = new ChromiumApp(ContextInitialized, relaunched: _ => AppCallback.Log(_log,
            () => "[Shenora.Chromium] Chromium handed this process a later launch of the app", LogLevel.Information));
        try
        {
            CefStartup.Initialize(_cefApp, new CefStartup.Settings(
                _options.UserDataFolder ?? app.Paths.DataArea("chromium"), _isDevelopment, _options.DevToolsPort, BackgroundColor: null,
                MultiThreadedLoop: true) { Locale = _options.Locale });
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _state, 2);
            _ready.TrySetException(ex);
            throw;
        }
        // RunIfSubprocess has no logger to say it, and an app started as `dotnet <App>.App.dll` should hear it.
        if (CefStartup.Sandbox == 0)
            AppCallback.Log(_log, () => "[Shenora.Chromium] Running without CEF's bootstrap launcher: Chromium's sandbox is OFF", LogLevel.Warning);
    }

    // CEF's UI thread, a thread of its own here.
    private void ContextInitialized()
    {
#if CEF_WINDOWS
        // The app's own windows are told of the session's end as well, and the host ends the app: this only keeps Chromium
        // from exiting the process first.
        _sessionEnd = WindowsSessionEnd.Create(() => { }, _log);
#endif
        _ready.TrySetResult();
    }

    /// <summary>
    /// Shut CEF down, on the thread that called <see cref="Start"/>, once its windows are gone. A browser still closing,
    /// as one does just after its parent window was destroyed, is waited for, a few seconds at most. Idempotent, and a
    /// no-op when the engine never started.
    /// <para>
    /// ⚠ It closes no browser itself: close each first (<see cref="ChromiumChildBrowser.Dispose"/>, or by destroying its
    /// parent).
    /// </para>
    /// </summary>
    public void Stop()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 1) != 1) return;
        // Not closed here: a child window's destruction notifies its parent (WM_PARENTNOTIFY), whose thread is very
        // likely the one blocked in this call.
        Task[] closing;
        lock (_lock) closing = [.. _browsers.Select(browser => browser.Closed)];
        _colorSchemes?.Dispose();
        if (closing.Length > 0 && !Task.WaitAll(closing, CloseWait))
            AppCallback.Log(_log, () => $"[Shenora.Chromium] Shutting the Chromium engine down with {closing.Count(t => !t.IsCompleted)} browser(s) still open", LogLevel.Warning);
        else
            AppCallback.Log(_log, () => "[Shenora.Chromium] Shutting the Chromium engine down");
#if CEF_WINDOWS
        // On CEF's thread, which made it and ends with the shutdown; and not while Windows is still telling CEF's windows of
        // the session's end, which the host's form has heard first.
        _sessionEnd?.WaitUntilTold(CloseWait);
        var stopped = new ManualResetEventSlim();   // not disposed: the task may still run after the wait gave up
        if (CefTask.Post(cef_thread_id_t.TID_UI, () => { _sessionEnd?.Dispose(); stopped.Set(); })) stopped.Wait(CloseWait);
#endif
        Cef.cef_shutdown();
    }

    /// <summary>
    /// What every page shares, built as the first browser is made: the origins, the serving with the app's pipeline
    /// applied (which freezes it, D64), the services each page's IPC uses, and the modules that act on the page that
    /// asked. Any thread.
    /// </summary>
    internal ChromiumPages Pages()
    {
        lock (_lock)
        {
            if (_pages is not null) return _pages;
            if (!IsRunning || _app is null) throw new InvalidOperationException("The Chromium engine is not running: call Start first.");

            var origins = ChromiumOrigins.For(_options.VirtualHost, _options.DevUrl, _isDevelopment);
            var interceptor = new ChromiumInterceptor();
            _app.Pipeline.ApplyTo(interceptor);
            var serving = new ChromiumServing(_options.ContentRoot, origins, interceptor,
                _isDevelopment && _options.DevUrl is not null ? new HttpClient() : null, _log, _options.ResourceProvider, _options.NotFoundPage);
            // As the shell does: the first document's first calls run while Chromium routes its request.
            _ = Task.Run(() => AppCallback.Run(() => serving.Warm(origins.App)));
            var services = _app.Services;
            var dispatcher = services.GetRequiredService<IMessageDispatcher>();
            // The app's colour scheme, where the shell hosting this engine has one, on Chromium's own context before its
            // first page, and after each change.
            if (services.GetService<IColorScheme>() is { } scheme)
            {
                var schemes = _colorSchemes = new ChromiumColorSchemes(scheme, work => CefTask.Post(cef_thread_id_t.TID_UI, work));
                CefTask.Post(cef_thread_id_t.TID_UI, () => schemes.Add(ChromiumColorSchemes.ApplyToGlobalContext));
            }
            // Mapped ONCE, acting on the page that asked, under the engine's own name: the app's WebView2 module, if it
            // maps one, keeps the page's name for the WebView2 pages.
            dispatcher.TryMapModule(new ChromiumDropZones(() => ChromiumBrowserContext.Current));
            var root = _isDevelopment && _options.DevUrl is not null ? new Uri(_options.DevUrl) : origins.App;
            return _pages = new ChromiumPages(origins, serving, root, dispatcher, services.GetRequiredService<IUiDispatcher>(),
                services.GetService<IEventBus>(), services.GetService<IUrlLauncher>(), _options.Shell, _log,
                ChromiumPageHooks.From(_options), _options.AllowZoom);
        }
    }

    internal void BrowserOpened(ChromiumChildBrowser browser) { lock (_lock) _browsers.Add(browser); }

    internal void BrowserClosed(ChromiumChildBrowser browser) { lock (_lock) _browsers.Remove(browser); }
}

/// <summary>What every page of a <see cref="ChromiumEngine"/> shares. <c>Root</c> is where a page's path is resolved:
/// the dev server in development, else the app's origin.</summary>
internal sealed record ChromiumPages(ChromiumOrigins Origins, ChromiumServing Serving, Uri Root, IMessageDispatcher Dispatcher,
    IUiDispatcher Ui, IEventBus? Events, IUrlLauncher? Urls, ShellInfo? Shell, ILogger? Log, ChromiumPageHooks? Hooks = null, bool AllowZoom = false);
