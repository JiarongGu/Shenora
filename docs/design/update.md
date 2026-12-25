# Shipping app updates — as built

**Maintainer-facing.** How `Shenora.Engine.Update` stages a release, verifies it, and applies it. For WHY
there are two phases at all, **D57**; for the launcher topology, **D50**; for why this is product rather
than devtools, **D56** — **this doc states the design, never the rationale** (D77).

## The shape of the problem

A running process cannot replace its own executable. So the work splits in two, and the two halves run at
different times in different processes:

| Phase | Runs | Owner |
|---|---|---|
| **Stage** — fetch, verify, publish a marker | while the app is alive | `UpdateStage` (`Shenora.Engine.Update`) |
| **Apply** — overlay, remove, clear | with the app not running | `UpdateStage.ApplyAsync`, or a native applier |

**The kit owns the PROTOCOL, not the download.** There is no HTTP client and no release host — an app
fetches bytes however it likes and hands them over through `IUpdateSource`.

## The on-disk layout is a supported contract

```
{UpdateStageOptions.Root}/            ← conventionally {installRoot}/.update
  ready.json                          ← the MARKER. Written LAST.
  staged/
    manifest.json                     ← the FULL release manifest, for the applier's removals
    <every changed file, at its manifest-relative path>
```

`ready.json` is `UpdateStageStatus` as camelCase JSON. An applier that only needs "is there an update"
may test for its existence and nothing more.

🔴 **The two phases are SEPARATELY adoptable, so these three names and the write ORDER are a compatibility
surface with appliers this repo cannot recompile.** Renaming `ready.json`, moving `staged/`, or publishing
the marker before verification are breaking changes no API baseline can see.

**The ordering IS the property.** The marker goes down after every file has matched its hash, so its
existence means "complete and verified" and an applier never re-hashes. A crash mid-download leaves files
and no marker, and the next run restages. The files are flushed to the disk before the marker is written, so a power
cut cannot leave a marker over files that never left the cache.

## Staging: `FetchAsync`

```
GetManifestAsync → diff against installed → fetch ONLY the changeset → write the full manifest
                 → CommitAsync → marker
```

**Only the changeset is staged**, which is why `CommitAsync` takes the manifest of what is IN the stage —
the full release manifest verified against a partial stage would fail on every unchanged file. The full
manifest rides along inside `staged/manifest.json` for the applier's removals, and the overlay makes it the
newly-installed baseline.

A fetch that throws is left to escape: **a partial download must not be staged as if it were whole.**

**A removals-only release still stages**, and downloading nothing is not the same as having nothing to do.
The payload is empty, the apply pass is driven by `staged/manifest.json`, and the dropped files go. Only a
diff with no additions, no updates *and* no removals returns not-pending.
⚠ **"Nothing to download" is not a stopping condition** — treating it as one leaves the dropped files on
disk with no error anywhere, and a dropped-but-still-present assembly is still loadable, which is usually
why a release drops one.

### `CommitAsync` verifies four things, then publishes

| # | Failure it catches | How |
|---|---|---|
| 1 | **truncation** — listed but missing | `File.Exists` per manifest entry |
| 2 | **tamper** — present but wrong bytes | SHA-256 per entry; the hash is authoritative, never the size |
| 3 | **intrusion** — present but unlisted | walk the staged tree, reject anything the manifest does not index |
| 4 | **an unusable applier manifest** | `staged/manifest.json` must parse and list files |

Check 3 exists because `ApplyAsync` overlays the staged **tree**, not the manifest — without it a file
nothing verified reaches the install root. The kit's own `manifest.json` is always exempt; anything else a
clean release legitimately carries is exempted through `UpdateStageOptions.IsUnindexed`.

Check 4 is caught here rather than at apply time because the applier runs after the app has exited, where a
refusal has nothing running to report it. ⚠ It is a **check, never a write** — the manifest passed to
`CommitAsync` is the changeset, the file is the full release. Writing the changeset there would tell the
applier everything else was removed.

🔴 **The "empty manifest" danger belongs to check 4's object, and getting that wrong is what broke the
removals-only case.** An empty manifest tells an applier to delete every tracked path — but the manifest an
applier reads is `staged/manifest.json`, the full RELEASE. `CommitAsync`'s own parameter is the CHANGESET,
which is legitimately empty for a removals-only release; refusing it there defended a different object from
a risk it never carried, and made that release impossible to stage at all.

## Applying: `ApplyAsync`

Portable — no native code, nothing platform-specific.

1. **Read both manifests first.** The overlay overwrites the installed one, and the removal set is the
   difference between them.
2. **See that the stage fits this install** (below), or drop it.
3. **Overlay** every staged file onto the install root.
4. **Remove** `installed − release`, tracked paths only.
5. **Write the new baseline** to `UpdateStageOptions.BaselinePath` (default `{installRoot}/manifest.json`), after the removals, so that a run
   cut short in them computes them again.
6. **Flush** what was written, then **clear** the stage.

🔴 **Run it from OUTSIDE the install root, with the app not running** (D50). A launcher at `{root}/`
overlaying `{root}/app/` can never overwrite or delete itself; overlay a tree containing the running
process and every self-exclusion case becomes yours.

**Removals are tracked paths only, never a directory sweep** — user data lives in the same tree, and only
the manifest knows which files the app owns.

### Where a file has permissions

🔴 **On Linux and macOS a program must stay one, and neither a download nor a manifest carries the permission.** An applier gives the
installed file the staged one's mode, so a staged file is the place for it: `CommitAsync` makes every one that is a program by its content
(ELF, Mach-O, `#!`) executable for whoever may read it, once its hash has matched. Not a manifest field: a release built on Windows has
nothing to write in one, and the manifests already out there have none. ⚠ Both halves are older than the update they carry: the
RUNNING app stages, and the launcher never changes. So a launcher of 0.25.0 is served by the new stage, and an app of 0.25.0 still
stages without it: its next update breaks wherever the executable differs. The native applier also keeps the execute bits the installed
file had, for a stage an app made some other way, and the Chromium shell gives its own CEF helper the bit back as it starts.

On POSIX the native applier replaces a file by a NEW one (unlink, then copy) rather than writing into it: the kernel refuses to write
over a program that runs (`ETXTBSY`), which failed the whole update for one subprocess it had not found, and a library written over under
a process ends that process.

### A stage that does not fit is dropped (D107)

A stage holds what differed from ONE install: the one the app fetched it for. Every file of the release must be in the stage or in the installed
baseline with the release's hash; where one is in neither, the stage lost it after it was verified (a virus scanner), or another version was installed
over the old one by hand. Overlaid all the same, it leaves files of two versions under a baseline that calls them one, and no later update mends that.

- 🔴 **Judged by the manifests, never by the installed files.** A stage dropped because an installed file is damaged would be fetched and
  dropped at every start. Only without a readable baseline does it have to do that the file is there.
- **Dropped and not left:** the app fetches nothing while a stage waits, so one that no start can apply would be its last. So is one whose manifest is
  missing or lists nothing. A manifest that is there and cannot be opened may be another program's doing, and is left for the next start.
- Both appliers do it, and it needs nothing new in the stage: one that an app of 0.25.0 made is judged as well.

### An overlay that was cut short

The native applier copies each file it replaces into `.update/rollback` first and puts them back when a write fails. A launcher that is killed leaves
those copies, and they are the only ones of the installed version: **the next run puts them back before it begins**, so that it too can fail
and leave that version whole. The baseline is copied with them and says whose they are; to a version installed by hand since they are nothing, and
they go. Each copy takes its name once it is whole, and all of them go at once, by a rename, when the overlay is done: from there on the way is forward.

### Failure is graded, not uniform

| Situation | Result |
|---|---|
| no staged manifest, or it lists nothing | **refuse the whole apply** — removals would delete everything — and drop the stage |
| a file of the release in neither the stage nor the baseline | **refuse the whole apply**, and drop the stage |
| no readable baseline (first install, corrupt) | **overlay, remove nothing** |
| baseline cannot be written after the overlay | **applied**; the next apply computes no removals |
| one removal path escapes the root | skip that path, continue |
| one file will not delete | log, continue |

The asymmetry is deliberate: before the overlay a bad manifest means stop, after it the install already IS
the new version and abandoning would leave it half-applied.

## An install that was damaged (D107)

`UpdateStage.VerifyInstalledAsync` answers the baseline without the files that are gone or hold something else. Given to `FetchAsync` in the baseline's
place, those count as not installed: they are fetched with what differs in the next release, or alone when there is none, and the launcher
puts them in at the next start. No baseline that can be read is an empty one, and the whole release is fetched.

- **A file that cannot be opened is not a damaged one:** what holds it says nothing of what is in it, and fetching it again would not end.
- **It reads the install whole:** 0.6 s for a Chromium app's 500 MB from the cache, off the UI thread, at every start of the guide's app.
- ⚠ **It mends an app that starts.** One that does not is mended by its release, unpacked again over the install; `data/` is beside `app/`, and a stage or a
  half-done overlay of the old install is no danger to the new one (above). Nothing goes back to the version before by itself: a release that does
  not start is replaced by hand.

Tried by `UpdateApplyTests`, the launcher's conformance (which kills a launcher during an overlay), and in both shells by `dev.mjs consumer new`: a
damaged download, a file gone and one overwritten, and an app without its logic. **Not tried:** a power cut.

## Path safety

🔴 **The manifest is the only input in this kit that arrives from a remote server, and it drives both
`File.Create` and `File.Delete`.** Two shapes escape a root and neither fails loudly:

1. **A rooted path.** `Path.Combine` silently discards its first argument when the second is rooted — and
   C++'s `std::filesystem::operator/` does the identical thing, which is why the native applier carries the
   same rejection.
2. **A `..` segment**, which walks out the ordinary way.

**Refused at the MANIFEST, not at each call site** (`ManifestDiff.IsSafeRelativePath`). Hash verification
checks a file's CONTENT and never its PATH, and the intrusion check walks the staged directory — so a file
written outside it is not in the walk, is then looked for at the same escaped location, and is found. Both
gates pass. The path is the only thing that can catch this.

`UpdateManifest.Parse` refuses on the same rule, and the difference matters: a poisoned **baseline** must
take `ApplyAsync`'s existing "no usable installed manifest" branch rather than aborting. Failing at parse
puts it there for free; failing only at diff time would throw past that guard and leave an app permanently
unable to update.

`UpdateStage.ResolveTracked` is the one place a manifest path becomes a filesystem path — every write,
existence check and delete goes through it, ending in `PathClaims.IsContained` and therefore
`PathComparison`'s platform case rule.

### Normalization

Manifest paths are forward-slashed and compared **case-insensitively with separators normalized**
(`ManifestDiff.Normalize`, `internal` so the intrusion check uses the same rule rather than a second copy
that can drift). Without separator normalization a file is "added" on every check and never converges;
without case normalization a generator that changes one letter turns a whole release into a full
redownload. A duplicate path throws rather than last-wins — last-wins makes the changeset depend on list
order.

## Sources

`IUpdateSource` is the seam and **the kit ships one implementation of it**, `ZipUpdateSource`: the
interface is `ManifestFile → Task<Stream>`, and a zip entry is exactly that.

- **Multiple archives, not one.** A release is commonly published as one zip per part with a single
  manifest spanning them. Entries are indexed across every archive at construction; a path carried by two
  archives is rejected rather than resolved by order.
- **Streams must be seekable** — `ZipArchive` reads the central directory from the END, which a live HTTP
  response cannot do. Rejected up front, because the natural failure is an unhelpful format error.
- **A manifest entry no archive carries THROWS**, so `FetchAsync` lets it escape rather than staging a
  truncated release.
- ⚠ **Not thread-safe** — a property of `ZipArchive`. Safe with `FetchAsync` today because that opens
  entries sequentially; parallelising that loop without a source per worker corrupts reads.

## Making a release: the `ShenoraRelease` target

`Shenora.Launcher` puts one target into the build of the project that references it (`build/Shenora.Launcher.targets`, D105).
`dotnet build <project> -t:ShenoraRelease` publishes the project into `app/` of a folder it has emptied, writes `app/manifest.json`, and
puts the launcher beside `app/` under the app's name. The folder is the install, and its `app/` is the feed.

- **The publish is the target's own, into its own folder.** `dotnet publish` never cleans the folder it writes to, so a file dropped
  from the app would be in the manifest, and in every install, for good. What it empties is its default folder below `bin/`, and of a
  `ShenoraReleaseDir` only an `app/` whose manifest it knows by its hashes: a web app's folder can hold an `app/manifest.json` too.
- **The manifest is written last, over the files as they are.** The publish is an inner build, so whatever runs after `Publish` (the Chromium layout,
  a signing step of the app's) has run when it returns.
- **What no install could use is refused by name:** no executable of the app's name in the publish, a `manifest.json` of the app's own where
  the baseline goes, two paths that differ in case alone, a RID with no launcher. A Linux release made on Windows is a warning: an update from
  it is fine (`CommitAsync` gives the permission back), and an archive of it starts nothing.
- **Reproducible:** paths sorted, no date. Two releases of the same files have the same manifest.

It is tried by `ShenoraReleaseTests` (the real targets file and a real `dotnet build`) and, from the package, by `dev.mjs consumer new`.

## Which app the launcher starts

`installed_app` and `needs_installed_dotnet` (`include/shenora/app.hpp`) read it from the installed folder:

- **The app in `app/` that has the launcher's own file name**, else the template's `kAppExecutable`. So the stock binary serves an app of any
  name, and an adopter compiles C++ for an icon or a startup screen, never for a name.
- **.NET is looked for on the machine only when the app needs it from there:** a `*.runtimeconfig.json` beside the app, or in the `lib/` of a
  Chromium app published into folders, and no `hostpolicy` library beside that. An app published with its own .NET was refused on a
  machine without one, which is the machine it is published for. Where nothing says (a single file, no .NET app) the app is started, and its own
  host says what it lacks.
- An app that is started without the launcher finds the same root by the same layout (`ShenoraPaths`): the release's manifest in its folder
  and a launcher of its name beside it.

## A start that is not the launcher's (D106)

A taskbar pin made from the running window and a file association start `app/MyApp` itself. `LaunchTransfer.TryHandOver` is what both desktop
shells ask then, before they start anything: with a verified stage it starts the launcher with this launch's arguments, and this process ends.

```
app/MyApp a.txt → the single-instance gate  → an instance runs: it takes the launch, and the stage waits
                → LaunchTransfer          → no stage, or came from the launcher: the app starts
                → {root}/MyApp a.txt        → waits for app/ to be unused → applies → app/MyApp --app-root {root} a.txt
```

- **Where:** WinForms after the gate and before the process init; Chromium right behind its gate, so in `UseChromium` before CEF starts (D87), else in
  the runner. No hook has run and no window was made. The scope is let go with the hand-over, for what the launcher starts.
- **What the launch was:** the process's own arguments, not what the app gave its builder, without `--startup-screen` (that screen ends with this
  process). The process id and the working directory travel in `SHENORA_HANDOVER`, a variable since a launcher forwards every argument;
  `CreateBuilder` goes back to that directory and removes the variable. ⚠ On Windows a Chromium app never has the directory it was
  started in, update or none: CEF's own launcher goes to the app's folder first (measured). A pin and a file association pass whole paths.
- **In use** is judged twice. The app asks first: without the install's scope (no single instance, or one with a `Scope` of its own) any other process from
  `app/` counts; with it, only another PROGRAM does, once it has had 2 s to end, for one of the same is ending or waits for this one. Then the
  launcher, which for a handed-over launch asks nothing to close: it waits for the process that handed over (10 s), and for the others while they
  become fewer, 5 s at a time. One that stays keeps the stage waiting, and the app starts as it is.
- **One launcher applies at a time** (`ApplyTurn`: a mutex named by the install on Windows, a lock on its folder on Linux). Several files opened
  together are several processes, and each hands itself over; the first applies, the rest find nothing staged, and the single-instance gate
  brings their files together in one app. A launcher that waited and still finds the stage leaves it: the one before has just failed, and started the app.
- **A start during the overlay** holds a file of the app's, so the overlay is taken back. It hands itself over too, and the launcher overlays again once it is
  gone, three times at most. ⚠ That process may also find half an app and fail to start; nothing in it could prevent that.
- **No loop:** the launcher passes `--app-root`, and such a launch starts the app. So does one that found the variable, for a launcher that passes none.
- 🔴 **Only to a launcher that has the variable's name in its file.** One built before does close what runs, and several at once overlay each other. An update
  never replaces the launcher, so such an install takes its updates as before, when the launcher is started. An adopter's own launcher
  gets it by being built with this library: its `main.cpp` needs no change.
- **Costs** a second start of .NET, once per update, with nothing on screen but a launcher's own startup screen.

Tried by `LaunchTransferTests`, the launcher's conformance, and in both shells by `dev.mjs consumer new`: in use with a stage waiting, then three
files opened at once. **Not tried:** a real pin or file association, whether the new window comes to the front (the runs have a desktop of their own),
and a Linux app behind its startup screen (`<App>.App`, D103).

## Compression

`ZipExtraction` exists because extracting safely is the hard part — the extraction itself is one framework
call. **The danger is the entry NAME, not the bytes**: nothing stops an entry being `../../autoexec.bat`.
`ZipFile.ExtractToDirectory` has guarded this for years, but the hand-rolled loop anyone writing progress
reporting ends up with does not.

**Refusals and limits behave oppositely, and that is the design:**

| | Behaviour | Because |
|---|---|---|
| an escaping entry | **skipped**, named in `ExtractionResult.Refused` | one hostile entry usually still leaves an archive you want; a caller who disagrees treats a non-empty list as fatal in one line |
| `MaxTotalBytes` / `MaxEntries` | **throw** | the caller's assumption about the archive was wrong, and continuing writes an unknown amount to their disk |

The zip-bomb bound is on the TOTAL (default 1 GiB), not per entry — a bomb is many small entries, or one
that only looks small until inflated. Containment resolves the root ONCE and compares with a separator
appended, so `/data-evil` cannot pass as a child of `/data`, under `PathComparison`'s case rule.

## Resource packs

`ResourcePack` is the same discipline applied to a payload the kit refuses to vendor (D42): a named,
versioned set of files an app needs on disk — a native binary for the current ABI, a model, a font set.

- **`{Root}/{name}/{version}`**, so two versions coexist and switching is a path change rather than an
  in-place mutation of files something may still have open. Name and version are rejected, never
  sanitised, if they contain a separator.
- **A `.ready` marker written LAST**, the same rule as `ready.json`. `IsReady` is the only question a
  caller has, and absent / half-extracted / interrupted are all the same answer.
- **A partial directory is discarded and re-extracted, never resumed** — resuming trusts files written by
  a run that did not finish.
- **Refused entries are FATAL here**, unlike a general extraction: a pack is used as a unit, and a binary
  whose sibling library was refused is not a smaller pack but a broken one that fails later and elsewhere.
- **`PathOf` refuses indistinguishably** — not ready, absent, and escaping all return null, because
  callers build these paths from configuration and a distinguishable refusal is a probe for what exists on
  the device.
- **`PruneOthers` is separate from `StageAsync`** and never throws: the old version is usually still
  loaded when the new one is staged, so the safe moment to collect is the next start, which only the app
  knows it has reached.

## Closing and starting the app, on Linux

`SIGTERM`, up to 10 s, then `SIGKILL`, to each process whose executable is under the app's folder: the app runs its stop hooks on the first
([shells.md](shells.md), "Ended by something else"). A process that has ended and that its parent has not collected still answers
`kill(pid, 0)`, so its state is read from `/proc`: an app started by a script that then became the session's window manager, or in a
container with no init, otherwise held the update until it was called a failure.

Starting is `fork` and `exec`, and the launcher learns whether the `exec` worked through a pipe that closes with it. A start that failed is
exit code 4 with the reason, on stderr and in `launcher.log`. The .NET it looks for is where the app's own host looks: `DOTNET_ROOT`, the
location a distribution registers in `/etc/dotnet`, and the usual folders; that file was not tried on a distribution that has one.

**There is no launcher for macOS**: it finds itself and the app's processes through `/proc`. A `.app` bundle is also signed as a whole,
which an update applied file by file has not been tried against.

Run as a whole on Linux by `dev.mjs consumer --wsl`: an app of 0.25.0 under that release's launcher, updated, restarted, then
updated to a release whose programs are all new files.

## The launcher's startup screen (D94)

Opt-in: a launcher built with `shenora_launcher_startup_screen(<target> IMAGE <png> …)` (`launcher-src/cmake/`) shows
a screen from its first moments until the app's first window is on screen. Without the call it shows none and passes
nothing, and the stock prebuilt binary is built without it. The release workflow's launcher matrix builds two test
launchers with a screen and runs the conformance's screen cases on both platforms (under `xvfb-run` on Linux).

```cmake
shenora_launcher_startup_screen(my-launcher
  IMAGE "${CMAKE_SOURCE_DIR}/splash.png"   # fitted inside the box, aspect kept; give it at ~2× the box
  WIDTH 480 HEIGHT 300                     # DIPs
  BACKGROUND "#202020"                     # #RRGGBB or #AARRGGBB
  PROGRESS_BAR ON PROGRESS_COLOR "#3B82F6" # an indeterminate bar along the bottom
  CORNERS ROUNDED                          # or SQUARE
  MONITOR CURSOR                           # or PRIMARY
  TIMEOUT_SECONDS 20)                      # the longest it waits for the app
```

Only `IMAGE` is required; the values shown are the defaults, but for `PROGRESS_BAR`, which is off. The description
and the PNG are compiled into the executable, which stays one file; a changed PNG re-runs CMake by itself, and a bad
value fails at configure, naming the option. Values are not case-sensitive. The template becomes a GUI-subsystem
executable through the library's own target definition (`shenora_launcher_executable` in its `CMakeLists.txt`): an
adopter who declares the executable themselves sets `WIN32_EXECUTABLE` and `/ENTRY:mainCRTStartup` as it does, or a
double-click opens a console window.

The template's run with a screen: the screen first; the update apply on a worker thread while the screen keeps
moving; the runtime check; the app started with `--startup-screen <window id>` (an HWND, or an X11 window id) and
watched; then the launcher waits until the app closes the screen, the app exits (a second launch it handed to the
running instance), or the timeout. Both desktop shells close it at the app's first window (`IStartupScreen`,
`StartupScreenMode.FirstWindow`): the Chromium shell's splash card, else its main window; the WinForms shell's main
form, or the first idle of an app that starts hidden. An app with a loading step of its own before its first window
sets `Manual` and calls `Close()` itself. A PNG that does not decode is no screen, and `launcher.log` says why; the app
still starts. A shrinking image is filtered by area, each source pixel weighed by the share of it an output pixel
covers, so a fractional shrink (a 2× image at 150 %) mixes neighbours only in proportion. Each step of the bar repaints
only the bar's rows.

- **Windows:** a layered tool window that never takes activation, at the cursor's (or the primary) monitor's DPI,
  centred on its work area, with DWM's transitions off. The corners are drawn by the compositor's coverage, so they
  need no DWM corner support and are exact at any DPI. The PNG is decoded by WIC. As a GUI-subsystem executable the
  launcher opens no console; what a person must read goes to a message box, the rest to `launcher.log`.
  `--apply-and-exit`'s line goes to the terminal it was started from, or wherever it was redirected.
- **Linux:** libX11 (and libXrandr) loaded with `dlopen`, so a launcher with no display — a terminal, SSH — or no
  X11 runs and starts the app with no screen. A splash-type window with `WM_CLASS` `ShenoraStartupScreen`, which the
  app's close checks before it sends `WM_DELETE_WINDOW` through xcb. It never takes the keyboard (`WM_HINTS` input
  False), waits up to 500 ms for the window manager to map it before the launch goes on, and installs an X error
  handler, so a window destroyed from outside ends the screen and never the launch (Xlib's default handler exits the
  process — on the app's side too, which is why its close goes through xcb). With libX11 1.7 or later a lost
  connection (a window manager's force-close) ends the screen the same way, through `XSetIOErrorExitHandler`.
  Centred on the monitor's work area (`_NET_WORKAREA` for the current desktop, intersected with the monitor, since
  EWMH gives one rectangle across all of them); `PRIMARY` with no primary output takes the monitor at the origin, where
  Windows' primary always is. Rounded corners only under a compositor; DPI from `Xft.dpi`. The PNG is decoded by stb_image
  (`launcher-src/third_party/`, public domain / MIT). The X11 headers (`libx11-dev`, `libxrandr-dev`) are needed to
  build the screen, not to run it: without them the library builds as before, and a launcher given a screen warns at
  configure and shows none.
- **An app with no update launcher (Chromium shell, D103; Windows here, Linux and macOS in [shells.md](shells.md)):** `<ShenoraChromiumStartupScreen>` and the same options
  in the app's project (`…Width`, `…Height`, `…Background`, `…ProgressBar`, `…ProgressColor`, `…Corners`, `…Monitor`,
  `…TimeoutSeconds`: DIPs, `#RRGGBB`, `true`/`false`) have the build stamp the description and the PNG into `<App>.exe` as
  RCDATA (`SHENORA_STARTUP_SCREEN`, `SHENORA_STARTUP_IMAGE`), beside the icon and version it already gives CEF's launcher. The
  shim reads them at the top of the browser process, before it loads CEF, and draws the screen with this library's own window
  and pixel code on a thread of its own (the process's DPI awareness is the app's, the thread's is per-monitor), then hands the
  app `--startup-screen <HWND>`, so `IStartupScreen` closes it as it closes the launcher's. A command line that already
  carries the flag (this launcher started the app) gets no second screen; a CEF subprocess never draws one. A bad value fails the
  build naming its property, before CEF is fetched. `node devtools/dev.mjs chromium-startup-screen` builds the sample with a
  screen, watches its windows from outside, and checks that it is up before the app's window, has the box asked for, goes at the
  window, and is not drawn when the flag is passed. In three runs on a busy machine it was seen 0.8–2.1 s before the main window
  and went 40–190 ms after it showed. Not measured: a person's eye on its pixels beyond the launcher's frame
  conformance, which draws the same code; macOS and Linux draw none (the Linux helper is C with no window code).
- **Measured on Windows** (a launcher starting a Chromium app with a splash card, 4 runs, from the launcher process's
  creation): warm, the screen visible at ~70–80 ms (the launcher's `main` at ~25, `show()` ~50 with a 100×100 PNG),
  the app's card at ~390–550 ms, and the screen gone 5–7 ms after the card. A freshly copied executable's first run
  reached `main` only after ~320 ms, before any launcher code. A larger PNG costs its decode on the first frame: a
  1920×1200 one (2.8 MB) put the screen at ~220–280 ms warm.
- **Linux, under Xvfb and openbox**: the conformance cases (a window destroyed from outside and a killed connection
  among them), the kit's real close against the launcher's window, and the no-display path; not timed. The work area
  was checked once by hand, under `_NET_WORKAREA` values set with `xprop` and no window manager: the harness does not
  cover it.
- **Accepted:** a second launch shows the screen briefly, until the new process hands itself over and exits. On
  Linux with libX11 older than 1.7 a killed X connection still ends the launcher: Xlib exits after its I/O error
  handler, and only 1.7 lets that exit be replaced.

## What is deliberately absent

- **No launcher and no release for macOS**, where a `.app` bundle is signed as a whole; and stock launchers for x64 alone.
- **No downloader and no release host.** Baking one in ships a consumer's decision and drags an HTTP
  dependency into `Shenora`.
- **No archive format but ZIP.** `System.IO.Compression` is in the shared framework, so this adds no
  dependency and works on every shell; 7z and rar need a native library the kit will not vendor (D42).
- **No version parsing.** `UpdateManifest.Version` is the app's own string, and `GeneratedAt` is
  diagnostic only — never used to decide staleness.
- **No signature verification.** Integrity is per-file SHA-256 against a manifest; authenticating the
  manifest itself is the app's transport problem.
