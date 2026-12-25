# Auxiliary browser sessions

> **A guide says HOW. The WHY lives in [DECISIONS.md](../DECISIONS.md) and is linked, never
> restated** — that is the rule D57 was written to keep.
> Migrating an existing app? Start at [ADOPTION.md](../ADOPTION.md).

## What this is, in one line

**Extra browsers your app drives, made by the shell it runs in** — off-screen for scraping and rendering,
on-screen for a human, or streamed as frames with synthetic input. Each runs over its own profile, so none of
them is your app's page and none of them can see your app's cookies. The sessions are written once, in
`Shenora.Core.Sessions`, over the shell's `ISessionHost` (D91): the WinForms shell's makes WebView2 browsers, and the
Chromium shell's makes CEF browsers on every desktop ([In the Chromium shell](#in-the-chromium-shell)).

🔴 **The kit ships the MECHANICS and no scenario.** There is no login flow, no scraper, no co-browse
product in here — those are a product, not a mechanism (D21). The worked driver lives in the desktop
sample (`CookieLoginDriver`), and it is a plain consumer of the public seam: copy it, it is yours.

⚠ **Desktop only.** These rest on CDP and on WebView2 primitives neither mobile shell exposes
in-process. **Read D39 before writing a mobile port** — the trap is that one IS buildable behind the
same interface, and the decision records why the result would not be the same capability.

## Which one you want

| Type | It is | Reach for it when |
|---|---|---|
| `RenderSessionPool` → `RenderSession` | a bounded, leased pool of OFF-SCREEN sessions | you render or read many pages, in parallel, unattended |
| `InteractiveSession` | ONE real window over a persistent profile, driven by your code | a human must do something — sign in, solve a challenge — and your code needs what came out of it |
| `StreamingSession` | an off-screen session that emits FRAMES and accepts synthetic input | you are showing a remote page inside your own UI |

All three are constructed directly — **there is no `AddSessions()`**, because a session's lifetime is
yours rather than the container's. All three take the shell's host under `Host` and a `SessionBrowserOptions`
under `Browser`. The shell registers the host: `services.GetRequiredService<ISessionHost>()`, or on Windows
`new WebView2SessionHost(form)` over a control of your own.

## The off-screen pool

```csharp
using Shenora.Core.Sessions;

var pool = new RenderSessionPool(new RenderSessionPoolOptions
{
    Host     = sessionHost,               // the shell's ISessionHost: its browsers, and the UI thread they run on
    Capacity = 3,                         // default
    Browser = new SessionBrowserOptions { ProfileDirectory = profileDir },
    // Your SSRF/allow-list policy. Null means "any http(s) URL", which is rarely what you want.
    NavigationGuard = async (uri, ct) => await MyPolicy.AllowsAsync(uri, ct),
});

await using var session = await pool.LeaseAsync(ct);
await session.NavigateAsync("https://example.test/thing", ct);
var html = await session.GetHtmlAsync(ct);
```

- **`await using`** — a lease returns to the pool on dispose. `RenderSession` is `IAsyncDisposable`
  ONLY, so it can never be a DI singleton (a container's synchronous `Dispose()` would throw).
- ⚠ **Dispose the POOL on the UI thread** — it is the one call here that does not marshal for you. A
  `FormClosed` handler, or before `Application.Run` returns; never a worker thread's container disposal.
- ⚠ **Returning a lease resets the DOM and JS, NOT the profile.** Cookies, `localStorage` and IndexedDB
  are shared across every lease of one pool, by design. **Separate trust domains need separate pools.**
- **A browser that ends under a lease fails the operation under way at once** with a `SessionEndedException`, and every
  later one on that lease: dispose it and lease again. One whose renderer died while it was being made fails `LeaseAsync`
  or the lease's first operation the same way. The pool discards it, and one that ended between two leases or as it was
  being returned. The type is an `InvalidOperationException`, which is what a refused address throws, so catch it first:
  `RenderProbe` in `Shenora.Sample.Logic` tells the page which one it was.
- An operation that outruns `OpTimeout` (60 s) poisons that instance: it is discarded on return rather
  than re-pooled, because a session that stopped answering will not start.
- A lease whose page `OnWindowRequest` allowed a window is discarded on return too: the reset would close none, and
  the next lease would inherit it. In the Chromium shell the window closes with the discarded browser; in WebView2 it
  is a window of its own (below).

## The interactive window

```csharp
var session = new InteractiveSession(new InteractiveSessionOptions
{
    Host    = sessionHost,                // the window is modal to the main window and wears its icon
    Browser = new SessionBrowserOptions { ProfileDirectory = accountProfileDir },
    Title   = "Sign in",
});

var result = await session.RunAsync(async (controller, ct) =>
{
    await controller.NavigateUntilInteractiveAsync("https://example.test/login", ct);
    // …watch, wait, and return whatever you captured. Null means "nothing came of it".
    var cookies = await controller.GetCookiesAsync("https://example.test", ct);
    return Serialize(cookies);
});
```

- **One at a time.** A second concurrent `RunAsync` answers `SESSION_BUSY` rather than opening a second
  window, and `result.ThrowIfFailed()` turns any failure into a `ShenoraException` an IPC route can
  return as-is. A run right after you cancelled one opens: it waits for the cancelled window to go.
- **The user closing the window is a normal ending**, not a fault — the driver gets its final read
  before the close completes, and the result is what it captured or `SESSION_CANCELLED`, whatever it threw. A script a
  stuck page leaves unanswered ends that read after 5 s.
- **A navigation says how far the page got** (`SessionPageState`), and nothing is ended for being slow:

  | It answers | The page is | Then |
  |---|---|---|
  | `Loaded` / `Failed` | done, or never came | go on, or offer another try |
  | `Interactive` | usable; an image or a tracker has not arrived | go on |
  | `Loading` | still coming: the server is slow | wait, or tell the person |
  | `Unresponsive` | there, and stuck | reveal it, or navigate again |

  `NavigateAsync` waits for the whole page, 30 s at most. `NavigateUntilInteractiveAsync` comes back as soon as a person
  can use it: one tracker whose server never answers otherwise costs the full 30 s.
- ⚠ **A stuck page answers no script.** On screen `ExecuteScriptAsync` waits for as long as the person lets it. In a
  window never revealed nobody can close it, so the call throws a `TimeoutException` after 30 s: catch it to reveal the window or
  navigate again, and otherwise the result is `SESSION_UNRESPONSIVE`. `GetCookiesAsync` still answers.
- **`SESSION_ERROR` is a driver that threw or a browser that would not start, and the reason is in `SessionBrowserOptions.Log`.**
  It is also the `InnerException` of what `ThrowIfFailed` throws, and never crosses the wire.
- **A browser that dies ends the session at once**, whatever the driver is doing: its token is cancelled, a call it is
  waiting on throws a `SessionEndedException`, the window closes, and the result is `SESSION_BROWSER_GONE`. Offer the
  user another run, which works. Anything the driver had read and not yet returned is gone with it.
- **Your own cancel closes the window too**, without waiting for the driver. Nothing it returns after that is used.
- 🔴 **Build the profile path with `InteractiveSession.ComposeProfileDirectory(root, segments)`.** A
  hand-built path is a security bug: Windows silently normalizes `"..."`, `".. ."` and `" . "` to the
  ROOT, and `"acct."`/`"acct "` to the same directory as `"acct"` — so one account's segment can land on
  another's cookie jar. Every obvious blocklist passes those; this method does not.
- 🔴 **`ClearProfile` RETURNS whether the tree is gone — check it when you are telling a user they
  signed out.** The common failure is a window that has not finished closing still holding the lock, and
  a silent false there recreates the exact incident the method exists to prevent. Right after a session ended, use
  `ClearProfileAsync`: the browser keeps the files for up to 2 s after its window has gone, on both engines.

## Streaming a page into your own UI

```csharp
StreamingSession? stream = null;   // this session's own handle, never one field shared by all of them
var over = false;
stream = await StreamingSession.StartAsync(new StreamingSessionOptions
{
    Host    = sessionHost,
    Browser = new SessionBrowserOptions { ProfileDirectory = profileDir },
    // 🔴 A dead renderer ends the session with nobody calling stop — dispose it HERE or the
    // off-screen window and its browser process outlive the app, holding the profile lock.
    OnEnded = _ => { over = true; stream?.DisposeAsync(); },
}, ct);
if (over) await stream.DisposeAsync();   // it died before the handle was set; disposing twice is harmless

await foreach (var frame in stream.Frames.ReadAllAsync(ct)) Show(frame);   // latest-frame-wins
await stream.DispatchAsync(new SessionPointerInput(SessionPointerAction.Down, fx, fy), ct);   // fx, fy: fractions of the viewport, 0..1
```

⚠ **A start takes seconds, and the page can stop it, reload or ask again in them.** Take the place before the first
`await` and free it on a stop, act on the stream a request names and never on "the current one", and put the stream's
name on every event so the page can tell an old end from its own. **End the stream when its page goes**, from the host: a
page's own cleanup does not run on a reload or a crash. That is `CoreWebView2.ContentLoading` on the main window in a
WebView2 shell, and `ChromiumHostOptions.OnPageEnded` in the Chromium one. `StreamModule` in `Shenora.Sample.Logic` and
`StreamViewer.tsx` are both halves of that.

What `stream.Controller` is waiting for ends with the stream, whether it died or you disposed it: a
`SessionEndedException`, after `OnEnded` has run. A start whose browser died throws it too.

⚠ **`DispatchAsync` is single-consumer: await each call before the next.** Overlapping calls reorder
press/move/release and transpose typed keys, which reads as a flaky page rather than as your bug.

## The five hooks — three of them prevent a WEDGE

An off-screen window has nobody to dismiss a modal. Left unhandled, the browser raises its OWN prompt and
the page stops **for good** — so the kit handles all three whether or not you supply a hook, and the
defaults are the safe answer to "nobody is watching".

| Hook | Default when unset | Supply one to |
|---|---|---|
| `OnScriptDialog` | **dismiss** | answer an `alert`/`confirm`/`prompt` |
| `OnAuthRequest` | **cancel** | supply basic-auth credentials |
| `OnCertificateRequest` | **cancel** | choose a client certificate (mutual TLS) |
| `OnWindowRequest` | **suppress** | allow a popup a legitimate flow needs |
| `OnPermissionRequest` | **deny** | grant clipboard, geolocation, … to your OWN page |

```csharp
new SessionBrowserOptions
{
    OnScriptDialog       = d => { d.Accept = true; d.ResultText = "42"; },
    OnAuthRequest        = c => { c.UserName = user; c.Password = secret; },
    OnCertificateRequest = r => r.SelectedIndex = 0,
}
```

- **A throwing hook degrades to the default rather than escaping** — these run inside a browser's callback,
  where an escape is an unhandled UI-thread crash. ⚠ Note the safe direction differs: for the first
  three it keeps the page MOVING, for the last two it keeps REFUSING. A buggy policy must not become an
  open door.
- ⚠ **A handler that appears to do nothing is doing the load-bearing thing.** On WebView2 two of these events
  have no `Handled` property — SUBSCRIBING is what suppresses WebView2's own dialog. Deleting one as dead code
  brings the wedge back.

## Watching what a session does — events, not taps

Every session publishes to the `IEventBus` you hand it, and **the scope is the session's `Id`**:

```csharp
bus.Subscribe(SessionEvents.Module, SessionEvents.NavigationCompleted, session.Id, e => { … });
```

Ten types: `NavigationStarting`, `NavigationCompleted`, `DomContentLoaded`, `SourceChanged`,
`TitleChanged`, `WebMessage`, `DownloadStarting`, `WindowCloseRequested`, `ProcessFailed`, and
`ResponseReceived`.

- **Scope it or you broadcast.** An unscoped emit reaches every subscriber, which is only correct when
  exactly one session exists.
- **`SourceChanged` is the SPA signal** — `history.pushState` raises no navigation event at all.
- **`ResponseReceived` is OFF until `ObserveResponse` selects a URL**, because it fires per subresource.
  It is also the honest primitive behind "tell me when a cookie changes": `CoreWebView2CookieManager`
  raises no events, so a response header is what you actually get. ⚠ It cannot see a cookie set by
  `document.cookie`.
- **`ProcessFailed` publishes EVERY kind**, including the routine self-healing ones (a GPU TDR, an
  unresponsive renderer). Only `RenderProcessExited`/`BrowserProcessExited` are terminal — treating them
  all as death discards a warm pool for a hiccup.

## Two guards, and only one of them holds

🔴 **`SessionBrowserOptions.RequestFilter` FAILS OPEN.** It is a sieve for breadth — a throwing filter
must not break page loading, so a broken one lets requests through (loudly: the first is reported).
**Never make it the only thing between a session and an internal host.**

What holds, both failing closed:
- **`NavigationGuard`**, consulted before every explicit `NavigateAsync`; and
- **the kit's own cross-origin cancellation**, which cancels an unvetted cross-authority main-frame hop
  — so a guard-approved URL answering `302 → 127.0.0.1:8080/admin` is not followed. It compares host
  AND port, and applies to the pool rather than to `InteractiveSession`, where an OAuth redirect
  legitimately crosses hosts.

⚠ Both are MAIN-FRAME only. An iframe is not covered by either.

## Serving your own bundle into a session

A session gets its own environment with **none** of the shell's serving set up — so navigating one to
your packaged origin renders WebView2's "can't reach this page". In the WinForms shell, pass the host's own
two values through `WebView2SessionBrowserOptions` (the options with what only WebView2 has); the same provider
INSTANCE means the session's requests hit a cache the shell already warmed:

```csharp
Browser = new WebView2SessionBrowserOptions
{
    ProfileDirectory = …,
    VirtualHost      = hostOptions.VirtualHost,
    ResourceProvider = hostOptions.ResourceProvider,   // the SAME instance, not a second provider
}
```

Both or neither — either alone is refused at initialization, because on its own it serves nothing and
looks exactly like the bug it would be. **You only need any of this if you serve an EMBEDDED bundle**:
a server-backed app's pages are on a real loopback origin, which a session already reaches.

**D38 is the WHY**, including the two limits that decide whether this fits your case at all: a custom
or deferred SCHEME cannot work inside a session, and a bundle response's CORS header makes this safe
only on a session rendering your own pages. Read it before co-browsing anyone else's.

## In the Chromium shell

`UseChromium` registers `ChromiumSessionHost` as the `ISessionHost`. Three things differ from the WinForms shell:

- **For the pool and streaming, start the shell with `ChromiumHostOptions.OffscreenSessions = true`.** Their browsers
  are windowless, and CEF renders off-screen only if it started that way, so one asked for in a shell started without
  it is refused, naming the option. An interactive session's window, and the pool's development window
  (`VisiblePerSession`), need nothing: they are CEF windows of their own.
- 🔴 **A profile is ONE folder directly inside `ChromiumSessionHost.ProfilesDirectory`**, the shell's data folder:
  `ComposeProfileDirectory(host.ProfilesDirectory, $"{provider}.{account}")`. CEF opens a profile nowhere else, and
  opens any other path off the record with nothing kept, so a nested path is refused, as is the app's own profile.
  One segment works in both shells, so portable code composes it that way.
- **`WebView2SessionBrowserOptions` is refused**, and with it the bundle serving below. The app's origin is served to
  the app's own windows only, so a session reaches a server-backed app's loopback pages and not an embedded bundle.

The rest behaves as on WebView2, with small differences:
- A page's `window.close()` really closes an off-screen browser, whoever opened the page, and that ends the session as a
  dead renderer does: the pool makes another, and a stream's `OnEnded` says `RendererFailed` with `BrowserClosed`. In
  WebView2 it is only reported (`WINDOW_CLOSE_REQUESTED`, in both), and the page goes on.
- A subresource the filter blocks is cancelled rather than answered 403.
- A permission kind carries WebView2's name for it (`Geolocation`, `Camera`, `ClipboardRead`, …).
- `MuteAudio` mutes the browser and leaves autoplay to Chromium's own policy.
- Answering credentials pauses each of that session's requests once, through the DevTools Fetch domain, since CEF
  fails a challenge without asking. Only a session with `OnAuthRequest` pays that cost.
- A popup `OnWindowRequest` allows from the pool or a stream opens off-screen, as their browsers are, with nobody
  driving it. It closes with the session, and its navigations and events are not the session's. In WebView2 it opens
  as a window of its own.
- An interactive session's window takes the main window's input while it shows, through the shell's
  `IUiInteraction` (an app's own registration of it wins). A silent one is never shown, and its page still ran as fast
  as a shown one's (measured on Windows, Linux and the Mac), so `KeepAliveInBackground` has nothing to do here.

⚠ **In both shells a permission decision is kept in the profile.** Later requests from that origin are answered from
the profile without asking the hook again. In the Chromium shell this was measured for a denial: geolocation on a
fresh profile asked the hook, and the next page on that profile was denied without asking. WebView2 documents the
same default (`SavesInProfile`). Clear the profile to be asked again.

## If init times out

Almost always a leftover `msedgewebview2` process holding the profile lock. End the stray processes or
delete the folder; the message says so, and names the directory.

On WebView2 one profile takes one set of browser arguments at a time. A silent `InteractiveSession` and a revealed one
differ in them, and so do sessions with another `MuteAudio`. One after the other works: the second waits the second or two the
first's browser process takes to exit. ⚠ Both at once do not: the second fails after 10 s, and the log names the profile.
A pool on the profile a person signs in to is the usual case; dispose it before the sign-in.
