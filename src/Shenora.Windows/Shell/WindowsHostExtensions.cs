using System.Runtime.InteropServices;
using Shenora;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shenora.Modules.Platform;
using Shenora.Modules.FileDialog;
using Shenora.Modules.Media;
using Shenora.Core.Sessions;
using Shenora.Core.Shell;
using Shenora.Engine.Files;
using Shenora.Engine.Update;
using Shenora.Chromium;

namespace Shenora.Windows;

/// <summary>Inputs for <see cref="WindowsHostExtensions.UseWindows"/>.</summary>
public sealed class WindowsHostOptions
{
    /// <summary>
    /// Creates the main window once services are available — create it, don't show it or place it. The
    /// runner shows it via the message loop, applying any saved geometry after this factory returns.
    /// </summary>
    public required Func<IServiceProvider, Form> MainForm { get; init; }

    /// <summary>
    /// Process-init settings (DPI mode, crash handling…). Null = defaults with
    /// <see cref="WinFormsBootstrapOptions.ApplicationName"/> filled from the application name.
    /// A provided instance is used as-is.
    /// </summary>
    public WinFormsBootstrapOptions? Bootstrap { get; init; }

    /// <summary>
    /// Single-instance gate, on by default — single-writer databases and the WebView2 user-data lock
    /// corrupt under a second instance. Null for a deliberately multi-instance app.
    /// </summary>
    public SingleInstanceHostOptions? SingleInstance { get; init; } = new();

    /// <summary>Main-window geometry persistence. Null = the app manages its own (or none).</summary>
    public WindowStateHostOptions? WindowState { get; init; }

    /// <summary>The app's colour scheme as it starts: whether it follows the OS's light or dark setting
    /// (<see cref="ColorScheme.System"/>, the default) or is held at one. Registered as <see cref="IColorScheme"/>,
    /// which a <see cref="WebViewHostOptions.ColorSchemeSetting"/> applies to its WebView. Pass the user's saved choice here;
    /// change it later through <see cref="IColorScheme"/>, and save it on its <see cref="IColorScheme.Changed"/>.</summary>
    public ColorScheme ColorScheme { get; init; } = ColorScheme.System;

    /// <summary>Whether the main window plays the system's animations as it opens, closes, minimizes and maximizes
    /// (<see cref="WindowAnimations.System"/>, the default), or appears and goes at once. The main window only: a
    /// secondary window keeps the system's.</summary>
    public WindowAnimations WindowAnimations { get; init; } = WindowAnimations.System;

    /// <summary>When the launcher's startup screen (<see cref="IStartupScreen"/>) is closed: once the main form is
    /// shown, or on the first idle of an app that starts hidden (<see cref="StartupScreenMode.FirstWindow"/>, the
    /// default), or by the app (<see cref="StartupScreenMode.Manual"/>). Nothing happens without a launcher's screen.
    /// ⚠ An app that shows its main form only after work of its own (a loading step) sets Manual and closes it then: the
    /// first idle comes before that form, and would end the screen with nothing in its place.</summary>
    public StartupScreenMode StartupScreen { get; init; } = StartupScreenMode.FirstWindow;

    /// <summary>Test seam: what turns a window's system animations off, given its handle (DWM's attribute cannot be read
    /// back).</summary>
    internal Action<nint>? DisableSystemAnimations { get; init; }

    /// <summary>Test seam: replaces the blocking <c>Application.Run(form)</c> call.</summary>
    internal Action<Form>? MessageLoop { get; init; }

    /// <summary>Test seam: skip <see cref="WinFormsBootstrap.Initialize"/> (process-global, once).</summary>
    internal bool SkipProcessInit { get; init; }
}

/// <summary>Registers the WinForms host loop on a <see cref="ShenoraApplicationBuilder"/>.</summary>
public static class WindowsHostExtensions
{
    /// <summary>
    /// Make this a WinForms-hosted application: registers the runner <see cref="ShenoraApplication.Run"/>
    /// executes — single-instance gate, <see cref="WinFormsBootstrap.Initialize"/>, lifecycle hooks,
    /// main-form creation (+ optional window-state persistence), the message loop, and ordered shutdown.
    /// </summary>
    public static ShenoraApplicationBuilder UseWindows(this ShenoraApplicationBuilder builder,
        WindowsHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IShenoraRunner, WinFormsRunner>();

        // The app's colour scheme, seeded from the options (an app's own registration wins); each WebViewHost given it
        // applies it to its WebView.
        builder.Services.TryAddSingleton<IColorScheme>(sp => new ColorSchemeState(options.ColorScheme, sp.GetService<ILogger<ColorSchemeState>>()));

        // The native desktop services every WinForms app gets (TryAdd — an app registration wins).
        builder.Services.TryAddSingleton<IFormInteraction, FormInteraction>();
        // The launcher's startup screen, from the arguments it started the app with (an app's own registration wins).
        builder.Services.TryAddSingleton<IStartupScreen>(sp =>
            StartupScreen.FromArguments(builder.Args, sp.GetService<ILogger<StartupScreen>>()));
        builder.Services.TryAddSingleton<IShellLauncher, ShellLauncher>();
        builder.Services.TryAddSingleton<IClipboardService, ClipboardService>();
        builder.Services.TryAddSingleton<IFileDialogs>(sp => new FileDialogs(
            new FileDialogsOptions
            {
                Interaction = sp.GetService<IFormInteraction>(),
                PathStore = sp.GetService<IFileDialogPathStore>(),
            },
            sp.GetService<ILogger<FileDialogs>>()));
        // The page's ROUTE to those dialogs, registered here rather than centrally because THIS is where
        // the platform implementation exists (D64): a shell without native dialogs registers neither, and
        // the page learns that from the ready handshake's capability list (D36).
        builder.Services.AddShenoraFileDialogs();

        // Everything below is registered LAZILY, so an app that never asks never pays: each of these
        // constructors builds real machinery (a media pipeline, an audio graph).
        builder.Services.TryAddSingleton<IPlaybackSession>(sp =>
            new WindowsPlaybackSession(sp.GetService<ILogger<WindowsPlaybackSession>>()));

        // "Who is holding this file open?" — a portable contract answered differently per OS (D19/D20); both
        // desktop shells register it (D88).
        // ⚠ REGISTERING IT IS THE WHOLE POINT: unregistered, FileUpdateQueueOptions.LockInspector stays
        // null and a locked file reports "cannot tell" instead of naming the process — and since empty
        // legitimately MEANS "cannot tell", the degraded answer is indistinguishable from the honest one.
        builder.Services.TryAddSingleton<IFileLockInspector, FileLockInspector>();

        // What THIS MACHINE decodes and encodes — the kit ships the QUESTION, never a codec list (D42).
        // Singleton because it caches.
        builder.Services.TryAddSingleton<Shenora.Modules.Media.IMediaCapability>(sp =>
            new WindowsMediaCapability(sp.GetService<ILogger<WindowsMediaCapability>>()));

        // The HOST-OWNED PLAYER (D54) — Media Foundation through Windows.Media.Playback.
        //
        // 🔴 REGISTERED BY ITS OWN TYPE, NOT AS IMediaPlayer. The default IMediaPlayer stays the
        // PAGE-BACKED one (D58), which `useMediaPlayer(ref)` in @shenora/react binds to; grabbing
        // IMediaPlayer here would move audio out of the page's element and land PLAYER_REPORT on a player
        // with no Report to take — MediaPlayerModule short-circuits, so nothing fails, it quietly stops
        // working. So the native player is OPT-IN, resolved by name:
        //
        //     var player = services.GetRequiredService<WindowsMediaPlayer>();
        //     using var link = player.ReportTo(services.GetRequiredService<IPlaybackSession>());
        builder.Services.TryAddSingleton(sp =>
            new WindowsMediaPlayer(sp.GetService<ILogger<WindowsMediaPlayer>>()));

        // D20: expose the PORTABLE face of each split service beside the Windows one, resolving to the
        // SAME singleton, so app logic can inject Shenora contracts and compile with no Windows reference.
        builder.Services.TryAddSingleton<IUiInteraction>(sp => sp.GetRequiredService<IFormInteraction>());
        builder.Services.TryAddSingleton<IUrlLauncher>(sp => sp.GetRequiredService<IShellLauncher>());

        // ⚠ The UI dispatcher must resolve the main form LAZILY: this provider is built before the runner
        // creates the form, so anything captured here captures null.
        builder.Services.TryAddSingleton<IUiDispatcher>(sp =>
            new MainFormUiDispatcher(sp.GetRequiredService<IFormInteraction>()));
        // The browsers the auxiliary sessions drive (D91): WebView2, on the main window's thread, their interactive
        // window owned by it.
        builder.Services.TryAddSingleton<ISessionHost>(sp => new WebView2SessionHost(
            sp.GetRequiredService<IUiDispatcher>(), () => sp.GetRequiredService<IFormInteraction>().GetMainForm()));
        return builder;
    }

    /// <summary>
    /// Run Chromium beside the WinForms loop, for <see cref="ChromiumView"/> controls (D83): CEF's message loop runs
    /// on a thread of its own. The runner answers CEF's subprocesses before the single-instance gate, starts the
    /// engine after the process init and before the first hook, and stops it after the loop, once every window's
    /// browser has closed, <see cref="SecondaryWindows"/> included. Call it beside <see cref="UseWindows"/>, in
    /// either order; resolve the <see cref="ChromiumEngine"/> for each view.
    /// <para>
    /// ⚠ <b>The app's own project must reference the <c>Shenora.Chromium</c> package.</b> Its build fetches CEF and
    /// lays the app out beside CEF's launcher, and a reference that only reaches it through this package does not
    /// run that build, so the engine would find no CEF beside the app and say so as it starts.
    /// </para>
    /// </summary>
    /// <param name="builder">The app being composed.</param>
    /// <param name="options">Where the pages come from, where CEF keeps its cache, and development settings.</param>
    public static ShenoraApplicationBuilder UseChromiumEngine(this ShenoraApplicationBuilder builder, ChromiumEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.Services.TryAddSingleton(sp => new ChromiumEngine(options, sp.GetService<ILogger<ChromiumEngine>>()));
        return builder;
    }
}

/// <summary>The WinForms run sequence. The ORDER is load-bearing — see <c>docs/design/shells.md</c>.</summary>
internal sealed class WinFormsRunner : IShenoraRunner
{
    public void Run(ShenoraApplication app)
    {
        var options = app.Services.GetRequiredService<WindowsHostOptions>();

        // A Chromium engine (UseChromiumEngine) answers CEF's subprocesses before anything: an app running an exe of
        // its own with no launcher beside it is every one of them, and one that went on would meet the single-instance
        // gate and exit. The build's layout never gets here as a subprocess: its subprocesses run through the launcher.
        var engine = app.Services.GetService<ChromiumEngine>();
        if (engine is not null && ChromiumEngine.RunIfSubprocess(out var subprocessExit))
        {
            Environment.Exit(subprocessExit);
            return;
        }

        // Single-instance gate FIRST — before any lifecycle hook takes an OS lock (the WebView2 prewarm
        // takes the user-data-folder lock), and so a losing launch answers instantly.
        SingleInstanceGuard? guard = null;
        var owned = false;
        if (options.SingleInstance is { } single)
        {
            guard = new SingleInstanceGuard(app.ApplicationName, single.Scope ?? app.Paths.RootDir,
                app.Services.GetService<ILogger<SingleInstanceGuard>>());
            var wait = app.Args.Contains(single.RestartArgument, StringComparer.Ordinal)
                ? single.RestartWaitTimeout
                : TimeSpan.Zero;
            // Only AlreadyRunning stops the launch; Unverified means the guard failed open, and owns nothing to listen on.
            var result = guard.TryAcquire(wait);
            owned = result is SingleInstanceResult.Acquired;
            if (result is SingleInstanceResult.AlreadyRunning)
            {
                // This launch holds the foreground, which Windows lets the running instance take only when handed.
                AllowSetForegroundWindow(ASFW_ANY);
                if (single.OnSecondInstance is { } onSecond) onSecond(app, guard);
                // An instance shutting down lets the scope go last, and this launch starts in its place.
                else if (guard.ActivateOrTakeOver(app.Args, single.RestartWaitTimeout) is SingleInstanceResult.Acquired)
                    owned = true;
                if (!owned)
                {
                    guard.Dispose();
                    return;
                }
            }
        }

        // Past the gate, so a running instance has taken the launch and no update is a reason to end it; before anything starts. The scope
        // goes at once: what the launcher starts must find it free.
        if (LaunchTransfer.TryHandOver(app.Paths, soleInstance: owned && options.SingleInstance?.Scope is null,
            app.Services.GetService<ILogger<WinFormsRunner>>()))
        {
            guard?.Dispose();
            return;
        }

        try
        {
            // Before any control exists — the DPI/text-rendering settings reject a later call.
            if (!options.SkipProcessInit)
            {
                WinFormsBootstrap.Initialize(options.Bootstrap
                    ?? new WinFormsBootstrapOptions { ApplicationName = app.ApplicationName });
            }

            // After the process init, which must be the first to set the DPI mode; before any hook or form, since
            // a ChromiumView opens its browser as its handle is created.
            engine?.Start(app);

            // The hook sequence lives on ShenoraApplication (Start/Stop) so every runner shares one
            // ordering, one start/stop asymmetry and one idempotency rule.
            try
            {
                app.Start();

                using var form = options.MainForm(app.Services);

                // The native services need the main window (dialog ownership + modal blocking).
                app.Services.GetService<IFormInteraction>()?.SetMainForm(form);

                if (options.WindowState is { } windowState)
                {
                    // AttachTo owns the apply-before-show / save-on-closed ordering.
                    new WindowStateManager(windowState.Store(app.Services), windowState.Options).AttachTo(form);
                }

                // Windows ends the session, or an installer closes the app through the Restart Manager: the form closes inside
                // the message, and the process may be ended any time after the message is answered, so the stop hooks run in
                // it rather than after the loop. Behind the window state's own handler, which has saved by then.
                form.FormClosed += (_, e) =>
                {
                    if (e.CloseReason is not CloseReason.WindowsShutDown) return;
                    guard?.StopListening();
                    app.Stop();
                };

                // On each handle the form gets, which WinForms creates before it shows the window: DWM's setting is the
                // handle's, and a recreated handle starts without it.
                if (options.WindowAnimations is WindowAnimations.None)
                {
                    var disable = options.DisableSystemAnimations ?? (hwnd => DwmTransitions.Disable(hwnd));
                    form.HandleCreated += (_, _) => disable(form.Handle);
                    if (form.IsHandleCreated) disable(form.Handle);
                }

                // The app's first window is on screen: the launcher's screen goes. An app that starts hidden shows none,
                // so its first idle does it instead.
                if (options.StartupScreen is StartupScreenMode.FirstWindow
                    && app.Services.GetService<IStartupScreen>() is { IsShown: true } startup)
                {
                    form.Shown += (_, _) => startup.Close();
                    EventHandler? idle = null;
                    idle = (_, _) =>
                    {
                        Application.Idle -= idle;
                        if (!form.Visible) startup.Close();
                    };
                    Application.Idle += idle;
                }

                // A later launch of this scope reaches the guard's channel: bring the main window to the front, then
                // hand the app its arguments. Listening needs the form's HANDLE to marshal to, so it is created here,
                // which does not show the window: listening on Shown left an app that starts hidden (a tray app with
                // its own loop) unreachable, and every later launch gave up after waiting for the channel.
                if (owned && guard is not null && options.SingleInstance is { } listening)
                {
                    _ = form.Handle;
                    ListenForLaterLaunches(app, form, guard, listening);
                }
                if (options.MessageLoop is { } loop) loop(form);
                else Application.Run(form);
            }
            finally
            {
                // Shutdown begins: a later launch from here on waits to start in this one's place.
                guard?.StopListening();
                app.Stop();
            }
        }
        finally
        {
            try
            {
                if (engine is not null)
                {
                    // Every browser closes before CEF does. A secondary window outlives the main loop on a thread of
                    // its own, so close them; Stop waits, briefly, for their browsers.
                    app.Services.GetService<SecondaryWindows>()?.CloseAll();
                    engine.Stop();
                }
            }
            finally
            {
                // Released LAST and explicitly, so a --restarted relaunch waiting on the mutex gets it the
                // moment shutdown work is done rather than at process teardown, even when that work threw.
                guard?.Dispose();
            }
        }
    }

    private static void ListenForLaterLaunches(ShenoraApplication app, Form form, SingleInstanceGuard guard, SingleInstanceHostOptions options)
    {
        var log = app.Services.GetService<ILogger<SingleInstanceGuard>>();
        // The one marshalling owner: a form closing or gone answers false rather than throwing on the channel's thread.
        var ui = new WinFormsUiDispatcher(form, ex => log?.LogWarning(ex, "Bringing the window forward for a later launch failed."));
        try
        {
            guard.Listen(launch => ui.Post(() =>
            {
                BringForward(form);
                if (options.OnActivated is { } onActivated)
                {
                    AppCallback.Run(() => onActivated(app, launch),
                        ex => log?.LogError(ex, "The app's handling of a later launch (OnActivated) threw."));
                }
            }));
        }
        catch (Exception ex)
        {
            // 🔴 SAY SO. With no channel this app will NOT come to the front when a later launch asks. Single
            // instance still works — the mutex is the real guard — which is what makes it worth a line: the user
            // double-clicks, the second process exits quietly, and the app looks broken with no trace anywhere.
            AppCallback.Log(log, () =>
                "The single-instance channel could not be opened: a later launch will exit without bringing this "
                + "window to the front. Single instance itself is unaffected.", LogLevel.Warning, ex);
        }
    }

    // Restored if minimized, shown if hidden (close-to-tray), then the foreground, which the later launch handed over.
    private static void BringForward(Form form)
    {
        WindowActivation.Unminimize(form);
        form.Show();
        form.Activate();
        form.BringToFront();
        SetForegroundWindow(form.Handle);
    }

    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
