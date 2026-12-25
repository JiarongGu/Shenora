# The desktop shell — as built

**Maintainer-facing.** What `Shenora.Windows` is made of, in what order it runs, and what each piece
promises. For the invariants you must not break while editing read
[`winforms-shell`](../../.agents/knowledge/winforms-shell.md) and
[`webview2-hosting`](../../.agents/knowledge/webview2-hosting.md); for the mobile shells read
[`mobile-shells.md`](mobile-shells.md); for WHY any of it is this way read the decisions linked below —
**this doc states the design, never the rationale** (D77).

## One package, two halves, one direction

`Shenora.Windows` is a single package (D37) with an internal seam that is enforced rather than
remembered:

| Half | Owns | May reference |
|---|---|---|
| `Shell/` | process init, the window, native services, marshalling | nothing from `WebView/` |
| `WebView/` | WebView2 hosting, serving, the IPC transport, drop zones, window commands | `Shell/` freely |
| `Sessions/` | off-screen and human-in-the-loop browsers | both |

**The direction is `WebView/` → `Shell/`, never the reverse** (D19). Every portable CONTRACT
(`IClipboardService`, `IFileDialogs`, `IUrlLauncher`, `IUiInteraction`, `IUiDispatcher`,
`IFileLockInspector`) lives in `Shenora`; only the Windows implementation lives here (D20), and where one
implementation serves every desktop (`ShellLauncher`, `FileLockInspector`) it lives in `Shenora` too (D88). That is what
lets app logic compile with no Windows reference, and `samples/Shenora.Sample.Logic` is a `net10.0`
project that turns red if it stops being true.

## The run sequence

`UseWindows(options)` registers `WinFormsRunner`, and `ShenoraApplication.Run` executes it. The order is
load-bearing at four points, each marked, and the Chromium engine's three steps (marked C) run only when
`UseChromiumEngine(options)` registered one:

```
C. ChromiumEngine.RunIfSubprocess  ← before everything: CEF's subprocesses exit here
1. single-instance gate            ← FIRST: before any hook takes an OS lock
   LaunchTransfer.TryHandOver    ← a staged update waits: the launch goes to the install's launcher, and this process ends (D106)
2. WinFormsBootstrap.Initialize    ← before any control exists
C. engine.Start(app)               ← after the process init, before any hook or form
3. app.Start()                     ← the shared hook sequence, owned by ShenoraApplication
4. MainForm(services)              ← created, NOT shown
5. IFormInteraction.SetMainForm    ← native services need the window
6. WindowStateManager.AttachTo     ← geometry applied BEFORE the loop shows it
   IStartupScreen.Close, wired     ← a native launcher's screen goes at the form's Shown, or a hidden start's first idle
7. Application.Run(form)           ← or the MessageLoop test seam; when the Windows session ends, 8 runs inside it
8. app.Stop()                      ← reverse order, guarded, runs even if startup failed partway
C. SecondaryWindows.CloseAll, engine.Stop()  ← every browser closes before CEF does
9. guard.Dispose()                 ← LAST and explicit
```

1 is first because a losing launch must answer instantly rather than after building half an app, and
because the WebView2 environment prewarm takes the user-data-folder lock. 2 is before any control
because the DPI and text-rendering settings reject a later call. 6 is before 7 because geometry set
after a form is shown is a visible jump. 9 is explicit — not merely a closed handle — so a `--restarted`
relaunch waiting on the mutex proceeds the moment shutdown work is done.

The engine's subprocess check comes before the gate because an app that runs an exe of its own with no
launcher beside it is every CEF subprocess too, and one that reached the gate would exit without rendering
(derived, since the build's layout never does it). Started without the launcher, as `dotnet <App>.App.dll`,
CEF is pointed at the laid-out `<App>.exe` for its subprocesses, so none runs .NET (measured on both hosts;
before that, each was `dotnet.exe --type=…` with no app to run, and the app crashed). `engine.Start` comes
before any form because a `ChromiumView` opens its browser as its handle is created. And CEF must not shut
down while a browser is open: a `SecondaryWindows` window outlives the main loop on its own thread, so the
runner closes them, and `Stop` waits a few seconds at most for the browsers still closing.

A Windows publish with `ShenoraChromiumPublishFolders` (D96) keeps `<App>.exe`, the shim as `<App>.dll` and
`chrome_elf.dll` (which the launcher imports) at the root, and moves CEF's runtime into `engine\` and the app into
`lib\`. The shim delay-loads `libcef.dll` and loads it itself before any CEF call, in every process: from `engine\`
when that holds it, with `engine\` added to the DLL search for what Chromium loads after. The browser process starts
`lib\<App>.App.dll` when it is there. A missing engine is a message box naming the path (stderr for the console
launcher), and a subprocess stays silent. Such a publish starts through `<App>.exe` only: run as
`dotnet lib\<App>.App.dll`, it does not find CEF.

**On Linux the same option** leaves `<App>` alone at the root, CEF's runtime and `<App>-helper` in `engine/`, and the app in
`lib/`. There is no shim to teach: the helper loads `libcef.so` by an absolute path from its own folder (no rpath), CEF reads
its resources and locales from beside the library, and the .NET apphost, which the SDK points at `<App>.App.dll` beside it,
is rewritten by the build (`ShenoraChromiumPointApphost`) to `lib/<App>.App.dll`, a path it takes below its own folder, and
it then looks for the runtime there too: a self-contained publish keeps its runtime in `lib/`. The app finds `engine/` from
its folder being `lib/` (`LinuxPlatform.EngineOf`), and, as on Windows, `ShenoraPaths` reads the root from it, so `data/` is
beside `<App>`. Seen on real CEF (the Chromium sample, linux-x64, WSL, under openbox on Xvfb: `LinuxWebPanelTests`): the
window up, the page painted, the zygote and the GPU process run from `engine/<App>-helper`, and the window closed by
`WM_DELETE_WINDOW` ends the app. Not run: `dotnet lib/<App>.App.dll` (it should find `engine/` the same way, since its folder
is `lib/`), and linux-arm64.

**What a Windows publish has been seen to do** (the Chromium sample, win-x64, framework-dependent, published to a
fresh folder outside the build tree on a machine with the .NET 10 runtime, 2026-10-22): flat and with folders, each
started from the artifact (its window in 3.6 s and 7.6 s, its data folder created beside it) and closed by a posted
`WM_CLOSE` with exit code 0 and no process left. A self-contained publish (`--self-contained`, flat and with folders) was
started the same way: `coreclr.dll` loaded from the publish folder (from `lib\` with folders), not the machine's .NET.
The SDK needs an apphost for a self-contained app, so the kit leaves `UseAppHost` on there and drops the apphost it
builds from the publish (`_ShenoraChromiumDropApphost`): the exe stays CEF's launcher, and the shim's `get_hostfxr_path`
finds the `hostfxr.dll` beside the app. Unseen: a machine without any .NET installed (this one has one, which the
published app did not use), a machine without the .NET SDK, win-arm64, and any macOS or Linux artifact the release built
(`TASKS.md`).

## The Chromium hosts

`Shenora.Chromium` is a shell of its own on CEF's Views framework and the engine the WinForms shell hosts (D83), and
both start CEF through `CefStartup` with one difference: the Views shell runs CEF's loop on the main thread, which
`UseChromium` and the runner share; the WinForms host runs CEF's multi-threaded loop, because WinForms owns that
thread, and each page's IPC is dispatched on the host's thread (`ChromiumEngine`).

**On Windows the sandbox comes from CEF's launcher**, so both hosts start through `bootstrap.exe` (the app's exe)
and the kit's shim; started any other way (`dotnet <App>.App.dll`) the engine runs unsandboxed and logs a warning.
Sandboxed, the renderers and the storage service run untrusted and the GPU process low; the network service runs at
the parent's level, because CEF starts it with `--service-sandbox-type=none` on Windows, and Chromium's
`NetworkServiceSandbox` feature, switched on, did not change that (measured).

**On Windows a Chromium window wears the app's icon through its window CLASS.** The build stamps the app's
`ApplicationIcon` into its launcher, and `CefStartup` passes that exe's first icon group to CEF
(`chrome_app_icon_id`), which registers Chromium's window class with it instead of its own logo. Measured on the
Chromium sample (`dev.mjs input icons`): the class icon (both sizes) changes from Chromium's to the app's while
`WM_GETICON` stays empty, and the taskbar, Alt+Tab and the tray show the app's icon (seen by eye), Windows falling
back to the class icon. Every top-level window of the process is of that class, and so are the D86 browser process's, which runs the same exe
through the same start: measured on a probe laid out as an app is (`input icons --proc <App>`, CEF 154.0.32, 2026-11-07), its
first window and a second one made over the debugging port (`Target.createTarget` with `newWindow`) both show the app's
class icon at both sizes (the same dominant colour as the exe's own) with `WM_GETICON` empty, and the first still did
after a `Page.navigate` (same icon handles). Chromium's own windows set no icon of their own there. An app with no `ApplicationIcon`, or run as `dotnet <App>.App.dll`, keeps Chromium's.

**The page finds its transport because the shell marks the HTML it serves** (D36): a document from the bundle or from
the app's own pipeline goes out marked (`ChromiumTransport.MarkHtml`), and in development the shell fetches the dev
server's top-level document itself so that it is marked the same way; the dev server serves everything else.

**A page cannot be zoomed unless the app sets `AllowZoom`**, on both engines, with the same name and default
(`ChromiumHostOptions`, `ChromiumEngineOptions`, `WebViewHostOptions`). WebView2 has settings for it
(`IsZoomControlEnabled`, `IsPinchZoomEnabled`) and a shortcut script for Ctrl+plus, minus and 0. CEF has no setting, so
the Chromium shell answers each input its own way (`ChromiumZoom`): the client's keyboard handler takes Ctrl or Command
with plus, minus or 0 (main row and numpad) before Chromium or the page hears it, and a script registered through the
browser's in-process DevTools (`Page.addScriptToEvaluateOnNewDocument`, so for every document, a frame's included) cancels a
Ctrl or Command wheel, which a precision touchpad's pinch also raises, and sets `touch-action: pan-x pan-y` on the document,
which takes a touch screen's pinch away. **Run on real CEF** (the Chromium sample's `ZoomProbe`: a page and a frame of another
origin that report what they hear and the zoom they are at, and a control with `AllowZoom` set, which the same input must zoom or
the probe proves nothing). Linux, real input through the X server's input extension (`LinuxZoomTests`): Ctrl+wheel over the page and
over the frame, and Ctrl with plus, equal, minus, 0 and the numpad's, in the page and in the frame. Found and fixed there: (1)
the script reached the page's own process only, so a Ctrl+wheel over a frame of another site zoomed the page (the frame's wheel
logged `prevented=0`), and each frame target is now attached to as it appears (`ChromiumZoom.GuardFrames`, `Target.setAutoAttach`
with flat sessions) and given the script; (2) Chromium keeps a page's zoom per host in the profile, so a zoom an allowed run made
returned when zoom was no longer allowed, and a main frame now resets a non-default zoom as it starts loading. Guarded, nothing
of any of it zooms and no zoom key reaches either document in any of keydown, keypress or keyup, while a wheel and a minus without Ctrl
are heard as ever. ⚠ With zoom allowed, Linux/Views CEF does not zoom on the keys at all (no accelerator), so there the key guard
changes what the page hears, and unguarded the page hears a `keypress` (charCode 11, 29, 16) after the `keydown` of Ctrl with plus,
equal and 0, which Chromium drops once the keydown was handled, so `BlocksKey` reads no event type. Windows
(`dev.mjs chromium-zoom --posted`, 200% display): the wheel posted to the render widget, Ctrl taken from its `MK_CONTROL`, reached
the frame only (cancelled, no zoom; the control zoomed 2 to 3 and back) and never the page; real input there needs the window in the
foreground, and its keys, its page's wheel and `WM_CHAR` are unmeasured. **What the non-passive wheel listener costs** (Linux, Xvfb with
software GL, 120 wheels a phase, the guard's own listener off, on, off, on in one run, two runs): the wheel-to-scroll latency stayed at
p50 0.1 ms and p95 0.2 ms and the frame time at 16.7 ms with it on or off; the only difference was one outlier of 38 to 133 ms (the frame
time too) in the first phase with it on, none in the second. Unmeasured anywhere: a precision touchpad's pinch (an X input extension or
a mouse cannot make one; Windows turns it into a Ctrl+wheel, which is the case above) and a touch screen's.

**On macOS the data folder is named by the bundle identifier** (D89). The build writes `ShenoraChromiumBundleId` into
`Info.plist`, `com.shenora.app.<App>` unless the app sets it; `ShenoraPaths` reads it from the plist, takes the
bundle's own name when the plist names none, and does not use an identifier that is not a plain name (one that could
walk out of `Application Support`) as a folder.

## Process init: STA or fail

`WinFormsBootstrap.Initialize` is **idempotent** (first call wins) and **throws when the thread is not
STA**, naming `[STAThread]` in the message. Without STA, OLE features — drag-and-drop registration, the
shell dialogs, the clipboard — fail later, inside window creation, as a blocking modal dialog on a window
that is often not visible yet.

It wires all three unhandled-exception channels to one app callback: `Application.ThreadException`
(recoverable), `AppDomain.UnhandledException` (usually terminating), and
`TaskScheduler.UnobservedTaskException` (observed by default, still reported). The app's handler runs
through `AppCallback.Run` — the crash handler must never crash.

The Chromium shell reports the same three to `ChromiumHostOptions.OnUnhandledException`, with the same
`UnhandledExceptionReport` (Core's, D88), wired once per process by its runner after the single-instance gate. Its
UI-thread channel is the dispatcher's: work posted to CEF's UI thread, an `async void` continuation there included,
is caught and the loop goes on, as WinForms' `CatchException` mode does. There is no last-resort dialog: the shell has
no portable one, and what the user sees is the app's.

**Every pump the kit starts catches for itself.** `Application.ThreadException` is a PER-THREAD event, so the handler
`Initialize` adds covers the main window's thread only; on another pump WinForms finds none and shows its own dialog or
ends the process with no record. `SecondaryWindows` threads and the shared STA apartment therefore enter
`WindowThreadExceptions` before they make a control: per-thread `CatchException`, and a handler that reports as the main
window's does (`OnUnhandledException`, then the dialog), through the options `Initialize` took, or to the
`SecondaryWindows` logger when it never ran. `StaThread.RunAsync` is left alone: its thread runs one call, and an exception
there reaches the caller through the task.

⚠ **The last-resort dialog has a per-thread re-entrancy guard.** `MessageBox.Show` runs its own message
loop, so a recurring UI-thread exception is dispatched again while the dialog is up; without the guard
the app accumulates modal dialogs faster than a user can dismiss them.

## Single instance

`SingleInstanceGuard` is Core's, and both desktop shells run it (D88). An OS mutex named per (application,
scope) — scope defaults to the install root, so distinct installs coexist — limited to the USER, and on Windows to
the logon session as it always was, but not to the session on Linux and macOS, where a session is one terminal;
plus a named pipe per user (and per Windows session) that only that user can open, which carries a later launch's
arguments and working directory to the running instance. `TryAcquire` answers **three** ways:
`Acquired`, `AlreadyRunning`, and `Unverified` (the OS would not answer; the guard failed OPEN). Only
`AlreadyRunning` stops the launch.

- **`Unverified` is distinct on purpose.** Both it and `Acquired` mean "keep starting", but an app whose
  reason for being single-instance is a single-writer store may want to refuse or degrade.
- **The `--restarted` handoff** uses the waiting overload (25 s): a relaunch started by the outgoing
  instance overlaps its predecessor's shutdown, while a genuine double-launch keeps the instant answer.
  The blocking wait also observes an abandoned mutex as soon as the kernel does, which the zero-wait path
  can race.
- **The running instance listens once it can come forward** (WinForms: the main form's handle created, so an app
  that starts hidden is reachable; Chromium: the main window open), and only when it `Acquired` the scope. It brings the main window to the front,
  restored and shown, then runs `OnActivated` with the launch. A channel that cannot be opened is logged as a
  WARNING: single instance still works, but a later launch exits quietly and nothing comes forward.
- **The losing launch hands the foreground over** on Windows (`AllowSetForegroundWindow`), since it holds it and
  Windows keeps it from a process the user is not using.
- **A launch that meets an instance starting or shutting down waits for one of them** (`ActivateOrTakeOver`, up to
  `RestartWaitTimeout`), taking short turns at handing itself over and at taking the scope. An instance starting takes
  it once it listens. One shutting down stops listening as its shutdown begins (`StopListening`, as its loop ends,
  before the stop hooks) and lets the scope go last, and the launch starts in its place; of two launches meeting
  one shutdown, the one that takes the scope receives the other. Before, a launch waited 5 s for the channel and
  exited, and one meeting a shutdown connected, handed over its arguments, reported success and exited, and nothing
  came forward. Neither within the wait, and the launch exits. The pipe's messages are unchanged, so a launch of this
  version and an instance of an older one still meet.
- **The Chromium shell has a second rule behind the gate: CEF's.** One process per data folder, and a later
  launch on the same folder is handed to it (`on_already_running_app_relaunch`). A process with the app's pages
  always answers it: left unanswered, CEF opens a Chrome-style window there on the app's profile. The shell takes
  it as a launch with NO arguments (Chromium's command line is its own, not the app's), and a `ChromiumView` engine
  logs it. The launch CEF turned away (CEF's exit code 24) exits quietly from the shell, and fails the engine's
  `Start` with a message that says so. The gate runs before CEF starts, in
  `UseChromium` when the app runs from its layout (D87) and in the runner otherwise, after the subprocess check.
- **Behind the gate, a launch may go to the install's launcher** (`LaunchTransfer`, D106), in both shells: only one that no running instance took, so
  that an update closes nothing. [update.md](update.md), "A start that is not the launcher's".
- **A launch's working directory is the app's folder in a Chromium app on Windows:** CEF's launcher goes there before any code of the kit's (measured), so
  `SingleInstanceLaunch.WorkingDirectory` says that too.

## Ended by something else

What asks a running app to end, besides its own window, and what each shell does (measured on real engines, with the messages
Windows sends given to the app's own windows, and with the Restart Manager itself; a real log-off was not run):

- **Windows' session ends, or an installer closes the app** (`WM_QUERYENDSESSION` to every top-level window, then `WM_ENDSESSION`;
  the Restart Manager sends the same). Windows may end the process any time after the last window has answered, so the stop hooks
  run INSIDE the message: in WinForms from the form's `FormClosed` with `CloseReason.WindowsShutDown`, after the window state is
  saved; in the Chromium shell in `ChromiumRunner.EndFromOutside`. The rest of the shutdown follows if there is time.
- 🔴 **Chromium exits the process on that message, by itself.** A hidden window of its own (`Chrome_StatusTrayWindow` in CEF 154) does
  it, with exit code 0, so an app lost its stop hooks and nothing said so. `WindowsSessionEnd` is a hidden top-level window of the
  kit's on CEF's UI thread. Being asked, before any window is told, it subclasses every other top-level window of that thread and
  keeps `WM_ENDSESSION` from them, so no class name of Chromium's is relied on. With a `ChromiumView` the WinForms host ends the
  app and this only keeps Chromium quiet; `ChromiumEngine.Stop` waits until CEF's windows have been told, since the form is told
  first and shuts CEF down.
- 🔴 **A managed window procedure must be gone before its thread is.** Windows destroys the windows a thread has left as it ends (the
  input method's, on CEF's thread), and one still subclassed then calls into .NET after the runtime has let the thread go: a failed
  CLR assertion, and a process that hangs on it.
- **Another program posts `WM_CLOSE`** (the update launcher, the Task Manager, `taskkill`), where a person's X, Alt+F4 and the taskbar
  come through `SC_CLOSE`. `WindowsCloseRequests` tells them apart, as WinForms does: such a close passes close-to-tray and a
  main window whose input is taken. Before, the launcher waited its 10 s on an app hidden in its tray and killed it.
- 🔴 **Linux and macOS: Chromium takes `SIGTERM`, `SIGINT` and `SIGHUP` as it starts, and on `SIGTERM` exits the process there and then**, with
  exit code 0 (measured on Linux, CEF 154; the other two close its windows). The update launcher, a session or service manager and
  `kill` send it. `PosixEndRequests` takes the three back once `cef_initialize` has returned, or in the context callback where that comes
  first: .NET puts its own handler in with a signal's first registration, so one made earlier would be Chromium's again. Each ends the app
  through `EndFromOutside`, on CEF's UI thread: places saved, tray passed, stop hooks run, then the windows. A signal that comes before the
  app's own start quits with nothing of the app begun; one that comes before Chromium starts has its ordinary meaning.
  They are held until the process ends, for the launcher asks an app that is closing already, and its services are disposed after `Run`.
  Measured on Linux at a dozen moments, from the start to after `Run` returned, with a tray, an instance scope, a page with a
  `beforeunload` and one stuck in a loop: hooks run, and the process gone 0.2 to 0.6 s after what the hooks took. macOS has the same code and has not run it.
- 🔴 **CEF drops a `cef_quit_message_loop` that comes before its loop runs.** An app started early (D87) starts before the loop does, so one
  whose own start threw stayed for good with no window, holding its instance scope. The runner posts the quit, and `Run` throws the exception
  once Chromium has shut down.
- **The Restart Manager refuses to close a Chromium app unforced** (`ERROR_FAIL_SHUTDOWN`, 351, within a second and without asking it):
  Chromium's subprocesses have no window, which it calls an unknown application, closed by force only. Forced, it asks first.
- 🔴 **WebView2 makes its browser process suspended**, and lets it run from a thread of the app's process. An app that ended in between
  left it so for good. It showed on the first start of an executable the machine had not seen, as after an update, closed at once:
  40 of 40 left one, none of 60 since. `BrowserStarts` counts the starts asked for and not finished, for the host and the session
  browsers, and the process's exit waits for such a child to have run, 0.5 s at least and 10 s at most, and then ends it.
  Chromium's own subprocesses showed nothing of the kind (12 starts).

## The main window

`OptimizedForm` is double-buffered with a raw `WndProcHook` seam, and optionally frameless. The frameless
technique: `WM_NCCALCSIZE` keeps Windows' native side/bottom resize borders and gives the TOP back to the
client, so the window is edge-resizable and Aero-snap capable with no visible frame and no content inset.

🔴 **The frameless window keeps `WS_CAPTION`, and maximizes the system's way.** The caption style is what
makes Windows animate a minimize, a maximize and a restore: measured by sampling the screen through each, a
window without it (or maximized by a `SetWindowPos` fill of the work area, as this one once was) showed no
frame between the two states, and one with it showed 4 to 12. `WM_NCCALCSIZE` hides the caption: it gives the
top back to the client, and a maximized window, which the system overhangs past its monitor by its frame on
every side, keeps at the top the inset its sides got, so its client is the work area exactly. So
`Form.WindowState` reads Maximized, the
system's own routes (Win+Up, the caption's double click, Snap, the taskbar) need no interception, and one
`WM_SIZE` handler follows every route for the corners and `MaximizedChanged`. `AppPlacement` stays: it counts
a window minimized from maximized as maximized, which is what the window-state store saves.
- **Un-minimize with `SW_RESTORE`, never `WindowState = Normal`**, which restores the windowed bounds whatever
  the window was; the kit's bring-to-front paths (`WindowActivation`, the single-instance hand-off) do.
- **A saved maximize is applied in `OnLoad`**, before the first show, so the window opens maximized instead of
  animating up from its windowed bounds.
- **WinForms' `ClientSize` setter sizes the window for the styles**, so it counted the hidden caption;
  `SetClientSizeCore` corrects the window by what the client really is.

Chrome commands arrive over IPC on `SHENORA.WINDOW` (`WindowCommandModule` ⇄ `WindowCommands`), and the
route names are constants on both sides, pinned by `WireMirrorTests`. The module is mapped once, for the main
window, and each command acts on the window whose page sent it: the page transports (`WebViewIpcBridge`,
`ChromiumView`) run each dispatch as their control, and the module finds that control's form. A page in
another window commands that window, as an `OptimizedForm` or a plain form; only the main window has the
options' callbacks. The Chromium shell's windows also act on the sending page's own window
(`ChromiumWindowCommands`), but a send from no page does nothing there, and a window that paints its caption
buttons has `SET_THEME`. On either shell, a window that paints its caption buttons takes the page's colours
(`SET_CAPTION_BUTTON_COLORS`); the row's height is the page's rects. Until the page reports them, a WebView2-shell
`OptimizedForm` that paints its buttons holds the system's own cluster at its top right: the size DWM reports for the
window's caption buttons (`DWMWA_CAPTION_BUTTON_BOUNDS`, 292 × 57 px at 200 % on Windows 11, measured), or, where DWM
reports none it can be read by, three of the system's caption metrics at the window's DPI. Not the Chromium strip's
46 DIPs and declared height: that strip belongs to a splash the app composes to match its page, and the WebView2 shell
has none (D104). The page's theme is the
window's too: an `OptimizedForm` takes `SET_THEME` itself, light or dark and the page's `colors` (its fill and its
edge), and keeps the last it was sent, so the app holds no copy of the page's palette; the Chromium shell reads `dark`.

`START_DRAG` from a maximized window goes to the system's move loop, which drags the window off its strip and
restores it under the pointer, as a caption's drag does. Only a maximize the system cannot see (an `IAppMaximizable`,
or the options' `IsMaximized`, with `WindowState` Normal) is refused: the system would drag the maximized size with
restore bounds it does not have. Measured with the real pointer (`SendInput`, the press checked with `WindowFromPoint`
to land on the page) on the desktop sample at 200 %: a press on the strip 36 px below the top of the screen started the
system's move loop (`GUI_INMOVESIZE`), and the window came off maximized at its windowed size (2560 × 1600) within the
first 20 px of a drag down, the pointer at the same fraction of its width; before the change the press started no loop
and 300 px of drag left the window maximized.

**The system menu** is the window's own, whichever way it opens: a page's `SHOW_SYSTEM_MENU`, a right click on a
Chromium page's drag area, Alt+Space, the taskbar. With the real pointer and keys, a right click (on the WebView2
page, through its `contextmenu` handler) and Alt+Space with the page focused opened it on a WebView2 page, a
`ChromiumView` page and the Chromium shell: each engine hands an unhandled Alt+Space to its window by itself. Three
things make that true:
- **A frameless window needs `WS_SYSMENU`, and neither shell's has it by default.** WinForms gives a borderless
  form none, and CEF creates a frameless window without it (style `0x16C70000`, measured). Without it there is
  no menu to open, and `GetSystemMenu` can answer with a menu missing its items, so both helpers refuse a menu with
  none.
- **The items follow the window's placement.** A window maximized its own way (an `IAppMaximizable` the system
  sees as Normal) would be offered Maximize, Move and Size, so `FormCaption.UpdateSystemMenu` sets the items
  before the kit's own menu opens. `OptimizedForm` and a Chromium window maximize the system's way, so the
  system's items are right for them when it opens the menu itself.
- **It opens queued, never inline**, unlike `START_DRAG`, whose loop must start while the button is down. The
  menu is a modal loop, and inline it would hold the route's answer until the menu closed.

**A lone Alt is not the system menu's.** Alt alone or F10 reaches a window as `WM_SYSCOMMAND` `SC_KEYMENU` with no
character, and the system's answer, on an active window with no menu bar, is menu mode on the system menu: the menu
does not open, a framed window lights its caption icon as the only cue, and the next key goes to the menu, not the page.
A frameless window shows no cue, so a lone Alt seemed to take the keyboard away (`GetGUIThreadInfo` flags `0xc`, menu
mode and system menu, with the form as menu owner, measured in an adopting app). A frameless `OptimizedForm` answers
it itself, as Chromium's own frame does; Alt+Space carries its character and opens the menu, and a window with a menu
strip (its `MainMenuStrip`, or any `MenuStrip` among its controls, as WinForms looks) keeps a lone Alt, since WinForms
activates the strip. An inactive window never enters menu mode, so this is measured on an active one. With real keys
(`SendInput`) through the desktop sample's focused WebView2 page, before the change a lone Alt gave `0xc` with the form
as menu owner, and the next key's keydown (a letter the menu has no use for) went to the menu, which ended menu mode;
after it, `0x0` throughout and the next key reached the page. A typed Alt+Space opened the form's system menu (`0xc`) both times, and two Esc presses left it. The four keys of
Alt+Space sent as one `SendInput` batch open nothing, with or without the change (the page sees no Space keydown), so
a probe types them with gaps, as a person does.

## Window state, and the DPI rule

The process is PerMonitorV2, where a form's OUTER size set in code is device px and is not auto-scaled.
So the store holds **logical px** (physical ÷ the form's current-monitor `DeviceDpi`) and restore
multiplies by the DPI resolved fresh this launch; the DPI itself is never persisted.

🔴 **`Apply` MOVES the handle to the saved position FIRST**, then resolves the scale: the handle is
created wherever Windows first places the form (typically the primary monitor), so a `DeviceDpi` read at
`HandleCreated` is the wrong monitor's. Nothing self-heals it afterwards — WinForms' default
`WM_DPICHANGED` handler does not rescale a Form's outer `Size`.

An off-screen saved position is discarded and the window re-centres; a size saved on a bigger display
shrinks to the target's work area.

**The Chromium shell restores the same state** (`ChromiumHostOptions.WindowState` for the main window, and
`ChromiumWindowOptions.StateStore` for a window opened by name, as `SecondaryWindowOptions.StateStore` is), with none of
that DPI arithmetic: CEF's Views measure in device-independent pixels on every OS, and the saved rect goes through as
is, as the window's initial bounds (`get_initial_bounds`); a maximized one opens maximized (`get_initial_show_state`).
It is checked first against every display's WORK AREA (the WinForms shell checks screen bounds), and when dropped the
window is centred on the primary display, so it always opens with bounds to restore to. On one display, or displays
of one scale, the two shells' numbers agree; across monitors of different scales their positions do not carry over,
and a position that lands nowhere is centred. `WindowStateOptions.MinWidth`/`MinHeight` are the window's live
minimum too (`get_minimum_size`), as they are the WinForms form's `MinimumSize`.

CEF has no restore bounds, so the shell keeps the bounds the window last SETTLED at while normal (held 300 ms) and
saves those as it closes (`on_window_closing`), with the maximized flag it last showed. Settled, because macOS
animates a zoom and reports each frame as a normal window's bounds: before the rule, a maximize from the page saved a
frame of the animation (1673×949) as the size to restore to. And a window maximized as it closes drops its newest
normal-looking bounds unsettled, because macOS can end a zoom on its full-screen frame with no maximized change after
it (2 zooms in 21 saved that frame as a Normal size before; none in 25 after).

## The Chromium shell's startup screen on Linux

On Windows the shim is native code CEF's launcher runs before .NET (D103). On Linux the browser process IS the .NET apphost, so nothing
native of the kit's runs first, and a screen there needs a native starter in front of the app: with `ShenoraChromiumStartupScreen` the
build lays `shenora_chromium_starter` out as `<App>`, with the description (the Windows resource's own text) and the PNG appended to the end
of its file, and the app's apphost beside it as `<App>.App` (in `lib/` with a publish into folders: the apphost is then left as the SDK
made it, not pointed at `lib/`). The starter reads its stamp from `/proc/self/exe`; draws the update launcher's own X11 window and
pixels (`shenora::StartupScreen`, compiled into it, libX11 and libXrandr loaded with `dlopen`); starts the app with
`--startup-screen <window id>`, which the app closes at its first window as it does the launcher's; keeps the screen moving until
then, the timeout, or the app's end; and waits for the app, forwarding SIGINT, SIGTERM, SIGHUP and SIGQUIT (held back while it forks, so
none falls between the app's start and its pid) and ending with its status, so a
service manager's main process and a terminal's job stay the one process. With no stamp, with no display, or with `--startup-screen`
already on the command line (the update launcher's screen is the one up) it execs the app and does nothing else; a screen that cannot be shown is
none. Why a starter of the kit's and not the update launcher: D94's launcher updates an install, which most apps do not use, and the
starter is the same screen code without it. **Seen on real CEF** (`LinuxStartupScreenTests`, the Chromium sample under openbox on Xvfb, the screen read
from the X server): its window (WM_CLASS `ShenoraStartupScreen`) was on the display before the app's own window, 300x180 as the build
asked, and gone within seconds of the app's window, closed by the app and not by the 60 s timeout; the starter ended with status 0 when the
window was closed; and with `--startup-screen` on the command line none was drawn. Not seen: a real GNOME or KDE session, a display scale other
than 1, a Wayland-only session, and linux-arm64. The starter is a C++ build over the launcher's sources (`dev.mjs cef-native`, which needs a C++
compiler of CC's family and the X11 headers: libx11-dev, libxrandr-dev), statically linked against the C++ runtime (0.3 MB with zig's, stripped).

## The Chromium shell's startup screen on macOS

The same option lays one native binary, `shenora_chromium_starter` (`starter_mac.mm`, `startup_screen_mac.mm`), out twice in the bundle, and it
takes its half from the name it runs under (D103):

```
<App>.app/Contents/MacOS/<App>                              the starter: CFBundleExecutable
<App>.app/Contents/MacOS/<App>.App                          the .NET apphost
<App>.app/Contents/Frameworks/<App> Startup Screen.app      the screen: LSUIElement, <bundle id>.startup-screen
    Contents/Resources/startup-screen.txt, .png             the description and the picture
```

The starter spawns the screen with its own pid, then `exec`s the apphost with `--startup-screen <the screen's pid>`: the app has the pid
LaunchServices launched, and the screen is its child. `StartupScreen.Close` asks `waitpid` whether that pid is still a running child, sends
SIGTERM, and collects it on the pool. The screen also ends at its timeout, and when its parent is no longer the app. It is a borderless,
non-activating `NSPanel` with the launcher's pixels in two layers (the picture; the bar's rows, replaced each frame), centred in the
`visibleFrame` of the cursor's screen or the primary one. With no window server session, no screen in the bundle, or `--startup-screen` already
given there is none, and the app starts the same. The process now runs `<App>.App`, so `MacPlatform.Helper` drops that suffix to find the CEF
helpers, which carry the bundle's name. **Not yet compiled or run on a Mac.**

## The Chromium shell's splash

`ChromiumHostOptions.Splash` (D92). The WinForms shell needs none of this: its form paints `SplashPanel` at once,
while the Chromium shell's first frame waits on Chromium's GPU process (D87). The splash takes what `SplashPanel`
takes, the main window's render area, and leaves the window's frame to the window: it moves, resizes, maximizes,
minimizes and closes from the moment CEF shows it.

```
(the shim on Windows, the starter on Linux and macOS, before all of it: an opt-in startup screen, D103 — below)
UseChromium        ← with a Card, CEF is NOT started early (D87's exception); with none it is
Run: gate          ← a launch turned away shows nothing
     SplashSession.Start  ← setup; the card, if any (once it is on screen, a launcher's startup screen goes, D94);
                            OnShown work starts on the pool
     cef_initialize       ← holds this thread 360–540 ms; the card draws on its own
     context ready → app.Start (OnStarting) → main window: Opening → Attach
     WindowOpened         ← the splash made over the window's render area, owned by it, not shown
     CEF's show → WindowShown ← the splash shows, never waited on; then the card goes (with no card, a launcher's
                                startup screen goes here)
     main page handshake / closeSplash() → lift once every OnShown has finished
```

- **Three layers.** The component (`SplashContext` + `SplashState`) produces an element tree; `SplashLayout`, the
  same on every OS, turns it into fills, text runs and images in pixels, measuring text through the platform's own
  engine; an `ISplashSurface` per OS paints and presents them. A component's failure costs a frame or the splash,
  never the app. One component draws both windows; `SplashContext.Surface` says which.
- **The card is placed before CEF can say.** `ChromiumWindows.MainWindowPlan` runs `ChromiumWindowGeometry.PlanFor`
  over the OS's work areas (in DIP, taken at the primary display's scale) and the window-state store the window then
  restores from, and `SplashGeometry.CardRect` centres the card on that plan (on its display's work area when the
  window opens maximized). The splash over the window reads the window's own bounds, so nothing there is approximated.
- **The render area** is what the page will draw in: the window's client area; on a frameless window below the title
  strip and inside the resize band Chromium keeps within its edges (`SplashGeometry.ResizeBandDips`, 4: its hit-test
  answers `HTLEFT` and `HTBOTTOM` for the outer 8 pixels at 200 %), none while maximized. What the splash leaves is the
  window's, so its title bar, buttons and edges answer the window's own hit-test.
- **Made before the window shows, shown after.** `WindowOpened`, on CEF's UI thread before CEF's `show`, makes the
  splash owned by the main window from its creation (owned later, the show would raise the main window over it) and
  draws its first frame; `WindowShown`, from a hook right after `show`, reveals it and returns at once, so CEF never
  waits on the splash's thread (measured on Windows: shown 3–7 ms after `show` returns, which itself took 39–85 ms).
  Shown before `show`, it would stand alone until the window appeared, at the wrong size for a window that opens
  maximized, which it is only once shown. The card goes once the splash is on screen, so nothing falls between them. An owned popup of the same process does
  not count as covering the window for Chromium's occlusion tracking, so the page keeps painting under it (measured,
  CEF 154: 106–120 animation frames a second under it; a foreign window over it: hidden, none).
- **It follows the window**: the window's bounds callback snaps it, on its own thread; the OS hides it with its owner.
- **The splash takes the clicks over it**, so none reaches the page loading unseen beneath; a click never activates it
  but brings its window forward, as a click on that window would, so the keyboard stays with the main window.
- **A frameless window's title strip** (`ChromiumSplashOptions.TitleBar`; `KitStrip` decides when) runs from the
  window's show until the page reports caption buttons or drag regions of its own, or the lift, whichever comes first
  (on Linux, where the splash draws it, until the lift).
  CEF reports an empty set of drag regions as each document starts; only a real set ends the strip. It ends at the
  page's first drag regions rather than at the lift because those come 0.1–0.2 s before the page's title bar paints
  (measured), and ending later showed the kit's buttons over the page's own. On Windows the strip's buttons are the
  window's own, painted by `NativeCaptionButtons` and answered by its hit-test, which is what offers Snap Layouts, and
  the rest of it is a drag region; on macOS the traffic lights and a drag region beside them; on Linux the splash draws
  it (below). The strip on Windows and macOS is the window's own area, so it shows the window's background, which the
  window and its browser view paint until the page draws (Views resets it on each theme change, so it is applied again
  there). Its glyphs read on that background (`CaptionButtonPalette.ForBackground`; none or transparent counts as
  light, since CEF paints white) unless the page has set a theme or colours.
- **Windows** (`WindowsSplashSurface`): a layered popup on a per-monitor-aware thread of its own, presented whole with
  `UpdateLayeredWindow`; GDI draws the text (it font-links, so CJK falls back), GDI+ the fills and images. Its bounds
  are read on that thread: read on one that is not per-monitor aware, the client rect comes back scaled, and the splash
  opened at half its size at 200 % (measured). Windows 11 rounds a normal window, so the card cuts all four corners and
  the splash the two at its bottom; a maximized window is square. The card draws its own shadow in a margin (a layered
  window gets none from the compositor) and asks for the foreground as it shows, because a non-foreground window opens
  under the foreground one (measured); Windows' documented rules grant that only to a launch allowed to take the
  foreground, so one started in the background stays under, and one a person double-clicks in Explorer comes to the
  front (measured through the update launcher, 2026-10-08). The splash over the
  window needs none of it: its owner takes the foreground. Measured on Windows 11 at 200 %: the splash at the client
  area exactly (framed) or below the strip and inside the band (frameless); the title bar, the strip and the close
  button answering the main window's hit-test; 0 of 60 samples behind a resize storm 16 ms apart; maximize, restore and
  minimize followed; the page beneath at 122 frames a second; the card ~0.3 s after launch with no 10-ms sample
  between it and the window showing nothing.
- **macOS** (`MacSplashSurface`): a borderless `NSWindow` made on the main thread, after `MacPlatform.Prepare`, since
  `NSApp` must be CEF's own class before anything makes one. A thread of its own renders through CoreGraphics,
  CoreText and ImageIO into a layer the splash owns (no delegate, so AppKit manages none of it). The card's frames are
  committed from that thread in explicit Core Animation transactions, the only kind that reaches the screen from a
  thread with no run loop, while the main thread composes the app and starts CEF. The splash over the window covers
  its `contentRectForFrameRect:`, less a frameless window's strip, masks its bottom corners, has its frames posted to
  the main thread, which CEF's loop runs, and joins the window as a child once that is on screen. With no saved place
  CEF centres the window with AppKit's `[NSWindow center]`, above the middle, so the card asks AppKit where that is
  (`MacScreens.CentredContentDip`, through a window never shown); centred on the work area it sat ~80 points low.
  Measured through the window server's list (macOS 15; `screencapture` without Screen Recording permission shows only
  the wallpaper): the splash below the 28-point title bar or the 32-point strip, through a move and resize and into
  fullscreen, the page beneath at 64 frames a second, the card's centre the splash's. Its corners and a click on it are
  not yet seen (TASKS).
- **Linux** (`LinuxSplashSurface`): an X11 window on a connection and thread of its own, drawn by cairo and pango and
  put up with `XPutImage`; typed `_NET_WM_WINDOW_TYPE_SPLASH`, undecorated, never given the keyboard. Over the window
  it covers the client window (the manager's frame is outside it), transient for it from its creation, so the manager
  keeps it above it. Without a compositor X marks a window covered entirely as fully obscured, and Chromium stops
  drawing it (0 frames a second and hidden under openbox on Xvfb; 60 and visible with a row left), so the splash never
  covers it all: a frameless window's resize band stays clear on every side, a framed one's bottom row. It sends the
  server only the pixels that changed (an indeterminate bar's slide is a few rows, the whole window megabytes), fades
  through `_NET_WM_WINDOW_OPACITY` where a compositor runs, and has no splash without an X display.
- **The Linux strip is the splash's.** The kit paints no caption buttons on Linux, so the splash covers a frameless
  window's strip and draws it: minimize, maximize (restore when maximized) and close, in the palette Windows paints.
  The kit's `CaptionButtons` model decides hover, press and click from X's pointer events, and a click calls the
  window's own command; a press on the rest becomes a move once it travels 4 pixels (`StripGesture`), handed to the
  manager as `_NET_WM_MOVERESIZE` after the pointer's grab is let go, and two presses within 400 ms (GTK's) maximize or
  restore. It stays until the lift: the page's title bar beneath it is not seen before then. Whether the window is maximized is the manager's `_NET_WM_STATE` (fullscreen counts: it keeps no band
  either). It selects every click, which X would otherwise pass up to the manager's windows.
- **Xlib's default error handler exits the process**, and the Linux splash names a window it does not own, the main
  one, which may be gone by the time a request reaches the server. So it calls `XInitThreads` before its first Xlib
  call (two threads hold connections) and installs a handler that answers errors on its own connections and hands
  every other to the one there before. It also sets `WM_DELETE_WINDOW`, which it ignores: a manager closes a window
  without it by killing its client's connection (ICCCM), and Xlib's I/O error handler would then exit the app.
- Measured on Linux, under openbox on Xvfb: a frameless window's splash inset by its 4-pixel band with the page beneath
  at 60 frames a second; a drag from the strip moving the window by exactly the drag, the splash with it; a
  double-click maximizing (no band, the bottom row kept) and a second restoring; a click on its close button ending
  the app; a framed window's splash its client window less the bottom row; the card centred where the window opens and
  gone within one 50-ms sample of the window's splash showing; 30 moves of the window drawing no frame.
- **Until its first frame a frameless window shows Chromium's colours in its strip and band, not its own.** Measured
  under a light Windows theme: `#F3F3F3` from about 0.15 s after the show until the page's first paint (0.44 and
  0.88 s in two runs), never the window's `#1E1E1E`; held dark (D93), `#202020`. On Windows `WindowsSplashCover`
  paints them as the window will meanwhile: a layered popup owned by the main window over its whole client area, under
  the splash, click-through (`WS_EX_TRANSPARENT`), so the window's own strip still takes the drag, the double-click,
  Snap Layouts and the buttons. It is made on CEF's UI thread before the show and shown right after it, not on the
  splash's thread, whose first frame came 110–120 ms after the show. Not before the show: in the one run tried, the
  window then opened under the terminal it was launched from (what was in front at launch was not recorded). It has the desktop's open and close transitions off
  (`DWMWA_TRANSITIONS_FORCEDISABLED`): with them, its pixels came 110 ms after it showed and it faded out over the
  window's colours. It goes at the page's first paint, which `ChromiumBrowser.WatchFirstPaint` learns from Chromium
  over the in-process DevTools protocol (`Page.lifecycleEvent`, within ~35 ms of the pixels) and two animation frames
  after, or at the lift. Without a first paint it stays until the splash's fade ends and goes in one step, to the window
  as it is then: fading it would only fade to Chromium's own colours, which it exists to hide. Its glyphs are drawn
  dimmed when the window is not the foreground, as the window's own are, and again on the next move or resize that finds
  that changed (not on the activation itself, which the cover is not told of). Measured: light only in the window's first ~0.1–0.15 s, during its own open animation, and
  none after. That animation is the app's to keep or drop (`ChromiumWindowOptions.Animations`, `WindowAnimations`,
  the system's by default): off, the cover's pixels came ~40 ms after the show instead of ~130 ms (one A/B, three runs
  each, before the setting existed).

## The app's colour scheme

`IColorScheme` (D93) is the app's setting, `ColorSchemeState` in both desktop shells. The Chromium shell applies it
with `set_chrome_color_scheme` (`ChromiumColorSchemes`): to Chromium's own context before the first window, and
again on CEF's UI thread after each change, the latest setting winning when changes come faster; to a session's
profile as it opens; and where CEF runs inside a WinForms app (`ChromiumEngine`), from the setting the WinForms shell
registers. The windows' default caption-button palette and the splash's `Dark` follow it too. The WebView2 shell
applies it to each `WebViewHost` given it, as its `CoreWebView2` initializes and after each change, marshalled
through the host's `IUiDispatcher` and released with the control. Measured on the Chromium shell (a probe page
reading `matchMedia`): `prefers-color-scheme` dark when started `Dark`, light when started `Light` or `System` under a
light theme, and the page's own change event on each later change that altered it.

## The WebView2 host

`WebViewHost` is the ONE place a WebView2 is configured. `WebViewEnvironment` is separate and built once
per app, because two things can only be decided at environment-creation time: the user-data folder (and
its OS lock) and **custom scheme registration**.

**Prewarm is worth doing because the expensive part needs nothing from you.** The browser-process spawn
plus user-data init is the dominant chunk of WebView2 startup — **measured at ~1–2 s** — and it needs no
control and no message loop. Started first thing, it overlaps DI build, window-state load and form
creation, so by the time a window wants it the task is usually already done and the remaining wait is
often zero.

- **`InitializeAsync` is idempotent and capped** by `InitTimeout`. A faulted or cancelled attempt is NOT
  cached, so the timeout message's "start again" is advice a caller can act on; an orphaned
  user-data-folder lock would otherwise hang init forever.
- 🔴 **An unregistered deferred scheme throws at COMPOSITION.** WebView2 rejects an unknown scheme in the
  network stack before the `WebResourceRequested` filter is consulted, so the page sees a bare
  `TypeError: Failed to fetch` with nothing host-side. The constructor names the missing registration.
- **The app pipeline travels with the options** (D64), so `app.UseFiles(…)` reaches a SECONDARY window
  too rather than being re-wired per window. A throwing pipeline step fails the window loudly.
- Serving is two mechanisms, both proven: a virtual host over an `IWebViewResourceProvider` (embedded
  bundle) and disk-folder mappings. The provider contract is Core's (D95), so the Chromium shell serves the
  same embedded bundle through `ChromiumHostOptions.ResourceProvider`.
- **A page load that finds nothing shows a page, not a bare body** (D95): on the provider's host, a document
  `GET` that neither the bundle nor the app's routes answer gets the bundle's `NotFoundPage` (default
  `404.html`) with status 404, else the kit's fixed page (`WebViewResourceResponse.NotFoundDocument()`). A
  `fetch()`, script, image or form `POST` miss keeps the plain 404. WebView2's `Document` context includes a
  frame's document, so a frame's miss gets the page too; the Chromium shell counts only the main frame.

## Native services, and the STA rule

Every dialog and every clipboard operation runs on a dedicated STA thread — **never inline on the
WebView2's UI thread**, where a dialog conflicts with its message handling.

A dialog opens over the window that asked: `FileDialogs` takes `PageWindow.Current` (the form showing the page whose
request it is handling, set by the page transports as `PageSender`) while that window is open and shown, else the
main window, and blocks that window alone. The dialog's thread is still its own; only its owner handle crosses.

`StaThread` has two entry points, and the difference is the apartment's LIFETIME: `RunAsync` gives a call
its own thread (what a blocking modal dialog wants), `RunSharedAsync` queues onto one long-lived **pumped**
apartment (`Application.Run`) — required because OLE must service `OleFlushClipboard` on that thread.

🔴 **Both halves of that are MEASURED, and both failures are silent.** `SetDataObject(copy: true)` ends in
`OleFlushClipboard`, which asks the data object to render every advertised format into global memory through
the apartment's message loop. Over 8 runs of a copy carrying text + files + HTML + PNG + a private format:

| apartment | result |
|---|---|
| set-then-exit (torn down mid-flush) | **~1 run in 6** returned the PNG as ZEROS of the right length and lost `text/html` — no exception, no error |
| long-lived but NOT pumping | **every run** failed |
| long-lived and pumping (what ships) | clean |

⚠ **Two plausible fixes were tried and REJECTED**: `Application.DoEvents()` after the flush made it *worse*
(34/40 against 29/40), and the residual flakiness after the real defects were fixed turned out to sit below
this repo — PowerShell's own `Set-Clipboard` failed alongside it. So a copy losing half of itself is a
design failure, not a flaky environment, and the pumped apartment is what prevents it.

`ClipboardService` builds ONE `DataObject` for every representation and sets it once, which is what makes
a copy atomic. ⚠ **It TRANSLATES well-known media types into the formats other Windows apps actually
read** — a PNG filed under `"image/png"` is invisible to Explorer, Word and every browser, so the paste
appears to work and produces nothing. An unrecognised type is stored verbatim, which is correct: it is a
private format only the app that wrote it will ask for.

`UseWindows` registers each service with `TryAdd` (an app registration wins) and **exposes the portable
face beside the Windows one, resolving to the same singleton** (D20). Everything is lazy: constructing a
`WindowsPlaybackSession` or a `WindowsMediaPlayer` builds real machinery, and an app that never plays
anything must not pay for it by calling `UseWindows`.

**The Chromium shell's `IUiInteraction` disables the main window's Views** (the window and its browser view),
and a main window opened while blocked opens blocked. ⚠ **On Windows it disables the HWND as well**: Views stops
the page's input, not the frame's, and the kit's caption hit-test would still drag the window and press its
caption buttons. **A close the app did not ask for is refused while blocked** (`can_close`): the window manager's,
which the title bar offers (measured on Linux with Alt+F4; macOS by the same path, not tried), and on Windows a
`WM_CLOSE` from a tool (End task, `taskkill`), which still reaches a disabled window; the kit's caption buttons and
the splash strip's do nothing. The app's own `Close()` goes through, because CEF asks within `window->close()`
(measured on Linux), where a flag marks it.

⚠ **The native player is OPT-IN, by name.** Registering it as `IMediaPlayer` would move audio out of the
page's own element and leave `PLAYER_REPORT` landing on a player with no `Report` to take — nothing would
fail, it would quietly stop working.

## Marshalling has ONE owner

`IUiDispatcher`, constructed **per control**, because different targets run different pumps. The
DI-registered one resolves the main form **lazily per call**: the provider is built before the runner
creates the form, so a dispatcher capturing it at registration captures null. After shutdown the form is
reachable but disposed — `UiTargetState.Gone` is a real outcome, not a defensive branch.

## Secondary windows and sessions

`SecondaryWindows` gives each named window its OWN STA thread and pump; `Open` on an existing name
ACTIVATES rather than recreating. Threads are **background**, so an exit never hangs on a forgotten
window, and everything marshals with non-blocking `BeginInvoke` — a blocking `Invoke` from the IPC thread
deadlocks the UI.

`ChromiumWindowHost` is the default window over that registry for an app whose windows are routes of its own page: it
makes the `OptimizedForm` and its `ChromiumView`, attaches the remembered geometry (a file per escaped name; the escape is
injective, so two names never share one) and disposes the view as the form closes, so the closed window's page stops
hearing the bus. It decides nothing about chrome, title or theme: `ChromiumFormOptions` carries what the app says, and a
`Created` hook runs on the window's own thread before it shows.

The taskbar's pieces are separate, form-level and Windows-only (`TaskbarOverlay`, `TaskbarFlash`, `TaskbarIdentity`), so
a window of the host and the main window wear them the same way. The overlay is subclassed beside the form's own window
procedure to hear `TaskbarButtonCreated`, not through `OptimizedForm.WndProcHook`, so it works on any `Form` and an app's
own hook is left alone.

The sessions are a family of browsers that are not the app's window, written ONCE in `Shenora.Core.Sessions`
over the shell's `ISessionHost` (D91), sharing one `SessionBrowserOptions` (a `record`, so a session can
`with`-override only what it owns, and a shell's options derive from it) and one event catalogue on the app's
`IEventBus`:

| Type | Shape |
|---|---|
| `RenderSessionPool` / `RenderSession` | pooled, off-screen, leased |
| `StreamingSession` | off-screen, screencast frames out |
| `InteractiveSession` | a real window, modal, human-in-the-loop |

A bare `Session…` name means shared by every kind; `InteractiveSession…` / `StreamingSession…` mean one
kind. The host is the narrow part a shell adds: make a browser on its UI thread (off-screen, or a watched dev
window), share a profile across a pool's browsers (`CreateContext`), and open the interactive window. Almost all
the driving (script, the screencast and its input) is the DevTools protocol, which both engines speak.

This package's `Sessions/` folder is the WebView2 host: parked off-screen forms, one environment per profile
context, and the interactive window as a modal `ShowDialog`, which it runs in a post of its own (`IUiDispatcher.Queue`)
so the caller gets the window as it shows and drives it from inside the nested loop. ⚠ **`FormClosed` is not the end
of a window** — cleanup happens after `Application.Run` returns, or a WebView2 child leaves a locked profile folder
behind. ⚠ **The interactive flow ends with its window**: a close nobody holds (the app exiting, a bare `WM_CLOSE`)
takes the window without cancelling `WindowClosed`, so the session stops waiting on the driver then. It ends with its
browser too (`SessionWindowDefinition.OnGone`, `SESSION_BROWSER_GONE`) and with the caller's cancel, and closes the window
itself: one left up holds the app's input and the profile with nothing to show.

⚠ **A page can hang with its engine alive, and neither engine says so** unless a person has typed at it (measured: 45 s of a
blocked page, no event). `SessionController` tells a stuck page from a slow one by two facts together: whether the document has
arrived (`ISessionBrowser.DocumentStarted`), and whether it answers a script. A script's silence alone proves nothing, since one asked
before the server has answered waits with it. A limit is put on the wait only where nobody can end it: once a person has closed the
window, and in a window never revealed. On screen the person decides.

The Chromium shell reuses the same session browser for a fourth shape it does not share with WebView2: a **web panel**
(`ChromiumWebPanel`, D97). `ChromiumWindows.CreateWebPanelAsync` finds a named window on CEF's UI thread, then
`ChromiumSessionHost.CreateChildAsync` makes a `ChromiumSessionBrowser` in a `CefBrowserView` (ALLOY, to match the
window) floated over the window's page as a CUSTOM overlay, with the profile's request context — the same
`Admit`/`ProfileFor` rule as any session (a folder directly inside the data folder, never the app's own). A Views
window presents and routes input only to views in its own widget, which is why it is an overlay and not a raw child
HWND (that first build placed right and showed only its background). The panel exposes the browser as its
`ISessionBrowser` (navigate, script, cookies, events) plus `SetBounds` (client pixels, converted to Views DIP),
`SetVisible` and `GoBack`/`GoForward`/`Reload`/`Stop`, so the host places it in a region its page reserves and draws
its own chrome. The context sets the profile's proxy through Chromium's `proxy` preference and
`persist_session_cookies`. It runs in the shell's own CEF process, which is why it needs no `ChromiumEngine` (that
would be a second CEF init). One code path on Windows and Linux; macOS builds it and has not run it. WHY: D97.

**Seen on real CEF** (Windows, the Chromium sample's opt-in `PanelProbe`, 2026-10-22): the panel's pixels on screen are
its page's, a click and keys posted to the shell's window reach the panel's page, back/forward, `SetVisible` and
`SetBounds` move what is on screen, two profiles keep separate cookies, and across a restart the session cookie stays
with `PersistSessionCookies` true and goes with false (the persistent one stays either way). Its `ISessionBrowser`
members must be called on the shell's UI thread: from another, CEF refuses the DevTools calls behind script and cookies.

**Seen on Linux** (`LinuxWebPanelTests`: the sample's `PanelProbe` run 6 under openbox on Xvfb in WSL, the screen read from
outside through XCB, `dev.mjs linux-tests`): the panel is Views too, so the X window is the main window's alone and there is
nothing of the panel to ask the server about; its place is its page's pixels. Those fill the bounds asked for exactly
(client pixels at the window's origin, scale 1) with none of the panel's own background showing; a second panel opened over
the first covers it where they meet and the first shows elsewhere; `SetVisible(false)` takes the top one off the screen and the
one beneath is whole, `SetVisible(true)` puts it back on top; `SetBounds` moves a panel and the page it covered is the
baseline's again; a closed panel leaves the baseline's pixels; and the main window closed as a window manager closes it
(`WM_DELETE_WINDOW`), with a panel still open, ends the app within 20 s and leaves no window. The same `ChromiumSessionHost.CreateChild`
runs on every OS; only the Windows build had refused it. Not run on Linux: a display scale other than 1, a click or keys
reaching the panel's page, history, and a profile's cookies across a restart (all of them run on Windows above).

A profile's context is let go as its panel (or window) closes, and CEF tears the profile down on its own threads after
that. A context made for the same folder meanwhile read the cookie file early: a recreated panel lost a cookie in 8 of 100
runs of `PanelProbe` 5 (another profile's panel opened and closed in between; without it, none in 6), and in none of 40
with a pause of 250 ms, or of 40 with 1.5 s. Flushing the cookie store before the release changed nothing. So the host
waits 500 ms after a profile's last release before it makes another context for it (`ChromiumSessionHost.ProfileSettle`),
because CEF reports no end of the teardown; a pool's context, made on the UI thread, does not wait.

**The app's hooks on what a window's page asks of the shell** (`ChromiumHostOptions.OnDownloadStarting`,
`OnPermissionRequested`, `OnProcessFailed`, `OnCertificateError`, `OnFileDialog`, `OnAuthRequest`, `OnScriptDialog`, `OnClientCertificateRequest`, `OnPopupRequested`, and `OnDownloadProgress` and `OnPageEnded`, which only watch; D84's defaults stand where an app sets none, or answers false). Run for real
(`SHENORA_SAMPLE_HOOKS_PROBE=1` and `2`, Chromium sample, Windows, a click posted to the window starting each download):
a download the hook gave a path was written there with its content, one handled with no path and one declined were
cancelled; the hook's grant of notifications settled the page's promise as `granted`, and a request it declined got the
default (the position: denied, code 1); a killed renderer reached the hook as `Crashed`, and with `true` the page was
not reloaded, with `false` it was, once. ⚠ CEF reaches `on_before_download` only when the handler also sets
`can_download`, which the kit does. ⚠ A page's later automatic downloads raise a `MultipleDownloads` permission, which the
default policy denies: an app that takes downloads allows it in `OnPermissionRequested`. Run for real (`SHENORA_SAMPLE_HOOKS_DOWNLOAD=auto`
and `autodeny`, two scripted downloads with no click, past the last click's user activation, on a fresh profile; the shell sample
and the `ChromiumView` one alike): the page's FIRST automatic download raised `MultipleDownloads` at the hook once, not the
second. Allowed, both files were saved; declined, neither was written, and the download hook never ran for them. ⚠ An allow is
kept in the profile's data folder: in later runs on the same profile no prompt was raised and both downloads were saved, whichever
way the hook would have answered.
`OnPageEnded` is the app's half of the reset the shell does for itself on a new document (CEF's `on_load_start`, when the renderer
ends, before the browser is let go), once per page. Without it the sample's stream outlived the page that started it: after a reload,
or the page's own renderer dying, every START answered `STREAM_ALREADY_RUNNING` (`dev.mjs desktop-lifecycle chromium`, 4 of its steps).
**The end of the app is CEF's shutdown.** From the window's close to the loop ended and the app stopped took 0.05 to 0.1 s in every run; `cef_shutdown`
then took 0.2 s on a quiet machine and up to 14 s with every core taken by other work, and the process up to 10 s more. A stream running, one stopped
before the close and none ever opened were alike (5 interleaved runs of each), so what is open at the close is not what it waits for. A later launch waits for it, as the single instance is let go last.
`OnDownloadProgress` (CEF's `on_download_updated`) was run the same way: the saved download reported `InProgress` several
times with its bytes (18 of 18) and ended `Complete`; the one the hook cancelled reported `Canceled` with an empty path. ⚠ The
first update of a download arrived before `OnDownloadStarting` ran, with no path yet, and the handler is given to CEF
whenever either hook is set. ⚠ Only 2 of the probe's 3 posted clicks reached the page in 10 of 12 runs, with and without the progress hook
(`decline.txt` never started): the probe's FIRST posted click was the one lost, so the probe now posts until the page has
counted three. Why that first one is lost is not known.
A download's own controls are on the update (`ChromiumDownloadProgress.Cancel/Pause/Resume`, `IsPaused`): the handler keeps the
item callback of each download's latest update in a table of its own, on CEF's UI thread, releases it on the update that ends the
download (or when the handler is freed), and runs a command on that thread whichever thread asks. Run for real
(`SHENORA_SAMPLE_HOOKS_DOWNLOAD=pause` or `cancel`, which makes `yes.txt` arrive as 12 chunks 400 ms apart with no announced
size, and the progress hook act on its first bytes): a pause reported `InProgress paused` at once, the bytes stood still for the
2.5 s it was held and then went on, and the download ended `Complete` with all 196608 bytes; a cancel reported `Canceled` with no
path and the file was absent. ⚠ The updates after the resume jumped by several chunks at once (32768, then 114688): the body had kept arriving in CEF's
buffer while the file stood still.
`ChromiumEngineOptions` carries the same four for the WinForms host's pages (`ChromiumView`, `ChromiumChildBrowser`): they
reach the same `ChromiumBrowser` handlers through `ChromiumPages`. Run for real on a `ChromiumView` (Windows, the same
`HooksProbe` linked into `samples/Shenora.Sample.ChromiumView`, a WinForms form holding one view, its clicks posted to the
page's `Chrome_RenderWidgetHostHWND` child, which a form's own handle is not): every line the shell's windows gave came out
the same, in `1`, `2`, `pause` and `cancel` (the saved download `Complete`, the other two `Canceled` and absent,
notifications `granted`, the position denied, a pause held and resumed to all 196608 bytes, a cancel with no file, the renderer
hook reached as `Crashed`, the page reloaded once only when it answered false).
`OnCertificateError` (CEF's `on_certificate_error`, given to CEF only when the hook is set) was run the same way, on both samples
(`SHENORA_SAMPLE_HOOKS_CERT=allow` or `deny`, a loopback TLS server with a certificate of its own, whose SHA-256 the hook compares
with the one it is given): the page's navigation to it reached the hook as `ERR_CERT_AUTHORITY_INVALID` with the subject, the issuer
and the server certificate's own fingerprint; allowed, the server saw a request over TLS, declined it saw none, and the hook was asked
again on the next navigation. ⚠ CEF asks only about a navigation of the page: a `fetch` of the same server failed with no call to
the hook. ⚠ After an allow the host's later requests (a favicon) reached the server with no second call: Chromium keeps the allow for
the host for the run. Not run: an error Chromium refuses to let an app override (it passes no callback, and the hook is skipped).
`OnFileDialog` (CEF's `on_file_dialog`, given to CEF only when the hook is set) was run on both samples too
(`SHENORA_SAMPLE_HOOKS_FILE=answer` or `cancel`; the page calls `input.click()` inside the last posted click's user activation):
the hook was asked as `Open` with `accept` `[text/plain, .txt, .text;.txt]` (Chromium adds the MIME type's extensions as one
`;`-joined entry) and a default path of the user's profile folder, and no title; answering with a file, the page's `change` event gave
it that file with its content read; answering with none, the page got `cancel`. The probe's posted clicks reached the page in every run
(three `click` lines, `trusted=true`), so the earlier run that lost them was that run's. Not run: a decline, which shows Chromium's own
dialog (a window a person closes), the folder and save modes, and a multiple-file dialog.
`OnAuthRequest` answers an HTTP challenge through the browser's own in-process DevTools (`Fetch.authRequired`), not CEF's
`get_auth_credentials`, which CEF never calls for these pages (CEF 154, Windows). Run on both samples against a loopback server wanting
Basic `probe:secret` (`SHENORA_SAMPLE_HOOKS_AUTH=answer`, `wrong`, `cancel` or `decline`; the page navigates itself to the server): the
hook was asked once with `basic`, realm `probe` and the server's origin, and the server's next request carried the credentials
(`authorized`); `wrong` was asked again at once each time (four asks in about 0.2 s, until the hook cancelled), `cancel` and `decline` left
the server one request with none. ⚠ **The pattern is the cost**, measured by A/B in a build with `Fetch.enable`'s patterns switched from
the environment: an empty list is refused by the protocol alongside `handleAuthRequests` (`Can't specify empty patterns with handleAuth
set`); no pattern matching (a host that never occurs) raised no event at all; omitted, every request paused and the navigation hung
until continued; `*` worked, and `{urlPattern:"*", resourceType:"Document"}` worked and paused five requests in a whole run of the probe.
So the hook pauses documents only (one pause per navigation or frame, each continued at once), and a challenge raised on a script, image or
`fetch` is not asked. Run too (`SHENORA_SAMPLE_HOOKS_AUTHAT=frame` or `first`, both samples, with `answer`): a challenge raised by an iframe of the page
reached the hook once, as the frame's own URL with nothing to tell it from a window's, and the server then saw the credentials (the
page's address stayed); `wrong` in a frame was asked four times as in a window. A challenge on the window's first navigation (the
server's address as the window's own start URL, so Fetch is enabled just after the browser exists) was asked and answered in 5 of 5
runs on the shell sample and once on the `ChromiumView` one, and `decline` there left the server one request. A popup's challenge
cannot arise in a shell window: a popup the hook does not take goes to the user's browser. Run too (`SHENORA_SAMPLE_HOOKS_AUTHSCHEME=digest`, a server checking the Digest response hash
(MD5, qop auth) against `probe:secret`, both samples): `answer` reached the hook once as `digest` (realm `probe`) and the server verified the hash (`authorized`), `wrong` was asked 4 times in all as Basic was.
And a sub-resource (`SHENORA_SAMPLE_HOOKS_AUTHAT=sub`: a page the server serves unchallenged fetches and loads an image from a path it challenges, after a cross-origin `fetch` of the same path from the probe's own page):
the hook was asked 0 times for any of the three, each request reached the server once with no credentials, and the `fetch` was still pending 8 s later, as it was with no hook set (`AUTH=off`):
a sub-resource's challenge is neither asked nor answered, and its request does not settle (both samples, one run each).
Not run: a proxy challenge (`IsProxy`: a window's pages take the system's proxy, which the probe does not touch; only a session panel's profile takes one of its own). A try with
`--proxy-server` given to the sample (it reached the browser process's command line) had the page navigate to a host that only the probe's proxy answers, and the proxy saw no connection at all, so the
switch did not make the window's pages use it and why is not known), the NTLM scheme, and Negotiate.
`OnScriptDialog` (CEF's `on_jsdialog` and `on_before_unload_dialog`, given to CEF only when the hook is set) was run on both samples
(`SHENORA_SAMPLE_HOOKS_DIALOG=answer` or `refuse`; the page raises `alert`, `confirm`, `prompt` and then reloads itself with a
`beforeunload` handler): each reached the hook with its kind, the page's URL as origin, the message and the prompt's default text; `answer`
gave the page `true` and the hook's text and the reload went through (a second load), `refuse` gave it `false` and `null` and the page stayed
(no second load). ⚠ A `beforeunload` reaches the hook with no origin and Chromium's own message (`Is it OK to leave/reload this page?`), which a
page cannot set. Not run: a decline, which shows Chromium's own dialog (a window a person closes), a dialog raised by a frame or a popup, and a
window's own close with a `beforeunload` page.
`OnClientCertificateRequest` (CEF's `on_select_client_certificate`, given to CEF only when the hook is set) was run on both samples
(`SHENORA_SAMPLE_HOOKS_CLIENTCERT=select` or `none`: the loopback TLS server of the certificate probe, requiring a client certificate, and a
certificate of the probe's own put in the current user's personal store for the run and removed, with its key, after it, which the
probe's last log line and a look at the store confirm): the page's navigation reached the hook once, as `127.0.0.1` with the port and no
proxy, offering every certificate of that store (five on the machine it ran on, the probe's among them, each with its subject, issuer,
dates and SHA-256); `select` chose the probe's by its SHA-256 and the server saw that certificate on its request, `none` chose none and
the server saw none. The certificate hook ran first (the server's own certificate is self-signed) and the server's earlier handshakes
that Chromium dropped (its own checks, before the hook) left no request. ⚠ The list is the system's store, not the server's own
list of authorities: the probe's server named none, so every certificate came, and a server that names its authorities narrows it. Not
run: a decline (`decline`: the hook was asked once and the server then saw no page request, so CEF's default, which it documents as the first certificate of the list, completed no handshake on that machine; why is not known, and no picker showed), a throw (`throw`: the server saw none, as the code says), a proxy that asks, a server with an acceptable-issuers
list, a store with one certificate, and a hardware token. ⚠ A server that names its acceptable issuers could not be made from .NET here: `SslStream` on Windows
sends a trust list only from a LocalMachine store (`SslCertificateTrust.CreateForX509Collection` throws `PlatformNotSupportedException`, and so does a CurrentUser store),
and with a store of the probe's own name holding one authority (a client certificate that authority signed in the user's store beside a self-signed decoy), on TLS 1.3 and on TLS 1.2,
and with the machine's Root store read-only, a .NET client's own `LocalCertificateSelectionCallback` was given no issuers by the handshake, so nothing showed the list was sent. In those runs the
hook's offer held the signed certificate and the decoy alike (6 of 6 on offer), which therefore says nothing about whether Chromium narrows by a named list. It needs a TLS server that provably sends
`certificate_authorities`/the CA list (OpenSSL's `s_server -CAfile`, read back by a client first).
`OnPopupRequested` (CEF's `on_before_popup`, which the shell always handles, so the hook adds a question and no handler) was run on both
samples (`SHENORA_SAMPLE_HOOKS_POPUP=take`, `decline` or `browser`; inside the last click's user activation the page calls `window.open`
and clicks a `target="_blank"` link, to a loopback server's address or an `ftp:` one): each reached the hook, `window.open` with
`FrameName` `probe-side` and the link with none, both with `IsUserGesture` true and the page's address as written; `window.open` returned
`null` in every mode. `take` left the server no request in 3 s; the control, `browser` (the hook declining the same addresses), made the
shell hand them to the user's browser, which sent two; `decline` with the `ftp:` address opened nothing. Run too (`SHENORA_SAMPLE_HOOKS_POPUPAT=`,
`take`, both samples): `nogesture` (the same calls 6.5 s after the last click, `active=false`) never reached the hook, in the one run of each sample, and the
server saw nothing, so Chromium's blocker refuses a popup with no gesture before the hook is asked and the hook cannot take or decline it; `frame`
(an iframe that exists before the click, whose own window opens the popup, `active=true` there) reached the hook for `window.open` and the link, 2 of 2 on each
sample, with the same fields as the page's own and the frame's address not offered. ⚠ An iframe made after the click had `active=false` and its popup never reached the hook:
a click's activation reaches the frames that exist, so a page that builds its frame late loses its popups to the blocker. `self`
(`window.open(url, '_self')`) is no popup: the hook was asked 0 times and the page navigated (the server saw it). Run too (`=redirect`, `crossframe`, `beforeunload`, both samples, with `take`):
a popup to an address that redirects reached the hook once per call with the address as written, before any hop (taken, the server saw neither the address nor the redirect, 1 run of each sample);
an iframe of another origin that took the click itself (`active=true` there) and opened the popup reached the hook for `window.open` and the link, 2 of 2 on the shell sample and 1 on the `ChromiumView` one, with the same fields (the frame's address is not offered);
and a popup opened from the page's own `beforeunload` handler as it reloaded never reached the hook (`active=false` there, so Chromium's blocker refused it first; 1 run of each sample). The request also says whether it is a window (`IsWindow`, from CEF's `Disposition` of new window or popup, or the feature list's `isPopup`) and the position and size the page asked for (`X`, `Y`, `Width`, `Height`, each null when CEF's set-flag for it is off, never 0): run too (`SHENORA_SAMPLE_HOOKS_POPUPAT=features`, both samples, with `take`):
`window.open(url, name, 'popup,width=420,height=310,left=50,top=60')` reached the hook as a window at 50, 60 sized 420 by 310, and `window.open(url, name, 'popup')` as a window with none of the four, while the plain call and link were not windows (1 run of each sample).
⚠ **A link clicked with ctrl or shift never reached `OnBeforePopup`, and the shell had left it to CEF**, which navigated THE WINDOW to the address (measured with `POPUPAT=ctrl` and `shift` on the shell sample before the shell handled it: the hook was not asked for the click,
the server saw one browser-initiated request, and the probe page was gone, `PAGE finished: False`). CEF raises `on_open_url_from_tab` for those clicks, which the shell now answers as it does a popup: ctrl was `NEW_FOREGROUND_TAB` and shift `NEW_WINDOW` (so `IsWindow` was false and true), the hook was asked once for each, and with `take` the server saw nothing and the page finished (`POPUPAT=ctrl`, `shift`, both samples, 1 run each; the before state on the shell sample only).
Not run: a middle-click, whose `NEW_BACKGROUND_TAB` a script's `auxclick` could not make Chromium raise (so the request carries no background flag and an app cannot tell a background tab from a foreground one), and the same clicks in a session panel, whose request handler has no `on_open_url_from_tab` either.
Build it like the shell sample
(`ShenoraChromiumLayout` on, the app laid out beside CEF's launcher) and run `Shenora.Sample.ChromiumView.exe` with the same
variables. The probe posts clicks until the page has counted three: its first posted click was lost in most runs, not the
hook's doing (the page counted two of three with the hook off too), which is why a fixed three showed two.

## What is deliberately absent

- **No UI component library, ever** (D13). The splash, the tray menu palette and the drop-zone hover
  class are values the app supplies; the kit ships mechanism.
- **No app FEATURE.** The kit ships primitives and lifecycle hooks; login, updates-as-a-product and
  onboarding belong to the app (D21). `InteractiveSession` ships no driver at all.
- **No platform sniffing on the page.** Capabilities are advertised in the ready handshake (D36); a shell
  that cannot satisfy a capability registers neither the service nor its route.
- **No codec list.** The shell answers what THIS machine decodes (D42) rather than the kit guessing.
- **No `Form.ShowInTaskbar` on a live window.** The setter recreates the HWND, so
  `WindowActivation.ShowTaskbarButton` sets `WS_EX_APPWINDOW` directly.
