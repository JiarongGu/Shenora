using Microsoft.Extensions.DependencyInjection;
using Shenora;
using Shenora.Mobile;
using Shenora.Modules.Platform;
using Shenora.Modules.Media;
using Shenora.Core.Events;
using Shenora.Core.Shell;
using Shenora.Core.Ipc;
using Shenora.Sample.Logic;

namespace Shenora.Sample.Maui;

/// <summary>
/// The whole MAUI host, in one page: a <see cref="HybridWebView"/> serving the bundle from
/// <c>Resources/Raw/wwwroot</c>, and a <see cref="MobileIpcBridge"/> carrying the same envelope the
/// desktop shell speaks.
/// <para>
/// Code, not XAML, deliberately — the interesting part is the four lines of wiring, and a XAML file
/// would bury them in markup that has nothing to do with what is being proven.
/// </para>
/// </summary>
public sealed class MainPage : ContentPage
{
	private readonly HybridWebView _webView;
	private readonly MediaSurfaceView _mediaSurface;
	private readonly MediaRangeProbe _media = new(MauiProgram.Log);
	private MobileIpcBridge? _bridge;

	/// <summary>The page's tick. ⚠ Ended on unload: the bus outlives this page, and a second page would hear both.</summary>
	private Heartbeat? _heartbeat;

	/// <summary>The opt-in document-from-disk route, or null when this launch did not ask for one.</summary>
	private IDisposable? _documentFromDisk;
	private readonly MobileSafeArea _safeArea;

	/// <summary>
	/// The raiser for the system back gesture, or null on a shell that has none. 🔴 Held in a field and
	/// disposed on unload: it registers a callback on the ACTIVITY, which outlives this page, so a
	/// forgotten one keeps answering presses for a page that is gone.
	/// </summary>
	private MobileBackNavigation? _back;

	/// <summary>
	/// Reports foreground transitions to the page. ⚠ Held and disposed for the same reason as the
	/// background-transfer hooks below: MAUI's Window is PROCESS-scoped, so a subscription left attached
	/// is joined by a second one on the next page and every transition is reported twice.
	/// </summary>
	private MobileAppLifecycle? _lifecycle;

	/// <summary>
	/// The background-transfer hooks, held so <see cref="OnUnloaded"/> can take them off again. MAUI's
	/// Window outlives this page, so an anonymous subscription would survive it — see the call site.
	/// </summary>
	private EventHandler? _onWindowStopped;
	private EventHandler? _onWindowResumed;

	/// <summary>The transfer itself, disposed with those hooks: it pairs the playback session with a player, and a page
	/// that loads again must not leave two transfers obeying every lock-screen command.</summary>
	private BackgroundPlaybackTransfer? _transfer;

	/// <summary>
	/// The CONTROL for the window's foreground events — they log and do nothing else. Same fields-and-unhook
	/// discipline as the pair above, for the same process-scoped-Window reason.
	/// </summary>
	private EventHandler? _onWindowStoppedSeen;
	private EventHandler? _onWindowResumedSeen;

	/// <summary>The page's background, matched by the splash colour — see the csproj's comment.</summary>
	private static readonly Color Shell = Color.FromArgb("#14161A");

	/// <summary>Which of iOS's two Island mechanisms this run claims. They cannot both be used — see the
	/// comment at the call site, which records the three deploys that cost us.</summary>
	private enum IslandSurface { NowPlaying, LiveActivity }

	/// <summary>
	/// The sample's choice: <b>LiveActivity</b> — the app-drawn card, which is what this sample exists to
	/// exercise because the Live Activity devkit is the part of the kit only a sample can prove.
	/// <para>
	/// 🔴 <b>Flip this one line to claim the Island with Now Playing instead.</b> The two are mutually
	/// exclusive — see the call site, which records the three deploys that cost us — so the sample picks
	/// one and says which, exactly as an adopting app must.
	/// </para>
	/// <para>
	/// ⚠ <b><c>static readonly</c>, not <c>const</c>, and that is load-bearing.</b> A <c>const</c> lets the
	/// compiler fold the comparison and report the unselected branch as unreachable (CS0162) — so the arm
	/// nobody currently runs stops being read at all, which is how the two arms drift apart while the
	/// build stays green. This keeps both compiled and both checked.
	/// </para>
	/// </summary>
	private static readonly IslandSurface IslandClaimant = IslandSurface.LiveActivity;

	public MainPage()
	{
		Title = "Shenora MAUI sample";
		// The third surface in the no-white-flash chain: splash -> PAGE -> the HTML body. Leave this
		// unset and the default (white in a light theme) shows through for the moment between the
		// splash handing over and the web content painting.
		BackgroundColor = Shell;

		_webView = new HybridWebView
		{
			// Both are the defaults; set explicitly because they ARE the content contract for the
			// BUNDLE on this shell — the platform serves `wwwroot` itself.
			//
			// (An earlier version of this comment added "and no request-interception seam exists to
			// change it". That was wrong, and it is the reason the media work started a session late:
			// `WebResourceRequested` below is exactly such a seam, and it is what serves media.)
			HybridRoot = "wwwroot",
			DefaultFile = "index.html",
		};
		// The navigation probe's control keeps the handler, and MAUI releases a page's handlers itself when
		// the page leaves its window (its Automatic policy), so the control turns that off too.
		if (!HandlerReleaseProbe.ReleasesHandler)
			HandlerProperties.SetDisconnectPolicy(_webView, HandlerDisconnectPolicy.Manual);
		// What the stage ladder puts back. Read rather than assumed to be null, so restoring is restoring
		// rather than a second guess about MAUI's default.
		_webViewBackgroundBefore = _webView.BackgroundColor;
		/* The shell's PICTURE surface (D80) — behind the webview, which is the order that lets the page
		 * paint over it.
		 *
		 * ⚠ Positioned by MARGIN with explicit sizes, so Start/Start rather than the default Fill: a
		 * filled view stretches across the whole cell and every rectangle the page sends looks identical.
		 *
		 * ⚠ INVISIBLE until the page asks for it. A native view left visible behind an opaque document is
		 * merely wasted compositing; behind a TRANSPARENT region it is a rectangle over the interface.
		 */
		_mediaSurface = new MediaSurfaceView
		{
			IsVisible = false,
			HorizontalOptions = LayoutOptions.Start,
			VerticalOptions = LayoutOptions.Start,
		};

		/* 🔴 `SafeAreaEdges.None` IS NOT COSMETIC — IT IS WHAT PUTTING THE WEBVIEW IN A LAYOUT TAKES AWAY.
		 *
		 * `Content = _webView` was a BARE view, and MAUI's safe-area handling applies to an `ILayout` or an
		 * `IContentView`. A bare HybridWebView is neither, so it drew edge to edge and
		 * `env(safe-area-inset-*)` inside it reported the device's real insets. Wrapping it in a Grid makes
		 * the content a LAYOUT, which iOS insets by default — and that silently changes the page's world:
		 * the WebView starts below the notch, `env(...)` reads 0, and `MobileSafeArea`'s published numbers
		 * are then applied INSIDE an already-inset webview, i.e. twice.
		 *
		 * `SafeAreaEdges.None` is what a bare `Content = _webView` used to do.
		 * Run on the iOS simulator: the safe-area probe read the device's insets (portrait 62 top, 34 bottom).
		 */
		Content = new Grid { SafeAreaEdges = SafeAreaEdges.None, Children = { _mediaSurface, _webView } };

		// The safe-area capability, opt-in like every other kit cluster and configured here rather than
		// assumed. Everything in the options is individually declinable — this sample takes all four so
		// the whole thing is exercised on a device; an app that wants only the default takes only that.
		//
		// ⚠ It is constructed with the WEBVIEW, before Loaded, on purpose: the default and the splash go
		// out at document start, and the entire reason they exist is that the platform's real numbers do
		// not arrive until after the first paint.
		_safeArea = new MobileSafeArea(_webView, new SafeAreaOptions
		{
			// A guess that is right on most phones, replaced by the platform's real numbers the moment
			// they arrive. Without it the first screen lays out against zero and renders under the status
			// bar — measured on Android, where env() reports 0 for the whole first page load.
			Default = new SafeAreaInsets(24, 0, 24, 0),
			// Painted behind the inset strips so they match the page instead of showing whatever is
			// behind the webview.
			Color = "#14161a",
			// The correction from default to measured EASES rather than snaps.
			Settle = TimeSpan.FromMilliseconds(180),
			// And the belt-and-braces answer: cover the page until the real numbers land. It dismisses
			// itself after SplashTimeout whether or not they ever do.
			Splash = true,
		}, AppCallback.Logger(MauiProgram.Log));

		// 🔴 HERE, NOT IN `OnLoaded`, and for the same reason as `_safeArea` above: the interceptor
		// subscribes to `WebResourceRequested` in its CONSTRUCTOR, so by `Loaded` the webview has already
		// navigated and the document is the platform's. This sample got it wrong until 2026-08-21 and the
		// kit's own new warning is what caught it — see `MediaRangeProbe.Attach`. Staging the clips is
		// still async work and still belongs in `OnLoaded`; SUBSCRIBING does not.
		_media.Attach(_webView, MauiProgram.Shenora!.Pipeline);

		// 🔴 HERE FOR THE SAME REASON, and more sharply: this one claims the DOCUMENT, so a registration in
		// `OnLoaded` would arrive after the navigation it exists to answer. Off unless the launch asks for
		// it — see PageProbe.ServeDocumentFromDisk.
		if (_media.Interceptor is { } documentInterceptor)
		{
			_documentFromDisk = PageProbe.ServeDocumentFromDisk(documentInterceptor, MauiProgram.Log);
		}

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private void OnLoaded(object? sender, EventArgs e)
	{
		if (_bridge is not null) return;

		var services = MauiProgram.Shenora?.Services;
		if (services is null)
		{
			MauiProgram.Log("ERROR: no Shenora application — the page loaded before MauiProgram built it");
			return;
		}

		/* The PICTURE surface's page half (D80). Three things, and each one missing gives the same
		 * symptom — no picture — which is why they are together and logged.
		 *
		 * ⚠ BEFORE the bridge, because `mediaSurface` is in the capability list below: a page branches on
		 * it, so it must be true by the time the handshake goes out.
		 */
		var surface = services.GetRequiredService<MobileMediaSurface>();
		surface.Attach(_mediaSurface, _webView, Dispatcher);
		// The SHELL's player, resolved by its own concrete type — the default IMediaPlayer is the
		// page-backed one (D58) and has no picture to give.
#if ANDROID
		_mediaSurface.Player = services.GetRequiredService<Shenora.Android.AndroidMediaPlayer>();
#elif IOS || MACCATALYST
		_mediaSurface.Player = services.GetRequiredService<Shenora.iOS.IosMediaPlayer>();
#endif
		MauiProgram.Log("media surface: attached to the page (the picture goes behind the webview)");

		// Construct then Attach, the same order the desktop bridge documents: buffering starts at
		// construction so anything emitted while the page is still loading survives.
		_bridge = new MobileIpcBridge(_webView, new MobileIpcBridgeOptions
		{
			Dispatcher = services.GetRequiredService<IMessageDispatcher>(),
			EventBus = services.GetRequiredService<IEventBus>(),
			// What this shell can do, answered in the handshake so ONE page can ship to both shells.
			// Declared by the app rather than guessed by the kit, because it depends on what this
			// app composed: no WindowCommandModule and no DropZoneManager here, and on a phone there
			// is no window chrome to draw and no OS drag-and-drop to receive.
			Shell = new ShellInfo
			{
				// The real platform, not the framework — "android" / "ios", the peer of the desktop
				// sample's "winforms". Reporting "maui" named the build system, which is the same
				// mistake the packages themselves stopped making when they split by platform; the two
				// faces do not even share a web engine (Chromium's WebView vs WKWebView).
				//
				// DeviceInfo rather than an #if: MAUI already knows, and this file is shared source.
				Name = DeviceInfo.Current.Platform.ToString().ToLowerInvariant(),
				// ⚠ Back is declared only where it EXISTS. Advertising it on iOS would have the page
				// intercept a gesture that is never raised there, which looks exactly like a broken
				// handler — the honest answer is the one the page can branch on (D36).
				// ⚠ Two of these are per-SHELL, from the kit's own `IsSupported`, not from an #if here:
				// advertising a capability a shell does not have makes the page call a route that will be
				// refused, which looks exactly like a broken handler (D36).
				Capabilities = [
					ShellCapability.FilePicker,
					ShellCapability.LocalFiles,
					.. MobileBackNavigation.IsSupported ? new[] { ShellCapability.BackNavigation } : [],
					.. MobileWindowOrientation.IsSupported ? new[] { ShellCapability.WindowOrientation } : [],
					// Unconditional: this page attached a surface a few lines above, so the shell really
					// can draw a picture. An app that does not call AddShenoraMediaSurface must not
					// advertise it — the page would position a picture nothing draws.
					ShellCapability.MediaSurface,
				],
			},
			// ⚠ The report is logged HERE because this is the moment the gate opens: everything emitted
			// during host startup was buffered until now, and if any of it was dropped on the way this
			// is the first place that can say so. An app debugging "my page gets no events" reads the
			// same property — it is the only view of the notification path from the host side.
			OnClientReady = request => MauiProgram.Log(
				$"client READY (handshake id={request.Id}) — notifications: {_bridge?.NotificationReport}"),
			// The kit's default everywhere but the navigation probe's control run.
			ReleaseHandlerOnDispose = HandlerReleaseProbe.ReleasesHandler,
			Log = AppCallback.Logger(MauiProgram.Log),
		});
		_bridge.Attach();
		MauiProgram.Log("bridge attached — waiting for the page handshake");

		// 🔴 THE CONTROL for where a request runs. The kit hands the page's messages to the UI thread because Android raises
		// them off it, which is a claim about the PLATFORM that only a run keeps honest. This line says what the platform
		// did, and UI_STATE's `onUiThread` what the kit made of it.
		EventHandler<HybridWebViewRawMessageReceivedEventArgs>? raised = null;
		raised = (_, _) =>
		{
			_webView.RawMessageReceived -= raised;
			MauiProgram.Log($"IPC-THREAD: the platform raised this page's first message on the UI thread: {MainThread.IsMainThread}");
		};
		_webView.RawMessageReceived += raised;

		// A heartbeat on the bus, so the NOTIFICATION direction is visible on screen rather than
		// merely wired: the desktop sample proves the same path with its 1 Hz tick source.
		_heartbeat = new Heartbeat(services.GetRequiredService<IEventBus>(), PortableSampleModule.Module, TimeSpan.FromSeconds(2));

		// The other half of `AddShenoraBackNavigation` in MauiProgram: the coordinator DECIDES, this
		// RAISES. Constructed here rather than in the page constructor because it needs a live activity,
		// which does not exist that early — and Attach() is idempotent, so a recreation re-attaches by
		// running this again.
		_back = new MobileBackNavigation(
			services.GetRequiredService<BackNavigation>(), AppCallback.Logger(MauiProgram.Log));

		// The lifecycle reporter's other half. ⚠ Needs the WINDOW, which exists by Loaded but not in the
		// constructor — and on iOS the window is what the transitions come from, not this page.
		if (Window is { } lifecycleWindow)
		{
			_lifecycle = new MobileAppLifecycle(
				lifecycleWindow, services.GetRequiredService<AppLifecycle>(),
				AppCallback.Logger(MauiProgram.Log));

			// 🔴 THE CONTROL, AND IT STAYS. `MobileAppLifecycle` reads the ACTIVITY on Android because the
			// window is silent there — a claim about the PLATFORM, which only a run can keep honest, and it
			// is the claim an adopter's app was broken by. These two say the window spoke; the reporter's
			// own lines say what the kit did. One run then separates "the window is silent" from "the kit
			// stopped listening", which no absence of lifecycle lines can do on its own.
			_onWindowStoppedSeen = (_, _) => MauiProgram.Log("WINDOW: MAUI raised Stopped");
			_onWindowResumedSeen = (_, _) => MauiProgram.Log("WINDOW: MAUI raised Resumed");
			lifecycleWindow.Stopped += _onWindowStoppedSeen;
			lifecycleWindow.Resumed += _onWindowResumedSeen;
		}
		else
		{
			// Said out loud (D63). A page whose Window is null here reports no foreground transition for
			// the rest of the session, and silence is exactly what that looks like from the outside — it
			// is the shape an adopter spent a day on.
			MauiProgram.Log("lifecycle: NOT wired — this page has no Window to watch.");
		}

		// 🔴 THE BACKGROUND TRANSFER, AND IT IS THE KIT'S NOW — this sample no longer carries its own copy.
		// Until 2026-08-12 the logic lived here as `BackgroundHandoffProbe`, which is how it was proven on
		// both shells; `BackgroundPlaybackTransfer` is that behaviour promoted, with the four measured traps
		// encoded and nine tests behind it. What remains below is the two things only an APP can supply: the
		// lifecycle hooks, and the mapping from what it served to something a native player can open.
		//
		// This is the only media job a page provably cannot do for itself — measured 2026-08-11/12: the page
		// cannot START audio while backgrounding (no user activation survives), and an already-playing
		// <audio> is suspended after ~15 s anyway, while the NATIVE player ran 45 s hidden.
		//
		// ⚠ `Stopped`/`Resumed`, not `Deactivated`/`Activated`. The latter pair also fires for a dialog or a
		// notification shade — a transfer on those would move audio out of the page while the app is still on
		// screen. Stopped/Resumed map to Android's onStop/onResume and iOS's didEnterBackground/
		// willEnterForeground, which is the pair that means "gone".
		//
		// ⚠ And `Stopped` firing AFTER the app is already hidden is FINE here, which is the whole reason this
		// works: a native player is not subject to the webview's autoplay policy, so there is no race to lose.
		// The page-side handoff had to fire before the app hid, and that is precisely why it could not work.
		if (Window is { } window && NativePlayer(services) is { } nativePlayer)
		{
			// The handoff's own prerequisite on iOS — a Playback session, the app's ordinary non-mixable one —
			// set here as well, because a run whose Live Activity takes the Island skips PlaybackSessionProbe.
			PlaybackSessionProbe.ConfigureAudioSession(MauiProgram.Log);
			var transfer = _transfer = new BackgroundPlaybackTransfer(
				// The PAGE-BACKED player, which is what plain `IMediaPlayer` resolves to (the shells register
				// their own by type). It knows the playhead because index.html posts PLAYER_REPORT.
				services.GetRequiredService<IMediaPlayer>(),
				nativePlayer,
				new BackgroundPlaybackOptions
				{
					// The app's ONE job, and this sample's answer is the route it already owns: the page
					// plays `/media?<base64>`, which `MediaRangeProbe.Resolve` maps to a staged file on the
					// way in. Handing back the last file it served is that same mapping, read out.
					// ⚠ A field read — it is asked at background time and must not block.
					ResolveNativeSource = () => _media.LastServedFile,
					Log = AppCallback.Logger(MauiProgram.Log),
					// The lock screen and Control Center follow whichever player holds the playhead — but only when
					// this run claims the Island with Now Playing; a Live Activity run publishes no session at all.
					Session = IslandClaimant == IslandSurface.NowPlaying ? services.GetService<IPlaybackSession>() : null,
				});

			// ⚠ KEPT IN FIELDS AND REMOVED ON UNLOAD, which is not tidiness. `OnLoaded` re-runs after an
			// unload (it guards on `_bridge`, which `OnUnloaded` nulls) and MAUI's Window is PROCESS-scoped,
			// so subscribing anonymously would leave the old page's handler attached and put TWO transfers on
			// one transition — trap #2, "two owners", arriving structurally instead of in the logic.
			//
			// ⚠ And each one CATCHES, because an `async` lambda on an event is `async void`: with no caller on
			// the stack a throw is an unhandled UI-thread exception that takes the process down, not a failed
			// transfer. `BackgroundPlaybackTransfer` already reports faults as `Failed` rather than throwing,
			// so this guards what is left — a disposed player, or the log sink itself.
			_onWindowStopped = async (_, _) =>
			{
				try
				{
					var result = await transfer.ToBackgroundAsync();
					MauiProgram.Log($"HANDOFF: {result.Outcome} at {result.Position.TotalSeconds:F2}s"
						+ (result.Detail is { } detail ? $" — {detail}" : string.Empty));
				}
				catch (Exception ex) { MauiProgram.Log($"HANDOFF: THREW — {ex.GetType().Name}: {ex.Message}"); }
			};
			_onWindowResumed = async (_, _) =>
			{
				try
				{
					var result = await transfer.ToForegroundAsync();
					MauiProgram.Log($"HANDBACK: {result.Outcome} at {result.Position.TotalSeconds:F2}s"
						+ (result.Detail is { } detail ? $" — {detail}" : string.Empty));
				}
				catch (Exception ex) { MauiProgram.Log($"HANDBACK: THREW — {ex.GetType().Name}: {ex.Message}"); }
			};
			window.Stopped += _onWindowStopped;
			window.Resumed += _onWindowResumed;
		}
		else
		{
			// Said out loud, because a shell with no native player is a legitimate configuration and silence
			// here would read exactly like a transfer that ran and did nothing (D63).
			MauiProgram.Log("background transfer: NOT wired — this shell registers no native player");
		}

		// The suite below plays, converts and reloads for minutes, and writes the device's clipboard. A run about the page
		// and its requests turns it off, or it reloads the page under the very request being watched.
		if (LaunchSwitch.Read("probes", MauiProgram.Log) == "off")
		{
			MauiProgram.Log("PROBES: off for this launch — the page and its IPC run, and nothing else");
			return;
		}

		// Stage the media clips out of the app package. Fire-and-forget with a GUARD, never a bare
		// async void: this runs with no caller on the stack, so an unhandled throw here is an
		// unhandled UI-thread exception rather than a failed copy.
		_ = Task.Run(async () =>
		{
			// The navigation probe's way back re-runs this method; the suite must not run into itself.
			if (HandlerReleaseProbe.Navigated)
			{
				MauiProgram.Log("page loaded AGAIN after the navigation probe — the probe suite does not re-run");
				return;
			}
			try { await _media.PrepareAsync(); }
			catch (Exception ex) { MauiProgram.Log($"media: staging FAILED — {ex}"); }

			// The two adopter-filed seam tests, and they run HERE — after the clips are STAGED — because
			// that is the precondition for both. (The route itself is registered in the page constructor
			// now; only the files it serves arrive here.) Give the page a moment to finish its own load
			// first: a reload probe that fires mid-load would be testing the wrong navigation.
			try
			{
				await Task.Delay(TimeSpan.FromSeconds(3));
				if (_media.Interceptor is { } interceptor)
				{
					using var headerRoute = PageProbe.RegisterHeaderRoute(interceptor, MauiProgram.Log);
					MauiProgram.Log(await PageProbe.CheckResponseHeadersAsync(_webView, MauiProgram.Log));

					// ⚠ THREE THROWAWAY PROBES HAVE RUN AND BEEN DELETED HERE — `ResponseDisposalProbe`,
					// `LazyBodyProbe` and `ThrowingBodyProbe` (2026-08-12/13) — asking the two things a LAZY
					// response body raises that nothing shipped can reach. Kept as ONE note rather than three,
					// because the earlier two had drifted into stale claims 60 lines apart:
					//   • What a shell does with a body that throws MID-RESPONSE. ✅ ANDROID IS FIXED — its
					//     handover translates the throw into a `Java.IO.IOException` and the page gets a
					//     visible failed load. `ThrowingBodyProbe` was the A/B, and it ran THREE arms because
					//     the wrapper BRANCHES on the exception's type: a managed `System.IO` exception, a
					//     PEERED `Java.Lang.SecurityException` and a `Java.IO.IOException` from the body
					//     itself. The middle one is why three: an earlier wrapper rethrew every peered
					//     throwable and that arm still killed the app. iOS still commits a short body
					//     silently, and Windows is unmeasured; both open in `TASKS.md`.
					//   • Whether an ABANDONED body leaks its source handle — and the two shells answer
					//     UNEQUALLY. Android really disposes one, re-confirmed THROUGH the wrapper; iOS never
					//     PRODUCED one (every window it asks for is small and it drains each), so iOS is proven
					//     only as "this request pattern cannot leak" and a LARGE abandoned window there is
					//     untested. The same run also measured that the platform never touches `Length`,
					//     `Position`, `CanSeek` or `Seek` on a body it is handed — all four counters zero.
					// Every number and raw log is in `.agents/knowledge/mobile-shells.md`. Do not re-add a
					// probe to answer these again — re-add one when the iOS or Windows half gets a FIX to prove.

					// 🔴 THE CONVERSION ROUTE, whole, on a device. Everything under `UseMediaConversion` was
					// covered by unit tests against fakes and had never run end to end on hardware — and the
					// engine below is the kit's OWN (`Mp4Remuxer` + this platform's converter), which is the
					// "no engine on mobile" gap being tested as a one-liner rather than argued about.
					var services = MauiProgram.Shenora?.Services;
					if (services is not null && _media.SourceRoot is { } sourceRoot)
					{
						// 🔴 THE COMPUTED-REMUX ROUTE, and it is registered BEFORE the conversion route because
						// that ordering IS the D71 routing decision: middleware run in registration order, so
						// reversed, the conversion route answers everything its own Resolve matches and a
						// plannable film would 503 through a whole transcode while this one became dead code
						// that still passed every test of its own. (Here the two claim different paths, so the
						// order is not load-bearing — it is written this way because it is what an adopter copies.)
						//
						// Everything under it — planning, the byte map, the range answers, the fall-through —
						// was proven by unit tests against fakes and had never met a webview. A unit test cannot
						// show that a media element ACCEPTS an MP4 that does not exist.
						using var remuxLog = RemuxRouteProbe.LogRequests(interceptor, MauiProgram.Log);
						// ⚠ The scheduler is where the metadata WALK runs now (2026-08-13), so the FIRST
						// request for a clip answers 503 while it walks — see RemuxRouteProbe.Register.
						using var remux = RemuxRouteProbe.Register(
							interceptor,
							services.GetRequiredService<Shenora.Engine.Missions.IMissionScheduler>(),
							sourceRoot, MauiProgram.Log);
						// 🔴 FIRST, AND THE ORDER IS THE MEASUREMENT: a plan is cached per source for the
						// life of the route, so this is the only moment at which a media element can be
						// pointed at a source whose first request is genuinely the route's 503.
						MauiProgram.Log(await RemuxRouteProbe.CheckFirstRequestAsync(
							_webView, sourceRoot, RemuxRouteProbe.Fixture, MauiProgram.Log));
						MauiProgram.Log(await RemuxRouteProbe.CheckAsync(
							_webView, sourceRoot, RemuxRouteProbe.Fixture, MauiProgram.Log));
						MauiProgram.Log(await RemuxRouteProbe.CheckColdSeekAsync(
							_webView, RemuxRouteProbe.Fixture, MauiProgram.Log));

						// 🔴 AND THE SAME TWO BARS ON A FILM PAST THE OLD 64 MiB CEILING, which is the claim
						// deleting that ceiling has to earn: every computed-remux measurement before
						// 2026-08-13 was made under it. The fixture is pushed onto the device rather than
						// committed (78 MB) — see RemuxRouteProbe.BigFixture for both commands — so its
						// absence SKIPS loudly instead of reading as a route that declined a film.
						if (RemuxRouteProbe.IsStaged(sourceRoot, RemuxRouteProbe.BigFixture))
						{
							// 🔴 BEFORE the others, for the same reason CheckFirstRequestAsync runs before
							// them above: a plan is cached per source, so this is the only moment the big
							// film is genuinely UNPLANNED — which is the whole state D72's claim is about.
							// Warming `Fixture` here instead would prove the cache, not the warm.
							MauiProgram.Log(await RemuxRouteProbe.CheckWarmedAsync(
								remux, _webView, sourceRoot, RemuxRouteProbe.BigFixture, MauiProgram.Log));
							MauiProgram.Log(await RemuxRouteProbe.CheckAsync(
								_webView, sourceRoot, RemuxRouteProbe.BigFixture, MauiProgram.Log));
							MauiProgram.Log(await RemuxRouteProbe.CheckColdSeekAsync(
								_webView, RemuxRouteProbe.BigFixture, MauiProgram.Log));
						}
						else
						{
							MauiProgram.Log($"REMUX-BIG: SKIPPED — {RemuxRouteProbe.BigFixture} is not staged "
								+ "on this device; see RemuxRouteProbe.BigFixture for the ffmpeg + push commands");
						}

						// 🔴 GIVE THE PLATFORM CONVERTER A LOG SINK, which the SHELL deliberately cannot.
						// `MobileHostExtensions` registers these with no sink — an app that wants their
						// diagnostics registers its own, and later registrations are asked FIRST. Without
						// this the converters are mute on both mobile shells, and a picture that is silently
						// dropped says only `dropped:["mpeg4"]`: the codec, and nothing about why. That cost
						// three device round-trips on 2026-08-13.
						if (services.GetService<Shenora.Modules.Media.IMediaStreamConversion>()
							is Shenora.Modules.Media.MediaConversionPipeline pipeline)
						{
#if IOS
							Shenora.iOS.IosMediaVideoConversion.Use(pipeline, AppCallback.Logger(MauiProgram.Log));
#elif ANDROID
							Shenora.Android.AndroidMediaVideoConversion.Use(pipeline, AppCallback.Logger(MauiProgram.Log));
#endif
						}

						// 🔴 THE SEGMENT ROUTE (D71 piece 3), and this is its FIRST contact with a real
						// encoder and a real ManagedMediaSource. Everything in that tier is unit-tested
						// against a FAKE IMediaStreamConversion, which by construction cannot answer whether
						// the platform encoder reorders, whether OutputConfig arrives before the init
						// segment is written, or whether the fragments the kit produces are ACCEPTED. See
						// SegmentRouteProbe for why those three and not others.
						using (var segments = SegmentRouteProbe.Register(
							interceptor,
							services.GetService<Shenora.Modules.Media.IMediaStreamConversion>(),
							sourceRoot,
							Path.Combine(FileSystem.CacheDirectory, "segments"),
							MauiProgram.Log))
						{
							MauiProgram.Log(await SegmentRouteProbe.CheckAsync(_webView, sourceRoot, MauiProgram.Log));
							// The SAME route over a 60 s source, for one question the short fixture cannot
							// reach: `endstreaming`. Its 6 s left `ManagedMediaSource.streaming` true, which
							// says the source was never given enough to want to stop — not that it will not.
							MauiProgram.Log(await SegmentRouteProbe.CheckAsync(
								_webView, sourceRoot, MauiProgram.Log, SegmentRouteProbe.LongFixture));

							// 🔴 AND THE SAME ROUTE OVER THE BIG FILM, because first-load cost is a question
							// about SCALE and the fixtures above cannot answer it: both are seconds long, so
							// a fast reading from them may only mean the file was small. This one is 78 MB /
							// ~1000 s. ⚠ Staged rather than committed, so its absence SKIPS loudly.
							if (RemuxRouteProbe.IsStaged(sourceRoot, RemuxRouteProbe.BigFixture))
							{
								MauiProgram.Log(await SegmentRouteProbe.CheckAsync(
									_webView, sourceRoot, MauiProgram.Log, RemuxRouteProbe.BigFixture));
							}
							else
							{
								MauiProgram.Log($"SEGMENTS[{RemuxRouteProbe.BigFixture}]: SKIPPED — not staged");
							}

							// 🔴 AND THE SPILL SHAPE, which no other fixture can produce: a source with ONE
							// keyframe and more bytes than the writer may hold, so the segment it emits
							// carries SEVERAL fragments. That shape is new, only an uncuttable source makes
							// it, and until now only Chromium had ever been handed one. ⚠ The device
							// produces it ITSELF — the bound is internal and a pre-produced artifact copied
							// onto the phone would go stale the moment the writer changed.
							if (RemuxRouteProbe.IsStaged(sourceRoot, SegmentRouteProbe.SpillFixture))
							{
								MauiProgram.Log(await SegmentRouteProbe.CheckAsync(
									_webView, sourceRoot, MauiProgram.Log, SegmentRouteProbe.SpillFixture));
							}
							else
							{
								MauiProgram.Log($"SEGMENTS[{SegmentRouteProbe.SpillFixture}]: SKIPPED — not staged");
							}

							// The SAME stream through the shipped `bindSegmentStream`, so the module an
							// adopter gets is the one a device actually runs (D63). The hand-written check
							// above stays as the control.
							MauiProgram.Log(await SegmentRouteProbe.CheckKitBinderAsync(
								_webView, sourceRoot, MauiProgram.Log));

							// A run that STARTS at segment 1 — the seek shape, asked of the engine directly
							// because the page cannot force it without racing the cache.
							MauiProgram.Log(SegmentRouteProbe.CheckSeekRun(
								services.GetService<Shenora.Modules.Media.IMediaStreamConversion>(),
								sourceRoot, Path.Combine(FileSystem.CacheDirectory, "segments"), MauiProgram.Log));

							// Does this platform's video encoder REORDER? Only reachable where the shell
							// converts a picture at all, which is the phone and not the simulator.
							MauiProgram.Log(await SegmentRouteProbe.CheckReencodedPictureAsync(
								services.GetService<Shenora.Modules.Media.IMediaStreamConversion>(),
								sourceRoot, Path.Combine(FileSystem.CacheDirectory, "segments"), MauiProgram.Log));
							// D71 piece 5, in the same window: the route must still be alive to answer, and
							// the segments it produced are what gets merged.
							MauiProgram.Log(await SegmentRouteProbe.MergeAsync(segments, sourceRoot, MauiProgram.Log));
						}

						using var route = ConversionRouteProbe.Register(
							interceptor,
							services.GetRequiredService<Shenora.Engine.Missions.IMissionScheduler>(),
							services.GetRequiredService<Shenora.Core.Events.IEventBus>(),
							services.GetService<Shenora.Modules.Media.IMediaStreamConversion>(),
							sourceRoot, MauiProgram.Log);
						if (route is not null)
						{
							// The fixture whichever converter this shell claims: Android takes mp3, iOS AC-3.
							// 🔴 THE `clip-video-*` PAIR, and the "video" in the name is the point: these carry an
							// h264 track beside the soundtrack MP4 cannot hold, so the route must COPY the video
							// while converting the audio — and the probe then plays the output and demands a
							// picture. The plain `clip-mp3/ac3.mkv` fixtures are audio-only (built with `-vn` for
							// TranscodeProbe), so this route "passed" for a fortnight without ever carrying a
							// video track through a conversion.
							var conversion = services.GetService<Shenora.Modules.Media.IMediaStreamConversion>();
							var fixture = conversion?.CanConvert(Shenora.Modules.Media.MediaStreamKind.Audio, "mp3") == true ? "clip-video-mp3.mkv" : "clip-video-ac3.mkv";
							MauiProgram.Log(await ConversionRouteProbe.CheckAsync(_webView, sourceRoot, fixture, MauiProgram.Log));
							// 🔴 THE PICTURE CONVERSION, and it must be proven by PLAYBACK rather than by the
							// READY event. A converted file whose `avcC` is wrong, or whose frames were left
							// Annex-B, still converts, still caches and still fires READY — and then shows a
							// blank rectangle. `size != 0x0` is the only assertion that can tell those apart.
							// 🔴 ASK THE SEAM WHICH PICTURE FIXTURE THIS SHELL CAN ACTUALLY CONVERT, rather
							// than hard-coding one per platform. Both shells then prove the same path with
							// whichever codec they really decode — Android takes mpeg4, and an iPhone 17 Pro
							// takes h263 because it has NO MPEG-4 Part 2 decoder (47 bytes of ESDS present
							// and VTDecompressionSession still refuses, measured 2026-08-13).
							// ⚠ The list is ordered by preference, not by platform: the day a shell gains an
							// mpeg4 decoder it starts using the first entry with no edit here, and a shell
							// that gains neither SKIPS with the codecs named instead of failing.
							var pictureFixture = new[] { ("mpeg4", "clip-mpeg4-aac.mkv"), ("h263", "clip-h263-aac.mkv") }
								.FirstOrDefault(f => conversion?.CanConvert(
									Shenora.Modules.Media.MediaStreamKind.Video, f.Item1) == true);
							if (pictureFixture.Item2 is not null)
							{
								MauiProgram.Log($"[CONVERT-PICTURE] this shell converts {pictureFixture.Item1} "
									+ $"— using {pictureFixture.Item2}");
								MauiProgram.Log(await ConversionRouteProbe.CheckAsync(
									_webView, sourceRoot, pictureFixture.Item2, MauiProgram.Log));
							}
							else
							{
								MauiProgram.Log("CONVERT-PICTURE: SKIPPED — this shell converts neither mpeg4 "
									+ "nor h263, so the route DROPS the track and refuses, which is correct.");
							}
							// And the REFUSAL, which needs its own case: a source whose video the kit cannot
							// carry must fail loudly and name the codec rather than serve the audio-only file
							// a remux happily produces. Testing only the success path is how that shipped.
							MauiProgram.Log(await ConversionRouteProbe.CheckRefusalAsync(
								_webView, services.GetRequiredService<IEventBus>(), sourceRoot, MauiProgram.Log));
						}
					}
				}
				// The app-level pipeline route, declared in MauiProgram BEFORE this webview existed. It needs
				// no interceptor handle here, and that is precisely the point being proven.
				MauiProgram.Log(await PageProbe.CheckAppPipelineAsync(_webView, MauiProgram.Log));
				// Media BEFORE the reload probe: the reload replaces the document, so anything asserted
				// about the page's <video> has to happen while that document is still the one under test.
				MauiProgram.Log(await PageProbe.CheckMediaAsync(_webView, MauiProgram.Log));
				// And the same thing through the page's OWN button, because the two are different code and
				// only the synthetic one was ever exercised — see CheckUiPlaybackAsync.
				MauiProgram.Log(await PageProbe.CheckUiPlaybackAsync(_webView, MauiProgram.Log));
				// To sabotage-verify the gate below, wrap it in:
				//     using var s = PageProbe.SabotageMainDocument(_media.Interceptor!, MauiProgram.Log);
				// Done 2026-08-05: FAIL with `title=|nodes=5|text=Not Found`, PASS without.
				MauiProgram.Log(await PageProbe.CheckReloadAsync(_webView, MauiProgram.Log));
			}
			catch (Exception ex) { MauiProgram.Log($"[NAV] probe threw — {ex}"); }

			// The HOST-OWNED player (D54). It runs HERE for a precondition, not for tidiness: it opens the
			// STAGED clip, so it cannot start before PrepareAsync above has copied it out of the app
			// package — and after the page probes, because two things making sound at once would make
			// either result unreadable.
			//
			// 🔴 BY ITS OWN TYPE, not IMediaPlayer (2026-08-08). The shells no longer claim IMediaPlayer —
			// that resolves to the PAGE-BACKED player everywhere now — and asking for the contract here
			// would not merely test the wrong object, it would HANG: the page-backed player's OpenAsync
			// completes on the page's first PLAYER_REPORT, and there is no element behind this probe to
			// send one. Absent-by-design and quietly-wrong look identical from the outside (D63), so the
			// probe must name the type it means.
			//
			// GetService, not GetRequiredService: a shell may ship no native player, and the probe reports
			// that as a fact rather than a failure.
			try
			{
				// ⚠ ONE ARM PER PLATFORM, not one arm for "mobile". The types are genuinely different now
				// (D66-era restructure), so a shared arm naming either of them fails to compile on the
				// other — which is exactly what a blanket rename did here, and what building on the Mac
				// caught. There is no shared name left to reach for, and that is the point.
#if ANDROID
				await MediaPlayerProbe.RunAsync(services.GetService<Shenora.Android.AndroidMediaPlayer>(), MauiProgram.Log);
				// D80's question, and it needs the SAME player one clip further on: `MediaPlayerProbe` plays
				// an .mp4 every webview already opens, which proves the player runs and nothing about the
				// gap the picture surface exists for.
				await MediaSurfaceProbe.RunAsync(services.GetService<Shenora.Android.AndroidMediaPlayer>(),
					services.GetService<Shenora.Modules.Media.IMediaSurface>(), MauiProgram.Log, RunStageLadderAsync);
				// The TRANSCODE tier, after the player — it asserts its output by PLAYING it, so it needs the
				// same player and there is no point running it if the player itself did not work.
				//
				// ⚠ Its own pipeline, WITH A LOG, rather than the registered singleton. The host registers the
				// converter without a sink (nothing threads one through `MobileHostExtensions`), and a codec
				// failure then reaches `Mp4Remuxer`, which reports `SourceUnreadable "malformed source"` —
				// blaming the FILE for a fault belonging to the codec. This is the app doing what an adopter
				// debugging the same thing would have to do.
				var diagnosticPipeline = new Shenora.Modules.Media.MediaConversionPipeline();
				Shenora.Android.AndroidMediaAudioConversion.Use(diagnosticPipeline, AppCallback.Logger(MauiProgram.Log));
				await TranscodeProbe.RunAsync(diagnosticPipeline,
					services.GetService<Shenora.Android.AndroidMediaPlayer>(), MauiProgram.Log);
#elif IOS || MACCATALYST
				await MediaPlayerProbe.RunAsync(services.GetService<Shenora.iOS.IosMediaPlayer>(), MauiProgram.Log);
				// ⚠ The SAME ladder on iOS: the layers differ (WKWebView carries a third one on its scroll view)
				// but the question does not, and passing no stage would leave the shell honestly unable to show
				// a picture with nothing saying why. Run on the simulator: the picture shows at rung 5.
				await MediaSurfaceProbe.RunAsync(services.GetService<Shenora.iOS.IosMediaPlayer>(),
					services.GetService<Shenora.Modules.Media.IMediaSurface>(), MauiProgram.Log, RunStageLadderAsync);
				// Same as the Android arm: its own pipeline WITH a log, because the host registers the
				// converter without one and a codec failure is otherwise reported as a malformed file.
				var diagnosticPipeline = new Shenora.Modules.Media.MediaConversionPipeline();
				Shenora.iOS.IosMediaAudioConversion.Use(diagnosticPipeline, AppCallback.Logger(MauiProgram.Log));
				await TranscodeProbe.RunAsync(diagnosticPipeline,
					services.GetService<Shenora.iOS.IosMediaPlayer>(), MauiProgram.Log);
#else
				await MediaPlayerProbe.RunAsync(null, MauiProgram.Log);
#endif
				// 🔴 DEAD LAST, AFTER EVERY NATIVE PLAYER PROBE, and the ordering is a measured requirement
				// rather than tidiness. Started earlier, the page's <audio> is PAUSED within a second —
				// `IMediaPlayer` opens a file, takes the audio session, and the page loses it. Measured on
				// an iPhone 2026-08-09: `audio playing t=0.00` … `audio PAUSED — t=2.86s`, immediately
				// before the transcode probe. That interaction is correct behaviour and it makes any
				// background-audio measurement started before it meaningless.
				MauiProgram.Log(await PageProbe.StartBackgroundAudioAsync(_webView, MauiProgram.Log));

				// After that one for the same audio-session reason, and it drives a different element: the
				// <video>, which is what `reportPlayer` is wired to and therefore what the host's believed
				// position comes from. Leaves playback RUNNING on purpose — the measurement is what
				// `HANDOFF` says when something backgrounds the app next.
				MauiProgram.Log(await PlayheadProbe.ArmAsync(
					_webView,
					MauiProgram.Shenora?.Services?.GetService<Shenora.Modules.Media.IMediaPlayer>(),
					MauiProgram.Log));

				// 🔴 DEAD LAST, AND DESTRUCTIVE — it tears the live webview down, so every probe above it
				// would be measuring the wreckage. Opt-in per launch for the same reason
				// `ServeDocumentFromDisk` is: a run that did not ask keeps the whole suite intact.
				MauiProgram.Log(await HandlerReleaseProbe.RunAsync(_webView, Content as Layout, MauiProgram.Log, this));
			}
			catch (Exception ex) { MauiProgram.Log($"PLAYER: probe threw — {ex}"); }
		});

		// 🔴 THE TWO ISLAND CLAIMANTS ARE MUTUALLY EXCLUSIVE, and running both is why the Dynamic Island
		// showed "a long bar that only opens the app" on a device for three deploys (2026-08-07).
		//
		// iOS has TWO mechanisms that reach the Island and they are easy to confuse:
		//   · NOW PLAYING (MPNowPlayingInfoCenter + MPRemoteCommandCenter) — the system's MEDIA
		//     presentation. Apple's own look, and what a player is SUPPOSED to use.
		//   · LIVE ACTIVITY (ActivityKit + a widget extension) — a custom, app-drawn card, intended for
		//     deliveries, timers, scores.
		//
		// An app publishing a Now Playing session takes the Island for the media presentation, and a Live
		// Activity started alongside it has nowhere to render. The tell is exact and was documented by a
		// sibling before we hit it: *"the island falls back to the app icon, and tapping it can only open
		// the app"*. This sample published BOTH at startup, so the Island it showed was never the widget's.
		//
		// So the sample picks one, deliberately, and says which. It is a SAMPLE — an adopting app has the
		// same choice to make, and the kit ships both capabilities precisely because different apps want
		// different ones.
		if (IslandClaimant == IslandSurface.NowPlaying)
		{
			// The system media transport surface. Resolved from DI rather than constructed, because that is
			// what an adopting app does and it also proves the registration in UseAndroid/UseIOS picked the right
			// implementation for this platform.
			PlaybackSessionProbe.Run(services.GetRequiredService<IPlaybackSession>(), MauiProgram.Log);
		}
		else
		{
			MauiProgram.Log("[PLAYBACK] SKIPPED — this run claims the Island with a Live Activity instead; "
				+ "publishing a Now Playing session too would take the Island and leave the widget unrendered.");
		}

		// What this DEVICE can decode and encode. Nothing in the kit depends on it — it is a MEASUREMENT,
		// and it is here rather than in a one-off script because the answer is per-device (Android's codec
		// support is vendor-declared) and therefore has to be re-askable on whatever hardware turns up.
		MauiProgram.Log(CodecProbe.Question);
		CodecProbe.Run(MauiProgram.Log);
		// And the KIT's answer to the same question, from DI, so the two independent queries can be
		// compared. A contract that disagrees with the platform is worse than no contract.
		CodecProbe.CrossCheck(services.GetRequiredService<Shenora.Modules.Media.IMediaCapability>(),
			services.GetService<Shenora.Modules.Media.IMediaStreamConversion>(), MauiProgram.Log);

		// The pasteboard round trip, for the same reason the codec probe is here: the answer is a fact
		// about the PLATFORM, so only running it on one can produce it.
		// ⚠ Fire-and-forget with a GUARD, never a bare async void — the same rule the media staging above
		// follows, and the reason is the same: this method is not async, and an unobserved faulting task
		// on a startup path takes the app down with a stack that names none of this.
		var clipboardService = services.GetService<Shenora.Core.Shell.IClipboardService>();
		_ = Task.Run(async () =>
		{
			try { await ClipboardProbe.RunAsync(clipboardService, MauiProgram.Log); }
			catch (Exception ex) { MauiProgram.Log($"[CLIPBOARD] probe failed: {ex.GetType().Name}"); }
		});

		// The live status surface. Fire-and-forget with a GUARD, never a bare async void — same rule as
		// the media staging above.
		if (IslandClaimant == IslandSurface.LiveActivity)
		{
			_ = Task.Run(async () =>
			{
				try
				{
					await LiveActivityProbe.RunAsync(services.GetRequiredService<ILiveActivities>(), MauiProgram.Log);
				}
				catch (Exception ex) { MauiProgram.Log($"[ACTIVITY] probe threw: {ex}"); }
			});
		}
	}


	/// <summary>
	/// The NATIVE player for this shell, resolved BY ITS OWN TYPE — the shells deliberately do not register
	/// it as <c>IMediaPlayer</c> (2026-08-08), because the default `IMediaPlayer` is the PAGE-BACKED one and a
	/// shell that claimed the interface silently stopped `useMediaPlayer(ref)` working.
	/// <para>
	/// ⚠ One arm per platform rather than one for "mobile": the types are genuinely different and there is no
	/// shared name left to reach for.
	/// </para>
	/// </summary>
	private static Shenora.Modules.Media.IMediaPlayer? NativePlayer(IServiceProvider services) =>
#if ANDROID
		services.GetService<Shenora.Android.AndroidMediaPlayer>();
#elif IOS || MACCATALYST
		services.GetService<Shenora.iOS.IosMediaPlayer>();
#else
		null;
#endif

	/// <summary>
	/// A solid rectangle BESIDE the picture, shown on the last rung of the stage ladder.
	///
	/// <para>
	/// 🔴 <b>THE CONTROL, and without it a dark screenshot accuses the wrong thing.</b> Three shots came
	/// back uniformly dark with the display provably attached and the clock advancing, which has two very
	/// different explanations: the see-through chain is not actually see-through, or the capture cannot
	/// see a <c>SurfaceView</c> at all. This is ordinary MAUI drawing in the same window, so it separates
	/// them — visible means the chain and the capture both work and the picture is the problem.
	/// </para>
	/// <para>
	/// 🔴 <b>It sits BELOW the picture's rectangle, not on it, and that is a correction.</b> Drawn at the
	/// same place it competes for those pixels with the surface it is meant to exonerate — a
	/// <c>SurfaceView</c> punches its hole by writing transparent pixels into the window, and an opaque
	/// box painted over that hole fills them straight back in. Separated, ONE screenshot answers both
	/// questions at once.
	/// </para>
	/// </summary>
	private BoxView? _holeControl;

	/// <summary>Where the control sits, clear of the picture's own 0,0 320x180 rectangle.</summary>
	private const int ControlTop = 220;

	/// <summary>How long each rung is held. Long enough for the harness to see the marker and shoot,
	/// short enough that five of them do not hold the audio session away from the probes that follow.
	/// </summary>
	private static readonly TimeSpan StageStep = TimeSpan.FromSeconds(5);

	/// <summary>The webview's own background before the ladder touched it, so step 3 can be undone.</summary>
	private Color? _webViewBackgroundBefore;

	/// <summary>
	/// Walk the layers between the screen and the shell's picture ONE AT A TIME, so a single run names the
	/// occluder.
	///
	/// <para>
	/// 🔴 <b>EVERY EARLIER SCREENSHOT WAS UNINTERPRETABLE BY CONSTRUCTION.</b> The splash, this page and
	/// the document are all <c>#14161A</c> deliberately — the no-white-flash chain — and a transparent
	/// window over nothing is that colour too. So a dark shot could not say WHICH layer it was showing,
	/// and four of them were read as evidence. Every rung below paints the layer it is testing a colour
	/// nothing else in this app or the system bars is near.
	/// </para>
	///
	/// <list type="number">
	/// <item><b>baseline</b> — the document is still opaque. Expect the page's own UI: it proves the app
	/// is alive, the capture works, and the coloured layers below really are hidden.</item>
	/// <item><b>document</b> — the page's own stylesheet takes the body background and the content away.
	/// <b>BLUE</b> here is the whole D80 assumption holding: the webview widget and the document are
	/// see-through and this page's background paints through them.</item>
	/// <item><b>webview background</b> — the same rung with the control's <c>BackgroundColor</c> set
	/// transparent too, so MAUI's own <c>Background</c> mapper agrees rather than competes with
	/// <c>MobileWebViewTransparency</c>. ⚠ <b>The hypothesis it was written for is REFUTED</b> — measured
	/// 2026-09-04, this rung is pixel-identical to rung 2, so the mapper is not repainting the webview
	/// opaque. It stays as the standing A/B: the day rung 2 goes dark, this one says whether that is
	/// why.</item>
	/// <item><b>page</b> — this page's background goes transparent. <b>RED</b> is the activity window
	/// showing, i.e. one more layer cleared.</item>
	/// <item><b>picture</b> — everything transparent, the control beside the picture. MAGENTA says MAUI
	/// drawing under the webview reaches the screen; the clip's own frames at 0,0 are the pass.</item>
	/// </list>
	///
	/// <para>
	/// ⚠ <b>ONE deploy, five rungs.</b> Iterating a layer per deploy burned six cycles and then killed the
	/// emulator. Each rung announces itself so the harness can shoot it rather than race a fixed sleep.
	/// </para>
	/// </summary>
	private async Task RunStageLadderAsync()
	{
		// Nothing in this app or the system bars is near either of these — "did it appear" needs no
		// colour matching, which is exactly what the dark shots lacked.
		var pageProbeColour = Color.FromArgb("#1040FF");
		var windowProbeColour = Color.FromArgb("#FF2A00");

		try
		{
			await SetStageLayersAsync(pageProbeColour, windowProbeColour,
				webViewTransparent: false, showControl: false).ConfigureAwait(false);
			await RungAsync(1, "baseline", "expect the page's own dark UI",
				await SetDocumentStageAsync(false).ConfigureAwait(false)).ConfigureAwait(false);

			await RungAsync(2, "document", "BLUE = the widget and the document are see-through",
				await SetDocumentStageAsync(true).ConfigureAwait(false)).ConfigureAwait(false);

			await SetStageLayersAsync(pageProbeColour, windowProbeColour,
				webViewTransparent: true, showControl: false).ConfigureAwait(false);
			await RungAsync(3, "webview-background", "expect NO CHANGE from rung 2 — measured, the mapper "
				+ "is not the occluder", "the webview's own BackgroundColor is transparent too")
				.ConfigureAwait(false);

			await SetStageLayersAsync(Colors.Transparent, windowProbeColour,
				webViewTransparent: true, showControl: false).ConfigureAwait(false);
			await RungAsync(4, "page", "RED = the page's background layer is see-through as well",
				"this page's BackgroundColor is transparent").ConfigureAwait(false);

			await SetStageLayersAsync(Colors.Transparent, Colors.Transparent,
				webViewTransparent: true, showControl: true).ConfigureAwait(false);
			await RungAsync(5, "picture", $"MAGENTA at 0,{ControlTop} = MAUI draws under the webview; "
				+ "the clip's frames at 0,0 are the pass", Layout()).ConfigureAwait(false);
		}
		finally
		{
			// The page goes back to the no-white-flash chain whatever happened above — a sample left
			// half-transparent makes every later probe's screenshot lie in a new way.
			await SetStageLayersAsync(Shell, Shell, webViewTransparent: false, showControl: false)
				.ConfigureAwait(false);
			MauiProgram.Log("SURFACE-STAGE: restored — " + await SetDocumentStageAsync(false).ConfigureAwait(false));
		}
	}

	/// <summary>Announce a rung and hold it. ⚠ The layers are applied BEFORE the marker is logged, so a
	/// screenshot taken the moment the harness sees it is of the state the line describes.</summary>
	private static async Task RungAsync(int number, string name, string expect, string state)
	{
		MauiProgram.Log($"SURFACE-STAGE {number}/5 {name} — SHOOT NOW · {expect} · {state}");
		await Task.Delay(StageStep).ConfigureAwait(false);
	}

	/// <summary>
	/// Put the three NATIVE layers into one state, on the UI thread.
	/// <para>
	/// ⚠ The document is not here: it is the page's own, and it is changed by the attribute the stylesheet
	/// reads (<see cref="SetDocumentStageAsync"/>).
	/// </para>
	/// </summary>
	private Task SetStageLayersAsync(Color page, Color window, bool webViewTransparent, bool showControl) =>
		MainThread.InvokeOnMainThreadAsync(() =>
		{
			BackgroundColor = page;
			_webView.BackgroundColor = webViewTransparent ? Colors.Transparent : _webViewBackgroundBefore;
			ShowLayerControl(showControl);
#if ANDROID
			// The window beneath the page. `Platform.CurrentActivity` is the one hosting this page.
			global::Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window?.SetBackgroundDrawable(
				new global::Android.Graphics.Drawables.ColorDrawable(new global::Android.Graphics.Color(
					(byte)(window.Red * 255), (byte)(window.Green * 255), (byte)(window.Blue * 255),
					(byte)(window.Alpha * 255))));
#endif
			// ⚠ Says WHAT HAPPENED, not what was intended. "OPEN" alone was logged for three runs while the
			// control may never have been inserted and the surface may have been laid out at 0x0 — both of
			// which look exactly like a compositing failure from a screenshot.
			MauiProgram.Log($"SURFACE-STAGE layers: page={Hex(page)} window={Hex(window)}"
				+ $" webview={(webViewTransparent ? "transparent" : _webViewBackgroundBefore is { } b ? Hex(b) : "default")}"
				+ $" · control={(_holeControl is null ? "ABSENT" : $"inserted at 0,{ControlTop}")}"
				+ $" · contentIsGrid={Content is Grid} · {Layout()}");
		});

	/// <summary>
	/// <c>#AARRGGBB</c>, and the ALPHA is the point.
	/// <para>
	/// ⚠ <c>Color.ToHex()</c> drops it, so <c>Colors.Transparent</c> and black both print
	/// <c>#000000</c> — a line saying <c>page=#000000</c> for a layer that was turned OFF is the same
	/// class of confidently-wrong instrument as the dark screenshots this ladder exists to replace.
	/// </para>
	/// </summary>
	private static string Hex(Color colour) =>
		$"#{(byte)(colour.Alpha * 255):X2}{(byte)(colour.Red * 255):X2}"
		+ $"{(byte)(colour.Green * 255):X2}{(byte)(colour.Blue * 255):X2}";

	/// <summary>What the picture surface actually IS right now — the second half of every rung's evidence.
	/// A surface laid out at 0x0 and a compositing failure look identical from a screenshot.</summary>
	private string Layout() =>
		$"surface visible={_mediaSurface.IsVisible} {_mediaSurface.Width:0}x{_mediaSurface.Height:0}"
		+ $" at {_mediaSurface.Margin.Left:0},{_mediaSurface.Margin.Top:0}";

	private void ShowLayerControl(bool show)
	{
		if (show && _holeControl is null && Content is Grid grid)
		{
			// Magenta: nothing else in this app or the system bars is anywhere near it.
			_holeControl = new BoxView
			{
				Color = Colors.Magenta,
				HorizontalOptions = LayoutOptions.Start,
				VerticalOptions = LayoutOptions.Start,
				WidthRequest = 320,
				HeightRequest = 180,
				Margin = new Thickness(0, ControlTop, 0, 0),
			};
			// FIRST child: behind the webview, like the picture surface it stands in for.
			grid.Children.Insert(0, _holeControl);
		}
		else if (!show && _holeControl is not null && Content is Grid g)
		{
			g.Children.Remove(_holeControl);
			_holeControl = null;
		}
	}

	/// <summary>
	/// Ask the PAGE to enter or leave its stage, and read back what that did to it.
	/// <para>
	/// 🔴 The shell sets an ATTRIBUTE and nothing else; the two rules it selects live in the page's own
	/// stylesheet. Turning the document off from outside — which is what <c>dev.mjs android eval</c> did
	/// for four runs — demonstrates that a document CAN be made transparent, never that a page can do it
	/// for itself, and the second is the thing an adopter ships.
	/// </para>
	/// <para>
	/// ⚠ It REPORTS rather than assumes: a rule that failed to match and a rule that matched perfectly
	/// produce the same silence, and the computed values are what tell them apart.
	/// </para>
	/// </summary>
	private async Task<string> SetDocumentStageAsync(bool on)
	{
		const string report = "'stage=' + (document.documentElement.getAttribute('data-native-stage') || 'off')"
			+ " + ' body=' + getComputedStyle(document.body).backgroundColor"
			+ " + ' content=' + getComputedStyle(document.getElementById('scroll')).visibility";
		var set = on
			? "document.documentElement.setAttribute('data-native-stage', 'full')"
			: "document.documentElement.removeAttribute('data-native-stage')";
		// ⚠ ONE EXPRESSION — `PageProbe.Safe` wraps the script in `return (…)`, so a statement would not
		// parse. The comma operator does the work and still yields the report.
		return await PageProbe.EvaluateAsync(_webView, $"({set}, {report})").ConfigureAwait(false)
			?? "the page did not answer — the stage attribute may never have been set";
	}

	private void OnUnloaded(object? sender, EventArgs e)
	{
		MauiProgram.Log("page unloaded — disposing the bridge");

		// ⚠ Detach the picture surface by IDENTITY, never unconditionally. On Android the outgoing page
		// unloads AFTER the incoming one has attached (measured at ~0.3 s in the recreation work), so
		// "detach whatever is there" tears down the LIVE page's surface. `Detach` ignores a view that is
		// no longer the attached one, which is what makes this safe to call from either ordering.
		MauiProgram.Shenora?.Services.GetService<MobileMediaSurface>()?.Detach(_mediaSurface);
		// ⚠ NOTHING HERE RELEASES THE WEBVIEW'S HANDLER, deliberately: `_bridge.Dispose()` below does it,
		// because a configuration change kills the app if it is left connected (8 of 10 font-scale changes,
		// measured) and a step an adopter must remember is not a mechanism. This sample is the CONSUMER of
		// that default — if the trials ever regress, suspect `ReleaseHandlerOnDispose` before the page.
		// FIRST, and off the WINDOW rather than this page: the Window outlives MainPage, so a handler left
		// attached here would keep driving a transfer whose player and media route have just been disposed —
		// and would be joined by a second one when the page reloads.
		if (Window is { } window)
		{
			if (_onWindowStopped is { } stopped) window.Stopped -= stopped;
			if (_onWindowResumed is { } resumed) window.Resumed -= resumed;
			if (_onWindowStoppedSeen is { } stoppedSeen) window.Stopped -= stoppedSeen;
			if (_onWindowResumedSeen is { } resumedSeen) window.Resumed -= resumedSeen;
		}
		_onWindowStopped = null;
		_onWindowResumed = null;
		_transfer?.Dispose();
		_transfer = null;
		_onWindowStoppedSeen = null;
		_onWindowResumedSeen = null;

		_documentFromDisk?.Dispose();
		_documentFromDisk = null;

		_media.Dispose();
		_back?.Dispose();
		_back = null;
		_lifecycle?.Dispose();
		_lifecycle = null;
		_safeArea.Dispose();
		_heartbeat?.Dispose();
		_heartbeat = null;
		_bridge?.Dispose();
		_bridge = null;
	}
}
