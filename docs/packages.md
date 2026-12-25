# The packages, one by one

The [root README](../README.md#packages) has the package table: which package, which registry, which target
framework. This page comes after it: how the set is shaped, then enough of each package to get it working, plus
the trap that costs an afternoon. A whole app, step by step, is [getting-started.md](getting-started.md).

## How the set is shaped

The table's TFM column is there so an adopter can tell whether a package fits without downloading the nupkg
to inspect it. **One shell package per platform** — you reference the one you are building for, and the
two mobile ones are built from a single shared source tree so they cannot drift.

**`Shenora.Windows` offers two TFMs and you pick, which is the point** (D46). Everything in the shell is in
both; the versioned one additionally implements `IPlaybackSession` (Windows' media flyout and lock-screen
transport) and `WindowsMediaPlayer` (the Media Foundation `IMediaPlayer`), because both rest on WinRT and
the WinRT projections exist only when the target framework names a Windows SDK version. Stay on plain
`net10.0-windows` and those two capabilities refuse
by name with the one-line fix in the message; retarget and they work, on a Windows 10 1809 floor. **The kit
does not narrow your supported platforms for a feature you did not ask for.**

Dependencies — the graph is a **fan, one level deep**: each platform shell references `Shenora` and no
other shell, so referencing two shells is impossible by construction rather than by convention. The one
further edge is the Chromium engine, which `Shenora.Windows` references for its `ChromiumView` (D83): its
managed code comes along, and CEF itself only into an app that references `Shenora.Chromium` directly.
(It was a *diamond* while `Shenora.Ipc` sat in the middle; D65 removed that level.)

```
                      Shenora           net10.0    portable: no Windows reference
                         ↑              (Core · Engine · Modules — the IPC stack is
            ┌────────────┼────────────┬───────────────┐  Shenora.Core.Ipc, a NAMESPACE)
            │            │            │               │
   Shenora.Windows  Shenora.Android  Shenora.iOS   Shenora.Chromium   net10.0, Windows + macOS + Linux
   net10.0-windows  net10.0-android  net10.0-ios      ↑   (D81)
            └─────────────────────────────────────────┘   ChromiumView (D83)

   Shenora.Launcher — native; an app's project references it for its build target alone (D50, D105)
```

**There are no optional feature packages — the framework ships as one whole** (D55). `Shenora`
carries media, file operations and archive extraction as namespaces (`Shenora.Modules.Media`,
`Shenora.Engine.Files`, `Shenora.Engine.Compression`) rather than as separate NuGet ids. ⚠ Those
are the names D65 relayered to — a retired PACKAGE id written where a namespace belongs is a `using` an
adopter cannot compile. The
reason they stopped being packages is not size: **a package set is a public statement about what a product IS**, and
`Shenora.Media` + `Shenora.IO` + `Shenora.IO.Compression` on nuget.org read as a shelf of single-domain
libraries. This is a hybrid app framework; those are capabilities it carries. Reference `Shenora`
plus your platform's shell and you have all of it.

**The line is what a CONSUMER experiences, not size** (D53): *making the page host, serve and play what it
was handed* is shell work and lives in `Shenora`; *something only some apps do* earns its own package.
That is why media is in Core and file operations are not — every app that hosts a page can be handed a file
it cannot play; not every app rewrites a directory tree.

**`<video>`, `<audio>` and `<img>` over local files need nothing beyond the shell.** Serving bytes to a
page is resource interception, and that is a SHELL capability (D45): `Shenora` declares
`IWebViewInterceptor` plus a file middleware that does path containment, HTTP ranges and content types,
and each shell implements the contract over its own webview — `WebViewHost.Interceptor` on Windows,
`MobileWebViewInterceptor` on Android and iOS. One route, and the same three lines compile on all three:

```csharp
host.Interceptor.UseFiles(new WebViewFileOptions { AllowedRoots = [libraryDir], Resolve = MyRoute });
```

A file the platform cannot decode simply errors in the element, which is the honest outcome. **Deciding
what to do about that** — probe it, plan it, remux it — is the `Shenora.Modules.Media` namespace, also in
`Shenora`, composed on the same interceptor as a further middleware. An app that only ever serves
ordinary files simply never calls it.

⚠ **One measured platform fact rides on the interceptor, not on media.** Android's webview applies the
`Range` start to whatever body it is handed; WebView2's and iOS's send the body verbatim. So the same
request needs an *unsliced* body on one and a *sliced* body on the other two —
`IWebViewInterceptor.RangeDelivery` reports which, `UseFiles` reads it from the platform so it cannot be
passed in wrong, and a fourth shell cannot compile without declaring its own answer.

**`Shenora.Core.Ipc` is platform-neutral and stays that way.** It is a namespace inside `Shenora`,
which targets `net10.0` and binds to no UI framework at all — the whole transport story (D16) rests on
that: the same envelopes ride WebView2 postMessage on Windows, `HybridWebView` on mobile, and a WebSocket
tomorrow, and a server-side or headless host can dispatch them with no shell anywhere in the graph.
Anything that genuinely needs a window lives one layer up: the UI-thread seam is the portable
`IUiDispatcher` in `Shenora`, implemented once per shell.

App logic that must stay portable references only `Shenora` — `samples/Shenora.Sample.Logic` is
a plain `net10.0` project that proves it, and the same facade runs on all three shells.

Two consumption profiles are supported: **desktop-only** (full postMessage IPC) and **server-backed**
(the app runs its own in-process HTTP server shared with mobile/LAN clients; Shenora provides the
shell and a one-way event fast-path). A `Shenora.Hosting.AspNetCore` package was considered and
**declined** — what it would have held turned out to be five lines of ASP.NET plus a security policy
that belongs to the app (D10).

Shenora is deliberately **headless**: it depends on no UI component library and ships no design
system — applications bring their own. It also ships no product recipes; the mechanisms are here and
the workflows are yours (D21).

⚠ **The package set was reorganised by platform in 0.5.0.** `Shenora.WinForms`, `Shenora.WebView2`
and `Shenora.WebView2.Sessions` are superseded by a single `Shenora.Windows`, and `Shenora.Android` /
`Shenora.iOS` are new. The old ids remain restorable at their last version (0.4.0);
**migration is a rename, not a rewrite** — every type keeps its name and
signature. `CHANGELOG.md` under `### Breaking` has the mapping.

## Using each package

Enough to get each one working, plus the trap that costs an afternoon. The sample app under
`samples/` is the full reference composition.

### `Shenora` — the host, and portability

The builder, lifetime, module registration, environment and app paths — plus the **platform-neutral
contracts** (`IUiDispatcher`, `IFileDialogs`, `IClipboardService`, `IUrlLauncher`, `IUiInteraction`)
and the in-process `IEventBus`.

```csharp
var builder = ShenoraApplication.CreateBuilder(args);
builder.Services.AddSingleton<IMyService, MyService>();
using var app = builder.Build();
app.Run();                       // executes the registered runner (UseWindows supplies one)
```

Put your facades in a plain `net10.0` project that references only this package and inject the
contracts. The compiler then enforces portability instead of a document asserting it — if a Windows
type ever creeps into app logic, that project turns red. See `docs/ADOPTION.md` Stage 4.

### `Shenora.Core.Ipc` — the wire and the dispatcher *(a namespace inside `Shenora`, not a package)*

Typed request/response/notification envelopes, a composable middleware pipeline, IPC modules, and
a structured error contract (`code` + parameters, i18n-ready). Transport-neutral by design: the same
envelopes ride postMessage today and a WebSocket or mobile channel tomorrow.

```csharp
public sealed class SettingsModule : ModuleBase
{
    public override string ModuleName => "SETTINGS";

    protected override Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context,
        CancellationToken ct) =>
        request.Type switch
        {
            "GET"  => Task.FromResult<object?>(_settings.Current),
            "SAVE" => Save(request, context, ct),
            _      => throw UnknownType(request),
        };
}

services.AddIpcModule<SettingsModule>();
services.UseMessageDispatcher();          // error handler → logging → your middleware → modules
```

**Raw exception text never crosses the wire.** A `ShenoraException` carries the app's own code,
parameters and message; anything else becomes `UNKNOWN_ERROR` plus the exception's type name, with
the detail in the host log: the logging your app registers (`builder.Services.AddLogging(…)`), and
nothing hears it in an app that registers none. The one sharp edge: a `ShenoraException`'s message crosses **verbatim**
— so never build one from `ex.Message`, which would turn the sanctioned channel into a bypass.

**`IModuleContext` is the route's world: who it is, how it emits, how it starts long work.**
`context.Publish(type, payload?, scope?)` emits on the host bus under the facade's own module — the
default gesture for progress and state, and it can never drift from
`ModuleName` the way a hand-typed literal at every call site can. A module that publishes hands the bus on,
`class MyModule(IEventBus events) : ModuleBase(events: events)`, and the call throws without it. For work too long to answer inline,
`context.Report(new IpcProgress(40, 100, "steps"))` reports progress on the CURRENT request — no
options record, no second id, nothing to declare. Every request is tracked automatically and the host
stays SILENT for the first 50 ms, so a request that finishes quickly emits nothing at all and only work
that is actually taking a while reaches the page. There, `@shenora/react`'s `useShenoraInvoke()` is one such request
with its progress, a stop button and an honest ending, and `useShenoraRequests()` is a host-backed list of all of
them; neither needs per-feature event wiring.

### `Shenora.Windows` — the shell, the page host, and extra browsers

One package, three areas — `Shell/`, `WebView/` and `Sessions/` in the source. They merged because
this kit is React-in-a-webview by construction: there is no Windows composition that wants the
WinForms primitives and not WebView2.

#### The native shell

Bootstrap with global exception handling, window-state persistence (DPI-correct, via `GetMonitorInfo`
rather than the mis-scaled `Screen.WorkingArea`), single-instance guard, secondary windows on their
own STA pumps, tray icon, frameless `OptimizedForm` with optional native caption buttons, splash
panel, the app's colour scheme (`WindowsHostOptions.ColorScheme`, D93, set on each WebView it is given), and the
Windows implementations of the Core contracts.

```csharp
builder.UseWindows(new WindowsHostOptions { MainForm = sp => new MainForm(sp) });
```

**`CloseReason.UserClosing` also means a programmatic `Close()`.** With close-to-tray on, a
startup-abort path that calls `Close()` leaves a resident process — exit via `ExitApplication()`.

#### Hosting the page

One place a WebView2 is configured: environment prewarm, dev-server vs packaged-bundle loading,
serving (embedded resources, virtual hosts, app schemes), safe defaults for new windows, downloads,
permissions and renderer crashes, plus the postMessage IPC bridge with batched event push.

```csharp
var host = new WebViewHost(webView, options);
var bridge = new WebViewIpcBridge(webView, new WebViewIpcBridgeOptions { Dispatcher = dispatcher, EventBus = eventBus });
await host.InitializeAsync();            // idempotent, bounded by one InitTimeout; cancelled when the window closes meanwhile
bridge.Attach();                         // before Navigate, or the page's first messages are lost
host.Navigate();
```

Construct the bridge **before** `InitializeAsync` — event buffering starts at construction, so
anything emitted during the slow WebView2 init survives. Without `EventBus` it answers requests and
pushes no event. Serving something seekable or large (video,
audio) needs a deferred scheme rather than a folder mapping: a folder mapping cannot honour `Range`.
The handler receives request headers and returns a status, headers and a stream, so nothing is
buffered whole.

#### Extra browsers

> ⚠ **A session can only reach URLs the network can reach.** Each one runs its own browser
> environment with its own profile, and none of the main host's serving — the resource provider, the
> virtual host — is set up in it. So a session can load `http://localhost:…` or the internet, but NOT
> your app's embedded bundle: navigating an off-screen session to your packaged origin renders
> WebView2's "can't reach this page". Affects desktop-only apps serving embedded resources; a
> server-backed app whose pages are already on a loopback origin is unaffected. To serve your bundle
> into a session deliberately, set `VirtualHost` + `ResourceProvider` on its `WebView2SessionBrowserOptions` —
> `docs/guides/sessions.md` has the both-or-neither rule and the CORS caveat.

The sessions are `Shenora.Core.Sessions` types, written once over the browsers each shell makes (D91): this
package makes them in WebView2 (`WebView2SessionHost`), and `Shenora.Chromium` makes them in CEF. Off-screen and
auxiliary browser sessions: a bounded LIFO `RenderSessionPool`,
`InteractiveSession` (a human-in-the-loop window over an isolated persistent profile, driven by
**your** driver), and `StreamingSession` (frames out, input in). The kit ships the mechanics and no
scenario — a worked driver example lives in the sample, to copy and edit. **What a session DOES is
published on the app's own `IEventBus`** (`SessionEvents`, scoped by session id — navigation, DOM,
downloads, web messages, renderer failures), and five hooks decide what happens when a page raises a
dialog, an auth challenge, a certificate request, a popup or a permission prompt. Three of those
prevent a wedge that would otherwise stop an off-screen page for good.
**`docs/guides/sessions.md`** is the guide.

### `Shenora.Chromium` — Chromium instead of WebView2

The kit's own Chromium, through CEF (D81–D84), in either of two hosts. **Its own shell**, on CEF's windows:
frameless chrome with real caption buttons and Snap Layouts, file drops with real paths, native file
dialogs, the clipboard, a tray, one instance per install (a later launch's arguments reach the running app), a
main window that opens where it was left, secondary windows, revealing files and launching processes, naming who holds
a file open, the app's unhandled exceptions, the main window's input taken while something modal runs, the auxiliary
browser sessions, the app's colour scheme (D93), crash reload and dev-server hot reload: a complete shell, so an app on
Windows, macOS or Linux needs
no other shell package (D88). A **splash** the app composes in C# (`ChromiumHostOptions.Splash`, D92) takes the
main window's render area while Chromium starts and the app's boot work runs, with the window's own frame live around
it: the OS draws it, so it shows before Chromium can draw anything, and an optional card shows before the window does. **Or inside a WinForms
app**, as a `ChromiumView` control beside the WebView2 one, keeping `OptimizedForm`, the window commands
and `SecondaryWindows`:

```csharp
// Its own shell.
builder.UseChromium(new ChromiumHostOptions { ContentRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot") });

// Or in a WinForms app: CEF runs beside the WinForms loop, and each view is a page.
builder.UseWindows(new WindowsHostOptions { MainForm = sp => new MainForm(sp.GetRequiredService<ChromiumEngine>()) });
builder.UseChromiumEngine(new ChromiumEngineOptions { ContentRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot") });
// in MainForm: Controls.Add(new ChromiumView(engine) { Dock = DockStyle.Fill });
```

⚠ **Reference `Shenora.Chromium` from the app's own project, with a `RuntimeIdentifier` (`win-x64`), and
name its assembly `<App>.App`.** Its build fetches the pinned CEF build once per machine (about 170 MB
to download, SHA-1-checked) and lays the app out as `<App>.exe`, CEF's launcher, which creates Chromium's
sandbox and starts `<App>.App.dll`. The build refuses a layout that could not start, and an engine with no
CEF beside it says which package to reference. A reference that arrives only through `Shenora.Windows`
carries the code, not CEF. Windows, macOS, where the build makes an app bundle, and Linux, where the machine
needs `libnss3` and `libasound2`. Run from that layout, `UseChromium` starts Chromium itself, so Chromium sets up
while the rest of the app is composed and the first frame comes sooner (D87): call it on the thread that runs the
app. With a splash card, Chromium starts after the card instead, so the card is not held up by Chromium's start (D92). `samples/Shenora.Sample.Chromium` is a whole `UseChromium` app for all three OSes, and
`docs/getting-started.md` (2b) walks through it.

CEF's standard engine decodes no H.264, AAC or HEVC. An app that must play them references
`Shenora.Chromium.Codecs.win-x64` beside `Shenora.Chromium` (D99): the kit's build of the same CEF with those codecs,
whose bytes the layout then comes from instead of the download. Windows x64 only; its version is CEF's, not the
kit's; it comes with no patent licence.

### `@shenora/react` — the client half

Bridge, event bus, store, hooks. Built and tested against the LATEST React (19); 18 is supported and the floor is
enforced rather than assumed — `verify` type-checks the shipped sources against React 18's types, so an API that
does not exist there fails here instead of in your build. 18 is the floor because `useSyncExternalStore` is, and the
store is built on it.

```ts
import { getBridge, configureBridge, useShenoraEvent, createShenoraStore } from '@shenora/react';

configureBridge({ onPostError: (f) => log.error(f.module, f.type, f.error) });
await getBridge().notifyReady();          // starts notification delivery

const settings = await getBridge().invoke<Settings>('SETTINGS', 'GET');
useShenoraEvent<Progress>('JOBS', 'PROGRESS', (p) => setProgress(p.percent));
```

**A route's code before its first `await` runs on the UI thread**, for `invoke` and `post` alike: the host's
dispatch pipeline preserves the caller's synchronization context by design. Measured on the sample, the same
3 s of work stalls the window 2 027 ms when left in the route and 0 ms when handed off and streamed back as events.

**What picks between the two is who waits for the end.** One caller: `invoke`, or `useShenoraInvoke` in a component
when it is slow. Many components, or one mounted later: `post`, with events or a store. The
[client's README](https://github.com/JiarongGu/Shenora/blob/main/src/Shenora.React/README.md) has both, and what each error code says about the work.

---

## Building the frontend bundle

The host serves **HTML no-cache and hashed assets immutable**. Two things follow for the app's build:

- **Content-hash your asset filenames** and let the HTML stay unhashed. Vite does this by default
  (`assets/index-<hash>.js`); the point is that a released HTML file must never be cached, or a user
  keeps loading an old document that references assets you have replaced.
- **Split vendor code into stable chunks** so a one-line app change does not invalidate the whole
  bundle for everyone. With Vite, `build.rollupOptions.output.manualChunks` — pulling React and any
  large third-party library into their own chunks — keeps those hashes steady across releases.

Embed the built output and point the provider at it:

```xml
<!-- WithCulture="false": otherwise MSBuild reads a name like msg.fr.json as a translation and moves it out of the
     app's assembly into a satellite one, and the bundle loses it. -->
<EmbeddedResource Include="wwwroot\**" WithCulture="false" />
```
```csharp
ResourceProvider = new EmbeddedResourceProvider(new EmbeddedResourceProviderOptions
{
    Assembly = typeof(Program).Assembly,
    ResourcePrefix = "MyApp.wwwroot",     // includes the folder segment
})
```

> ⚠ **Dev-loop trap.** A dev server pre-bundles `@shenora/react`. After upgrading the package, clear
> that cache (for Vite, delete `node_modules/.vite`) and restart it — otherwise the page silently runs
> the OLD client: imports resolve to `undefined` and the app renders blank while the host looks
> perfectly healthy.
