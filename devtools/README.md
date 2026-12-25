# devtools/ — Shenora dev + test toolkit

One entry point: **`node devtools/dev.mjs <cmd>`** (family pattern — allow-listed once, no ad-hoc
shell). Project-specific paths/names live in **`project.config.mjs`** (the only file to edit to
reuse this toolkit on another repo). The library version is parsed there from
`src/Directory.Build.props` `<VersionPrefix>` — the one version source.

## Commands

🔴 **The solution is `Shenora.slnx`, not `Shenora.sln`, and it INCLUDES three samples** — the desktop one,
the MAUI head, and `Shenora.Sample.Logic` (the D20 portability guard, which never runs if it leaves the
solution). The Chromium sample is outside it, because its layout fetches CEF; `build` compiles it separately
with `-p:ShenoraChromiumLayout=false`. ⚠ Worth stating because `grep Shenora.sln` finds nothing and reads as
"the sample is outside the gate": a green `verify` DOES cover `samples/` (and type-checks
`Shenora.Sample.Web`), and `build` supplies the Android `JAVA_HOME` itself, so a
hand-run `dotnet build` failing on `XA5300` says nothing about the gate.

| cmd | what |
|---|---|
| `build [--strict]` | `dotnet build` the solution + `npm run build` in every npm package. **Reports MSBuild's own warning count** and lists the warnings by code — `TreatWarningsAsErrors` is set in `src/Directory.Build.props` and therefore covers the SHIPPED code alone, so `samples/` and `tests/` accumulated eight warnings unopposed, past an `N Warning(s)` line printed on every run. The oldest dated from 2026-08-18 and the newest arrived with the commit before this one, which is the span that makes the point: nothing was reading the number either way. **`--strict` makes a warning outside `src/` fail**, and `verify` passes it while `verify --release` does not: a sample warning ships nothing to a consumer, so it must stop a working tree and must never stop a publish (the same call `knowledge check` makes). ⚠ **It sees only what actually COMPILED this run** — MSBuild replays nothing for a project it finds up to date, so re-running without touching the file reports none. Found by sabotage: the first attempt failed correctly, the identical second one passed with the warning still in the source. It catches a warning as it is INTRODUCED; `-t:Rebuild` or a clean clone is the auditing form |
| `checks` | 🔴 **the fast inner loop — every hygiene gate `verify` runs, with no build and no tests: ~5 s against ~2 min.** `check-sensitive --tree` · `reserved-paths` · `knowledge check` + `footprint` · `doc-drift` · `doc-shape` · `wire-reference` · `decisions-index` · `doctor`. It exists because every one of those reads the WORKING TREE and none needs a compiler, yet the only way to run them was the whole gate — so checking a prose or doc edit, the most common change in this repo, cost a full build+test cycle, and the realistic response to that is to skip it until commit time. **The list is shared with `verify` in one array**, never copied, because a gate added to one caller and not the other leaves the one that silently covers less. ⚠ **It replaces nothing**: it cannot see a compile error, a failing test or a typecheck, and says so on every run |
| `test [dotnet\|npm\|clipboard] [--no-build]` | `dotnet test` + vitest (or one side). 🔴 **The gate HOLDS OUT `Category=RealClipboard`** and says so on every run — those tests drive the machine's ONE system clipboard, which the OS can refuse outright. 🔴 **Shut any Android emulator down first** — A/B'd 2026-08-21, PowerShell's own `Set-Clipboard` failed 0 of 45 with the emulator down and **59 of 60 with it up** (`.agents/knowledge/mobile-harness.md` has the mechanism). Not flakiness to be tolerated — a shared OS resource no gate can guarantee. `test clipboard` runs them deliberately; run it after touching `ClipboardService`. ⚠ **`--no-build` is opt-in and `verify` is what opts in**, because the build has just run there — back-to-back warm A/B 2026-09-04: **67.4 s → 45.1 s, the same 1,833 tests**, since `dotnet test <solution>` otherwise re-decides that nothing changed. (Inside a full `verify` the step moved less, 59.3 → 54.6 s: the preceding `build` leaves less for it to re-check, and this box's run-to-run spread is wide. The A/B is the trustworthy figure; the in-gate one is not a contradiction of it.) A bare `dev.mjs test` still builds: the failure mode of a stale `--no-build` is a green suite against the PREVIOUS assembly, which is worse than a slow gate |
| `verify [--release]` | **the "am I done?" gate**: build (`--strict`) · test · typechecks · every hygiene gate `checks` runs (`check-sensitive --tree` · `reserved-paths` · `knowledge check` + `footprint` (the always-loaded budget — reported, never fatal) · `doc-drift` · `doc-shape` · `wire-reference` · `decisions-index` · `doctor`), stop at first red. **`--release`** runs only what protects the ARTIFACT — it skips the two rule-base checks and `build --strict`, none of which ship anything or can harm a consumer (the rule-base ones blocked the 0.4.0 release twice while the packages were fine). `release.yml` uses it. **Every step is TIMED and the run ends with a slowest-first roll-up**, because "the gate is slow" could otherwise only be answered by re-timing it by hand. Warm on this box, 2026-09-04: **142.0 s → 111.1 s**. ⚠ **Treat any single figure as ±30 %, and the roll-up as a RANKING rather than a measurement** — the same `doc-drift` script timed 11.2 s in one run and 4.3 s in the next, which is exactly the reading that would have sent someone optimizing a script that was never slow. Where a number matters, A/B it back to back and say so |
| `pack [--check] [--inspect [folder \| file…]]` | doctor-fix, then nupkgs + both npm tarballs (`@shenora/react`, `@shenora/cli`) → `publish/packages/` (lockstep `-p:Version`, sha256 printed). 🔴 It also **opens each nupkg and asserts every file its own `build/` and `buildTransitive/` targets NAME is inside it** (`scripts/packed.mjs`) — the layer no project-reference check can see, because this repo resolves those folders from the source tree while a consumer resolves them from the package. `Shenora.iOS` shipped without two of its four Swift files that way. Of `Shenora.Chromium` it reads the native halves and bindings too: each there, a binary of its RID's machine, the file that was staged, and the binding of this very version. **A staged native half is judged by what it was built from** (`built-from.json`, `scripts/chromium-natives.mjs`), never by its age: one of another tree is built again where this OS can, and otherwise packed and listed at the end as not known to be this tree's, which stops nothing; one that is missing stops the pack before the first package. A release, whose jobs delivered theirs with that record, builds none, and refuses any that does not match, a package it would leave out and uncommitted sources; from a dev box with such sources the packages name their commit as `…-dirty`. **`--inspect` asks of packages already made, here or by the workflow, whether they are one release's, whole, and each part its commit's own** (`scripts/package-origin.mjs`): `publish/packages` unless a folder or files are named; it reads only, and exits 1 with the reasons. `docs/RELEASING.md` has what it finds and what it cannot. `--check` tries all of it on copies and made-up packages, in seconds, and packs nothing: run it after a change to any of `chromium-natives`, `launcher-natives`, `native-record`, `packed` and `package-origin` |
| `doctor [--fix]` | version drift (both npm `package.json`s, the README `## Status` headline, `docs/ARCHITECTURE.md`'s `## Current state`, `TASKS.md`'s status paragraph and any doc's Shenora `PackageReference` version, vs `VersionPrefix`) **and doc drift** — `--fix` only applies to the version half; every doc-drift finding is a sentence a human has to rewrite |
| `retired-audit [tag]` | 🔴 **run before cutting a release.** Which public types left the SHIPPED surface (baselines at `tag`, default `v0.10.0`) with no `retired-names.txt` entry — a break an adopter meets with no warning. Answers the question BEFORE `stale-scan`'s: not "is this name still described as current?" but "is this removal recorded AT ALL?" Neither gate can, since both read that file. Exits non-zero on findings; not in `verify`, which must not need tags |
| `scripts/wire-reference.mjs [--check]` | Regenerates `docs/reference/wire.md` from the source constants — the module names, route types, event types, error codes and capability names a PAGE types by hand, which no IDE surfaces because they are strings on the far side of a language boundary. `--check` is in `verify` and fails on drift, which is the only thing that makes a generated doc defensible under D57 |
| `namespace-moves <from-ref> [to-ref]` | a RELEASE step (`docs/RELEASING.md` 2c): old fully-qualified name → new one for every type that changed namespace, read from the API baselines; not in `verify`, which must not need tags |
| `decisions-index [--check]` | regenerates the opening list of `docs/DECISIONS.md` from its own entries; `verify` and `checks` run it with `--check` |
| `media-decode [--run]` · `media-mse [--run]` | not in `verify`: hand the segment tier's own output to a foreign decoder (`ffmpeg` on PATH, judged by a frame COUNT, since ffmpeg exits 0 on a file it read nothing from), or append it into a real browser MediaSource by running the desktop sample and reading the verdict its startup probe prints |
| `cite-scan [doc…]` | 🔴 **the only one of the three that needs no list.** Identifiers a doc cites in `code spans` that exist NOWHERE in the source — so it catches a rename whose step 2 was SKIPPED, which is the case both other tools are structurally blind to (they start from `retired-names.txt`, and a name that was never added to it can never match). Six defects on its first run, including a `DECISIONS` entry citing an enforcement test deleted two versions earlier and another citing a type that never shipped. **Never fails a build** — it reports every external API a doc legitimately names, so the triage is yours |
| `stale-scan [path]` | 🔴 **run this IN THE SAME COMMIT as any rename or removal.** Every `retired-names.txt` name stated anywhere, **without** `doc-drift`'s history suppression — the worklist that gate cannot produce, because it goes quiet within 6 lines of a history word and this repo's docs are amendment stacks by design. **Never fails a build**: it is noisy on purpose and the triage is yours (most hits are correct past tense). D66 skipped this step and `ADOPTION.md` told adopters to call a deleted API for three commits with every gate green |
| `self-rename-scan` | 🔴 **the artefact a sweep leaves in the ONE sentence whose subject it renamed** — "`X` depends on `X`", "`X` → `X`". Grammatical, passes every other gate, and nonsense exactly where a reader goes to learn what changed; `doc-drift` and `cite-scan` are both blind to it because both names exist and they are the same name. Reads `src/` comments as well as docs — an XML doc SHIPS in the nupkg, and `WinFormsUiDispatcher` told adopters that "Shenora.Windows and Shenora.Windows consume it across the package boundary" for eight days while this tool read `.md` only. **Never fails a build**; most hits are legitimate repetition, so the triage is yours |
| `name-scope` | 🔴 **the two naming defects every prose scanner is blind to, because every name involved EXISTS.** (1) A type whose name claims an AREA while serving one KIND — `SessionResult` and `SessionErrorCodes` sat in `InteractiveSession.cs` promising all seven session kinds and serving one, which is how the owner came to ask why the file did not match its classes; the check only fires where the area has SEVERAL competing kinds, since a one-kind area (`UpdateStage`, `ZipExtraction`) cannot mislead. (2) A **phantom filename** — `WinFormsHost.cs` named a class deleted before 0.10.0, the trace a rename leaves when the file is left behind. ⚠ Tests deliberately do NOT count as a second user: `SessionResult` was named by `InteractiveSessionTests.cs`, and counting it made an earlier draft unable to catch the defect it was written from. **Never fails a build** — a CLUSTER file named for its area (`ShellContracts.cs`, `FileDialogContracts.cs`) is correct and common here, so the phantom list is a triage list, not a defect list |
| `decision-audit [D<n>…]` | 🔴 **per-ENTRY truth check for `DECISIONS.md`, ranked worst-first.** `cite-scan`'s unit is a LINE; the unit a session TRUSTS — and the unit that gets rewritten — is an entry, so this attributes every failing claim to its `D<n>` and sorts by count. It adds the three claim kinds that file keeps getting wrong: a dead **package id**, a live **namespace called a package** (the class that switched a gate off — four names were kept out of `retired-names.txt` on a rationale D65 had already expired), and a **retired name stated as current**. It splits a live lie from correct past tense, which is what makes the list triageable at all. First run, 2026-08-14: **35 of 74 entries state something untrue as CURRENT**, 56 are over the shape cap, 22 are cited nowhere in source. ⚠ **TRUTH ONLY** — whether a decision is still REASONABLE is a judgement no script makes, and a clean row is not a verified decision. Never gates |
| `doc-shape [--check]` | **the shape rules made mechanical.** No dated **self-narration** in a tracked doc (the "this line said X until `<date>`" habit that made the docs grow monotonically *and* blinded `doc-drift`, whose 6-line history suppression an amendment stack keeps permanently on); a **D-entry line cap**; `TASKS.md` holds **no done-markers** (a `✅` is an entry that failed to leave — the prose rule was broken twice, at 502 and 570 lines); `PROJECT_NOTES.md` is **current state, not a session log**. `CHANGELOG.md`, `retired-names.txt` and `local/` are exempt as history by definition. Report-only by default; `verify` passes `--check`. The test it encodes: a fact about the SYSTEM stays, a fact about the DOCUMENTATION goes — git already has the second |
| — `doc-drift` (run by `doctor`/`verify`; `scripts/doc-drift.mjs --list` to inspect) | **the gate the prose never had.** Every code invariant here has a test and no doc claim had anything; a whole-codebase review found 8 of its ~13 findings in comments and docs. Precise checks, deliberately not a fuzzy symbol sweep (which would drown the signal and get switched off): (1) the dependency graph drawn in `README.md`, `docs/packages.md` and `ADOPTION.md` vs the actual `ProjectReference`s — both files documented a `WinForms → Ipc` edge that never existed; (2) names in `devtools/retired-names.txt` stated as CURRENT fact — **including retired PACKAGE IDS since 2026-08-05**, the category that had been missed and had already cost a shipped nupkg description and a wrong adopter instruction; (3) every `.md` pointer resolves, resolved from repo root AND the containing directory — the relative form (`archive/tasks.md`, how the router writes its own neighbours) was invisible until 2026-08-07; (4) every packable project is named in `README.md` AND `docs/ARCHITECTURE.md` — added after `Shenora.IO.Compression` shipped with no ARCHITECTURE entry while every gate stayed green; (5) the packable-project COUNT claimed in prose; (6) **no duplicate `docs/DECISIONS.md` entry number** — a D-number is a permanent address cited from shipped XML, and `D51` was written twice on consecutive days and survived four sessions before anything looked; (10) the agent rules agree in `README.md`, `llms.txt` and `context7.json` (D98); (11) every link resolves, absolute into this repository or relative, case-exact through git, with its `#anchor` by GitHub's slug rule; (12) a README a package ships reads right on its registry: no relative link (an in-page `#anchor` is allowed: GitHub follows it, nuget.org leaves it inert), and in the root README no raw HTML and no comment inside a code block, which nuget.org shows as text and strips. Amendment stacks are the norm here, so a retired name is fine in the PAST tense — add `doc-drift:history` to mark a preserved sketch or rename table. **Add a name to `retired-names.txt` the moment you delete or rename one.** ⚠ It cannot see a retired name that a rename REPLACED with the current one — read the diff after a sweep |
| `sample [--dev\|--no-build]` | run the sample desktop app. Builds the packaged frontend first (Production serves the EMBEDDED `wwwroot`, so skipping that ran a stale bundle); `--no-build` skips it for a C#-only relaunch. `--dev` = vite URL + CDP port → `.cdp-port`, no bundle build needed |
| `vite` | the sample web dev server (Phase 2+) |
| `shot [name]` | PrintWindow capture of the sample window → `screenshots/` (auto-pruned, see below) |
| `wgc [name]` | occlusion-immune capture (Windows Graphics Capture) — works when the window is hidden/occluded |
| `click <fx> <fy>` | background click at client-rect **fractions** (0–1) — drives the WebView2 UI without CDP |
| `rclick <fx> <fy>` | as `click`, right button |
| `move <fx> <fy>` | background mouse-move to a client-rect fraction (hover states) |
| `drag <fx1> <fy1> <fx2> <fy2>` | background press-move-release between two client-rect fractions |
| `input <args…>` | raw `win-input` passthrough (`list`, `click x y`, `rclick x y`, `move x y`, `drag x1 y1 x2 y2`, `icons`). `icons` is read-only: each top-level window's `WM_GETICON` and class icon, with size and DOMINANT colour, beside the exe's own icon — colour rather than pixels, since the shell may scale an icon |
| `responsiveness <fx> <fy> [--label n] [--duration\|--interval\|--timeout ms]` | click a control, then sample `SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG)` sub-100ms to measure whether the UI thread keeps pumping — the probe behind the one-way-IPC UI-thread claim (see below) |
| `android <devices\|connect\|deploy\|run\|log\|probes\|shot\|eval\|tap\|bench>` | the MAUI sample's device loop — see the section below. `eval "<js>"` reads page state as TEXT and `tap "<selector>"` clicks with a **TRUSTED** event (an injected `click()` grants no user activation, which is what made a correct autoplay refusal look like a shell defect for a day) |
| `mac <doctor\|setup\|push\|build\|run\|sim\|activity\|appex-check\|gui\|shot\|tap\|type\|swipe\|safari-eval\|mirror\|log\|devices\|device\|device-log\|provision\|profiles\|awake\|layout-check\|island-watch\|ssh>` | the same loop on iOS, driven over SSH on a Mac — see the section below |
| `knowledge <check\|footprint\|new <name> [--core]>` | two-tier rule-base doctor: index↔files consistency, always-loaded byte budget, scaffold a rule. `check` covers SKILLS the same way — a `.claude/skills/*/SKILL.md` missing from `skill-loader`'s table is never picked, and that was guarded only by a sentence asking the next session to remember |
| `clean [--all]` | drop `_*` scratch BUILD OUTPUT (bin/obj/node_modules/out/dist); `--all` also drops probe sources + `publish/` |
| `check-sensitive [--tree|--history]` | scan for dev paths / private names. `--tree` = checkout; `--history` = ONE-OFF audit of every blob, path and commit message |
| `reserved-paths` | 🔴 **a path Windows cannot check out** — a reserved DEVICE name (`nul`, `NUL.cs`, `com1`, `lpt3`) or a segment ending in a dot/space, in any tracked or stageable path. Created by ACCIDENT, never a decision: `> nul` in Git Bash writes a real FILE, because that spelling is cmd's null device and not the shell's, and `git add -A` then stages it. Committed, it breaks `git checkout` for every future clone on Windows — and deleting one is its own trap, since `Remove-Item -LiteralPath "\\?\…"` reports success while removing nothing and `Test-Path` answers false either way. Names only, never content — kept separate from `check-sensitive`, whose *"move the value to `local/`"* advice makes no sense for a filename. Sabotage-verified both ways, including that `console.ts`, `com.example/`, `nullable.cs` and `lpt10` stay QUIET |
| `cef-binding` | regenerate `src/Shenora.Chromium/Interop/Generated/` from `cef.json`: ClangSharp over CEF's C API headers, once per OS, at ONE Stable API version. Downloads the pinned CEF build once, SHA-1-checked against CEF's own index, into a gitignored cache it rebuilds itself when absent. Run it when the pin moves; the output is committed. It accepts exactly one kind of diagnostic (the POSIX `visibility` attribute, once per export) and fails on any other. It then checks every struct of each OS's binding against clang's own layout for that target (from ClangSharp's generated tests), all three on this machine, each compiled alone under `devtools/_build/cef-layout/`; and writes the Windows sizes into the test suite (`CefStructLayout.g.cs`), so `verify` keeps checking the variant that ships |
| `cef-native [--rid win-arm64] [--status]` | build the Chromium shell's native shim from `src/Shenora.Chromium/native/`: the DLL that CEF's `bootstrap.exe`, renamed to the app, loads under the app's name. It is what makes Chromium's sandbox exist on Windows, since CEF 150 ships no `cef_sandbox.lib`. Builds against the same verified CEF cache as `cef-binding` and the .NET SDK's static `nethost`, into gitignored output. `win-x64` by default; `win-arm64` cross-compiles and needs Visual Studio's ARM64 build tools, and the build checks the DLL's PE machine. Beside what it stages it records what that was built from, and `--status` lists every staged native against this tree, building nothing. ⚠ `pack` and `consumer` act on that; a sample here, which references the project, takes the staged one as it is, and its targets do not see that it is old (a startup screen stamped for a shim older than the feature is never drawn, with no error): run it again after a change there. `--out <folder>` stages under that folder and leaves the package's own as it is. `--rid osx-x64`/`osx-arm64`, run ON A MAC, builds the macOS helper every CEF subprocess runs instead, with clang and no CEF headers, and checks its Mach-O CPU type; `--rid linux-x64`/`linux-arm64`, run ON LINUX, builds the Linux helper the same way (`CC` names the compiler, which the release sets to zig for an old glibc), and the Linux starter beside it (D103: the kit's startup screen for an app with no update launcher, C++ over the launcher's X11 code, built with the C++ compiler of CC's family and statically linked; it needs the X11 headers, `libx11-dev` and `libxrandr-dev`, or `SHENORA_X11_INCLUDE` naming a folder that holds `X11/Xlib.h`) |
| `chromium-codecs [--standard \| --dist <folder> \| --source <feed>] [dotnet build args]` | the Chromium sample, on the engine package an app would reference (`Shenora.Chromium.Codecs.win-x64`, D99, restored from nuget.org), plays an H.264 + AAC clip and an HEVC clip, asked of a real page (`samples/Shenora.Sample.Chromium/CodecProbe.cs`, clips in its `probe-media/`, a VP9 clip as the control that shows a failure is the codec's and not the probe's). Builds the sample with its layout, runs it, and fails unless the probe's last line is `CODEC: RESULT PASS`. `--standard` runs it on CEF's own build, which fails by design (it is how the probe is seen red); `--dist <folder>` packs a built CEF distribution into a scratch feed and restores the package from there, as a build is tried before it is published; `--source <feed>` restores from a folder or URL as well; `--later <folder>` lays the sample out on CEF's standard engine and merges that engine's `Release\` and `Resources\` into `engine\` before it starts, as an installer would (it passes where the shim picks `engine\`). Not in `verify`: it opens a window for a few seconds. HEVC is decoded by the machine's own decoder, so a failure on it alone can be the machine's |
| `chromium-startup-screen [dotnet build args]` | the Chromium sample built with `ShenoraChromiumStartupScreen` (D103: the shim draws a startup screen from resources stamped into the launcher exe), started twice and watched from outside (`scripts/watch-windows.ps1`, read-only): the screen is a window of the app, up before the app's own first window, the box the build asked for, gone shortly after the window shows (the app closing it, not the timeout), and not drawn when `--startup-screen` is already on the command line, as the update launcher passes it. Prints how long before the window it was first seen, an upper bound since the watcher polls. Not in `verify`: it opens a window for a few seconds. Windows only |
| `chromium-zoom [--posted] [dotnet build args]` | the Chromium sample's zoom probe (`ZoomProbe`: a page and a frame of another origin that report what they hear and the zoom they are at) on a real Windows start, twice, zoom guarded and then allowed (the control: the same input must change the zoom), driven by `scripts/zoom-windows.ps1`. By default the input is REAL (`SendInput`: Ctrl and the wheel over the page and the frame, Ctrl with plus, minus and 0), the desktop's and not the window's, so the window must take the foreground and keep it for about 30 s a run: run it from a terminal you are looking at and leave the input alone (the script checks before every input and sends nothing more once the window is not the foreground one). `--posted` posts only the wheel to the render widget as `WM_MOUSEWHEEL`: no foreground, no cursor, and it reaches only the frame (measured). The Linux counterpart is `linux-tests --filter FullyQualifiedName~LinuxZoomTests`. Not in `verify`: it opens a window |
| `desktop-lifecycle [webview2\|chromium] [--no-build] [--exe <path>] [--limit <s>] [--wsl] [--on-desktop] [--check] [-- <app args>]` | both desktop samples' lifecycle probes on the real engines, one list of steps for the two (`samples/Shenora.Sample.Logic/LifecycleSteps.cs`; each sample's `LifecycleProbe` adds its shell's half): a stream stopped, started again, reloaded and killed at different points of its browser's start and of the last one's end, the page's own renderer dying, a pooled browser dying as it renders (what the app does about a death is timed from the engine's word that the renderer is gone, and how long the engine took is printed beside it), the stop panel, the window closed over a starting and a running stream and a slow request, and the same profiles again in a new process. Fails when a step does, when the app does not end by itself, when its own part of the end takes over 5 s (CEF's shutdown is timed, not judged), or when a process of its data folder is left. Two halves of a shell run at once, each on a new throwaway data folder, removed after a pass and kept after a failure. It opens the samples' windows but takes no input (DevTools clicks, a posted F5, `location.reload()`), so it runs as well on a desktop nobody looks at. The Chromium sample runs with Chromium's occlusion tracking off (one window over the other hid the page, which then took no click) and with input taken before a page's first frame (the probe's first click of a run was dropped in 11 of 37 starts on Linux). `MISS` is a step that found the start it is about already over: no failure where the shell's other run met it. `--exe` runs a build made elsewhere with the probe in it (the WebView2 sample's unless `chromium` is named): an older sample, or one with a line taken out to see it fail. `--limit` is the seconds a run may take (100; `again` 40 % of it); one that is ended there says at which step it was and which processes it had. About a minute and a half for both, after the build; not in `verify`, for the windows.<br>**Linux and macOS** run the Chromium sample; WebView2 is Windows'. A process is the run's by its data folder in the command line or by the app's process group (`scripts/app-run.mjs`: Chromium's `--type=broker` names no folder), and a driver that is interrupted ends its apps. On Linux it runs on a private Xvfb with no window manager (`scripts/linux-display.sh`, as `linux-tests`: Xvfb, or `SHENORA_LINUX_SYSROOT`), or with `--on-desktop` on the terminal's own display; it needs the helper staged (`cef-native --rid linux-x64`). `--wsl` does that from Windows, about a minute: the page is built here, the app and its data folders go to `~/.cache/shenora/desktop-lifecycle` in WSL (Chromium cannot map its cache's index on a drive WSL mounts; about 400 MB that stay), the logs to `_build/desktop-lifecycle/wsl`, and `SHENORA_LINUX_NODE` names WSL's node where its PATH has none. On a Mac it opens the windows on the desktop, from Terminal or through `mac gui`: **written and never run there**, so run `--check` first. `--check` runs the driver on a stand-in that leaves processes, hangs, dies or is not there, with no engine and no window (15 s, any of the three) |
| `consumer [webview2\|chromium] [--wsl]` | an app outside the solution takes the next release, on Windows and on Linux (`--wsl`, from Windows). Packs `Shenora`, `Shenora.Chromium`, `Shenora.Windows` and `@shenora/react` from the working tree under a test version, into `devtools/_build/consumer`, and moves `tests/Shenora.Consumer`, one React app on two shells (WinForms with WebView2, and `UseChromium`) written for the last release, to them; both shells unless one is named. Each: untouched on the new packages, the compiler must say the breaks the CHANGELOG has and no other; migrated by `upgrade.mjs`, which must have a step for every `### Breaking` entry since, it must build. **Then it is upgraded where it is installed:** the published `Shenora.Launcher` starts the released app, which stages the new one with `UpdateStage` and restarts through the launcher, and the new one restarts itself; three processes over one data folder, each reporting the facts its release promises and what the page kept, with none left and the install the release file for file. **And it is ended by others** (`Driven.cs`, to its own windows and processes alone): closed as it starts, by the end of the Windows session, launched again, and on WebView2 with its browser process gone; its stop hooks must run and nothing be left; and on Chromium, where its own start throws, it must end with a failure. **On Linux** the launcher is built from the last release's published sources with the app's name in it, as an adopter builds one; the app is told to end by `SIGTERM`; and it takes a second release, whose programs are all new files with no permission to run. The Chromium app is laid out by the package's own `build/`: it must run in Chromium's sandbox, and once more as `dotnet publish` gives it to a user, self-contained, in folders and behind a startup screen. Its native half is chosen by `pack`'s own rule, the staged one where that is this tree's and otherwise one built for the run (`cef-native`, which needs Visual Studio's C++ tools), and its packages are read by `pack`'s own checks. For the other OSes the app is compiled, which must take that OS's binding out of the package, and the package's targets must find all six RIDs' natives; nothing of it runs. Each shell's sample is compiled on the same packages, as that release had it and as it is now. ⚠ Not `pack`: it writes no version, touches neither `publish/` nor the machine's NuGet cache, and stands in for the macOS and Linux natives this machine has not built (it says which, and which staged ones are not known to be this tree's), so its packages are good on this OS alone. About a minute for one shell with the caches warm, two for both, more on a machine that other builds share, and about 2 GB in `devtools/_build/consumer` until the next run; it opens the app's windows for a few seconds each, so not in `verify`. CEF comes from the machine's cache, so its download is not tried where that is warm. On Linux it runs the Chromium app alone, on a private Xvfb display, with what `linux-tests` needs and a C++ compiler; under `--wsl` it takes `SHENORA_LINUX_NODE`, `SHENORA_LINUX_SYSROOT`, `SHENORA_X11_INCLUDE`, `CC` and `CXX` along and works in `~/.cache/shenora/consumer`, since a mounted drive keeps no permissions. It has never run on macOS |
| `consumer new [--no-phone] [--wsl] [--packages <folder>]` | an app outside the solution **started from nothing**: takes every file and command out of `docs/guides/new-app.md`, writes the files into `devtools/_build/new` and follows the commands on packages of the working tree, packed as `consumer` packs them (`consumer-packages.mjs`), with `Shenora.Android`, `Shenora.iOS` and `@shenora/cli` besides. A command of the guide's that it does not run is a failure. Each desktop shell must build with no warning, list a note typed in its window, refuse an empty one, and end with nothing left when closed; what types and looks is added to a copy (`eyes`). **Then each is released by the guide's command** (`ShenoraRelease`, from a `Shenora.Launcher` packed with a launcher of this tree, which needs CMake and MSVC on Windows and a C++ compiler on Linux), installed as that leaves it and started by its launcher: it must fetch a second release from a web server here, only the files that differ, use none of them where they arrive damaged, be that release at the next start, and have the same data folder when it is started without the launcher. **Then it is damaged:** a file gone and one overwritten must be back at the next start but one, and without its logic it must be mended by its release, unpacked again. **A second install is only ever started without it**, as from a pin or by opening files: in use with a release waiting, it must stay open and be given what is opened next; closed, three files opened at once must start the next release, applied once by the launcher, with all three. The CLI, installed from its tarball, puts the page into the phone's app and builds the `.apk`, whose page, version stamp and two processors are read back; the iOS app's code compiles, with the package's build targets in it. ⚠ Nothing runs on a phone, and an iOS bundle needs a Mac. Two to three minutes with the phones, which need the `maui-android` and `ios` workloads, the Android SDK and a JDK. It opens each desktop shell's window nine times for a few seconds. `--wsl` takes the Chromium app on Linux, with the variables `consumer --wsl` takes. **`--packages` packs nothing and uses the packages of a folder**, a candidate's or the release workflow's `packages` artifact, with the guide beside them where there is one: the kit then comes from that folder alone, whatever version of it nuget.org or this machine has |
| `candidate [--no-phone] [--pack-only]` | **all eight packages of the working tree, kept**, for an app that has nothing else of this repository: `devtools/_candidate/<version>/` with `packages/`, the guide at that version, a `nuget.config`, `logs/` and a `README.md` that says how an app takes them, their hashes and which OS they are not good for. Packed as `consumer` packs, for every native this OS builds and with the ones staged for others; then `consumer new --packages` runs on what was kept, unless `--pack-only`. Half a minute to pack, on Windows. Not `pack` and no release: the version is `X.Y.Z-candidate.<time>`, and `pack --inspect` refuses it |
| `install-hooks` | point `core.hooksPath` at `devtools/hooks` — ONCE per clone |
| `nuget-retire [--apply] [--api-key <key>] [--only <id>]` | unlist EVERY version of a package id renamed away (D37). Dry-run by default; **REFUSES until the replacement is published**, so it cannot open a window where neither old nor new is findable. Key via `--api-key` or `NUGET_API_KEY`, scoped **Unlist** and revoked afterwards; it is redacted from all output. Prints the deprecation text, which is web-UI only. ⚠ **Built, and deliberately UNUSED until 1.0 (D49)** — pre-1.0 ids are retired in one pass once the package set stops moving, not batch by batch |
| `changelog [--fix] [--version <v>] [--date <d>]` | ⚠ **the RELEASE pipeline's command, not yours.** It stamps `## Unreleased` with the version being published — `--version` exists precisely because that version has not been written back into `VersionPrefix` yet. `CLAUDE.md`'s hard rule says the workflow owns that heading, so running this by hand does the exact thing the rule forbids. Listed here because a command that must never be typed still has to be findable — it was missing from this table until the 2026-08-05 review |
| `launcher` | build the native launcher (`src/Shenora.Launcher`, CMake) and run the conformance harness against the resulting BINARY — prints its size first, because D50 recorded that as a band nobody had measured. Finds VS's bundled CMake when none is on PATH. **Not in `verify`**: this repo has no C++ toolchain and deliberately does not require one (design doc §5). This command IS the local gate; the release workflow builds both targets and blocks on their conformance (D5 — verification is local, the release is the gate). ⚠ The harness stages with the real C# implementation (`update-probe --stage-only`), never a local fixture — a protocol written twice, once per language, is one that drifts. ⚠⚠ **On Windows this proves ONE platform** — both platform `.cpp` files compile, but only the branch your compiler takes is checked, so a POSIX-only break passes green (it did — `platform_posix.cpp` was missing two includes MSVC supplies transitively, and the first release found it). Use `--posix` |
| `launcher --stage <binary> <rid> [folder]` | copy a launcher just built from this tree to where `Shenora.Launcher` packs it from (or under `folder`), with `built-from.json`, the record of its sources that `pack` compares. For `release.yml`'s launcher jobs, after their conformance run; it builds and tests nothing, and takes your word that the binary is this tree's |
| `launcher --posix` | cross-build the launcher's POSIX half with gcc in a `gcc:13` container, then run the binary to prove it links and starts. Needs Docker; nothing else does, which is why it is opt-in and not in `verify`. It drives the **real `CMakeLists.txt`** rather than its own g++ line — a check carrying a private copy of the build flags drifts away from the thing it checks. No conformance here: the harness drives the binary through the C# `update-probe` and the container has no .NET, so cross-compilation checks the code and conformance stays the release's job. ⚠ First run pulls the image; each run then spends ~20s installing CMake (`gcc:13` ships without it and `--rm` discards it) |
| `linux-tests [dotnet test args]` | `tests/Shenora.Tests.Linux`, the Chromium shell's Linux code (compiled only as `CefOs=Linux`, so the Windows suite cannot reference it), run on a private Xvfb display against a scripted X client: the clipboard's `SAVE_TARGETS` handover to a scripted clipboard manager, the web panel on real CEF (the script builds the Chromium sample, which needs the kit's Linux helper staged, and runs it under openbox, reading the screen from outside), and on the same sample the publish into folders (D96), the zoom guard driven by real input through xdotool (`LinuxZoomTests`), the startup screen's starter (D103: it also needs the starter staged, `cef-native` builds both), and an app told to end by a signal, behind its starter too (`LinuxEndRequestsTests`); without CEF, the staged update's permissions (`LinuxUpdateTests`). The sample's three builds are made at once, and kept in `~/.cache/shenora/linux-tests` where the repository is on a drive WSL mounts. Each run keeps its own app root on the machine's disk, since Chromium's cache cannot map its index file on a drive WSL mounts. On Windows it runs in WSL (`devtools/scripts/linux-tests.sh`), which needs dotnet, Xvfb and openbox; with no root to install them, `SHENORA_LINUX_SYSROOT` names a folder of the unpacked packages (`scripts/linux-display.sh`, which makes the display, lends Xvfb its xkbcomp in a user namespace, in which the tests run as the caller, since Chromium will not start as root). **Not in `verify`**, which only compiles it: running needs Linux |
| `update-probe [dir] [--install <dir>] [--keep]` | drive `Shenora.Engine.Update`'s staged updater over a **real** tree — manifest → stage → `CommitAsync` → `ApplyAsync` — and report the numbers (files, would-be intrusions, written, removed). With no `dir` it publishes the desktop sample and probes that; give it any directory to probe an adopter's own release. **Deliberately NOT in `verify`** (it publishes, which is slow, and `verify` has no reason to build a release-shaped tree every run). ⚠ Its first run found a real defect the fixture suite could not: `CommitAsync` published its marker without checking for `staged/manifest.json`, so a manually-staged tree verified clean and then failed at APPLY time — in the launcher, after the app had exited |
| `android-jdk` | print the JDK path `android` resolves (JAVA_HOME, else Android Studio's bundled `jbr`), or exit non-zero naming the fix. ONE owner for the probe, the same reason the kit has one owner for UI marshalling |

Releases are cut by the manual **Release** GitHub workflow — see `docs/RELEASING.md`.

## Machine prerequisites (since `Shenora.Android` joined the solution)

The .NET SDK is a **.NET 10** one, whatever newer the machine has (`global.json`, D108), and the workloads below are
that SDK's: install them from inside the repository. `Shenora.Android` targets `net10.0-android`, so **building this
repo at all** needs two things beyond it. That cost was accepted deliberately (owner, 2026-08-02): a package no gate
compiles is the objection this repo raises against any ungated artifact.

| Need | How to get it | If it is missing |
|---|---|---|
| `maui-android` workload | `dotnet workload install maui-android` | `dev.mjs build` names it and stops BEFORE the build (see below) |
| `maui-ios` workload | `dotnet workload install maui-ios` | same. Needed on WINDOWS too — a `net10.0-ios` library compiles against reference assemblies and wants no Xcode; only an iOS *app* needs a Mac |

⚠ **A missing workload is checked FIRST, because the raw failure does not say it is a machine problem.**
Without it `dotnet build` stops on `NETSDK1147` repeated per target, and `verify` then reads as FAILED on
a working tree — a red gate saying nothing about the code, which is the one thing a gate must not do. The
platforms come from the csproj files so a new TFM cannot go unchecked; `net10.0-windows` is excluded
because it needs no workload.
| A JDK 17+ | **Android Studio already ships one** in its `jbr` folder | `dev.mjs build` probes for it and sets `JAVA_HOME` for the child process; with none it stops and says so, rather than letting MSBuild emit a bare `error XA5300` pointing at an install page on a machine that already has a JDK |

The Android SDK resolves from its default location; set `ANDROID_HOME` only if yours is elsewhere.
The probe order is `JAVA_HOME` → Android Studio's `jbr`/`jre` under Program Files or LOCALAPPDATA —
every candidate derived from an environment variable, never a literal path, so nothing
machine-specific reaches a tracked file.

### Running the MAUI sample on a device — `dev.mjs android`

| Command | What |
|---|---|
| `android devices` | list attached devices (starts the adb server) |
| `android connect <host:port>` | attach an emulator's adb bridge — **its own manager reports the port**; no vendor default is hardcoded here |
| `android deploy` / `android run` | build + install the sample APK; `run` also launches it |
| `android log [-n N] [--all]` | the app's log. Default is the sample's one tag so a run reads as a story; `--all` for the platform's side too; `-n` for a snapshot instead of following |
| `android shot [name]` | screenshot → `devtools/_android/` (gitignored) |

`--device <id>` picks a target when several are attached; with exactly one it is inferred, and with
several it REFUSES rather than guessing — installing to whichever adb listed first is a mistake you
only notice by looking at the wrong screen.

Four traps, each paid for on the first run and now handled by the commands above:

- **The ABI must match.** `androidRuntimeIdentifier` (`project.config.mjs`) is `android-x64` because
  emulators are x86_64; a default build can produce arm64 only and the install fails
  `INSTALL_FAILED_NO_MATCHING_ABIS`, which reads like a packaging fault rather than the wrong
  architecture. Change it for an arm64 phone.
- **A screenshot must not be piped.** `adb exec-out screencap -p > file.png` is CORRUPTED by shell
  redirection on Windows (BOM + re-encoding) and produces a PNG nothing can open. `shot` captures on
  the device and pulls the bytes.
- **`logcat -t N` does not compose with a filterspec.** `-t` prints the last N lines of the RAW
  buffer and the filter is applied afterwards, so `-t 60 -s SHENORA:V` reliably prints nothing once
  60 lines of platform chatter have gone by. `log -n` tails after filtering instead.
- **The page must load MAUI's bridge script** (`_framework/hybridwebview.js` on .NET 10). Without it
  `window.HybridWebView` does not exist, the page renders fine, and the host just sits reporting
  "waiting for the page handshake".

### Running it on iOS — `dev.mjs mac`

iOS cannot be built on this machine at all: it needs Xcode, and Xcode needs macOS. So the loop is
driven over SSH on a Mac. **Ported from the public sibling Sonora's `mac.mjs`**, keeping its
post-mortems — only the build step differs (that project builds an Xcode project; this one runs
`dotnet build -f net10.0-ios`).

| Command | What |
|---|---|
| `mac doctor` | is the Mac reachable, and does it have Xcode, an SDK of `global.json`'s major, the `ios` workload and the configured simulator? Reports every gap, not just the first |
| `mac setup` | one-time: a bare repo + working clone on the Mac, and a local `mac` git remote |
| `mac push` | push the branch and reset the Mac's clone to it |
| `mac build` / `mac run [--no-push]` | build for the simulator; `run` also boots it, installs and launches. `--no-push` builds what `mac put` left in the Mac's clone, with no commit |
| `mac shot [name]` | screenshot the simulator → `devtools/_mac/` (gitignored) |
| `mac tap <x> <y>` / `mac type <text>` | input, in the NATIVE pixels of that screenshot (see the trap below) |
| `mac swipe <x1> <y1> <x2> <y2>` | drag/scroll, same coordinate space. Needs `cliclick` on the Mac and REFUSES without it rather than half-scrolling |
| `mac safari-eval <js…>` | run JavaScript in the page and print the VALUE. The difference between reading state and guessing at it |
| `mac mirror [port]` | live view of the simulator on the LAN (default **7674**); click to tap, scroll to swipe |
| `mac log [-n N] [--all]` | the sample's own lines from the simulator's unified log; `--all` for the whole process |
| `mac devices` | iPhones connected to the Mac. Refuses to guess when several are — the same rule `android` learned expensively |
| `mac device [--device <name\|id>] [--no-push]` | build, **SIGN**, install and launch on a real iPhone. The peer of `dev.mjs android` |
| `mac device-log [-n N]` | the app's log lines from the device |
| `mac provision [<bundle-id>…]` | mint provisioning profiles using an Xcode project **the kit owns** (`devtools/ios-provision/`). Defaults to the sample's app + its Live Activity extension |
| `mac profiles` | what profiles this Mac has and when they expire — **checks BOTH locations** (see the trap below) |
| `mac awake [on\|off]` | stop the Mac sleeping while it is a build machine |
| `mac layout-check` | 🔴 **a TEST, not a device loop** — compiles the SHIPPED Live Activity decoder (`ShenoraLayoutWire.swift`) with a bare `swiftc` and requires it to decode `tests/Shenora.Tests/Api/Goldens/live-activity.json` into the tree `LiveActivityGoldenTests` describes, then to survive a re-encode. **No simulator, no device, no SDK, ~5 s.** It is the other half of a Windows test; ⚠ **CI has no macOS runner**, so this half gates only when someone runs it |
| `mac put <local> [remote]` | copy ONE file into the Mac's clone without a commit — the iOS probe loop `mobile-shells.md` documents, which every session had been hand-rolling with a raw `scp`. `push` refuses a dirty tree *and* force-resets the clone, so using it to test an edit means committing the edit first; that tax was a habit, not a rule. ⚠ It says so: the Mac's tree then matches no commit |
| `mac island-watch [--count N] [--interval S] [--label X] [--replay <dir>]` | 🔴 **does the Dynamic Island REPAINT — mechanically.** Samples the pill, crops it to a fixed rect that excludes the clock and the battery (both change on their own), and counts DISTINCT frames: >1 repainted, 1 frozen. Every previous answer to this question ended in a human squinting at a screenshot, which is how an unproven claim got promoted to a measured fact. ⚠ FROZEN is the weaker verdict — a mis-aimed crop and an ended activity both look like it — so the tool says what to check. `--replay` runs the verdict over saved frames, so it is exercisable without a Mac |
| `mac ssh <cmd>` | escape hatch |

### Reaching a real device — what the kit owns now, and the two traps

**`.NET cannot mint a provisioning profile.** It only CONSUMES them, so a device build fails with *"Could
not find any available provisioning profiles"* until something else has created one — and the only thing
that does is `xcodebuild -allowProvisioningUpdates`, which needs *an* Xcode project. That is why
`devtools/ios-provision/` exists: a minimal, generic, kit-owned stub whose only product is the profile.
⚠ Borrowing a consumer's Capacitor/Xcode project was tried and rejected — slow, drags that app's SPM
checkouts in, and makes the kit depend on the consumer having Capacitor.

- 🔴 **Xcode 16 MOVED where profiles live**, and checking the old path is how a machine that has profiles
  reports having none. Classic: `~/Library/MobileDevice/Provisioning Profiles/`. Current:
  `~/Library/Developer/Xcode/UserData/Provisioning Profiles/`. Measured on Xcode 26.3, where minting wrote
  all three profiles to the NEW path and never created the old directory at all. `mac profiles` reads both.
- 🔴 **`xcodebuild` exits 0 without necessarily having produced the profile you asked for** — it will
  happily succeed against one it already had. So `mac provision` verifies by reading the profiles OFF DISK
  and matching their `application-identifier`, never by trusting the exit code. That check is what caught
  the path change above; a version trusting exit status would have reported success and left the device
  build failing for a reason nothing pointed at.
- ⚠ **Signing must run in the GUI login session** (`guiRun`), because `codesign` cannot use a login-keychain
  key over ssh (`errSecInternalComponent`). INSTALL and LAUNCH need no keychain, so those go over plain ssh
  via `xcrun devicectl` — getting that split backwards is what makes people reach for a GUI on the Mac.
- ⚠ **Two things can never be automated**, and both belong in any recipe that ships: a free/personal-team
  profile **expires after 7 days**, and a first install needs the certificate trusted ON THE PHONE
  (Settings → General → VPN & Device Management → the account → Trust).

**The Mac's address, user and key live in `local/mac.json`** — gitignored, because the harness is
tracked and this repo is public. `mac doctor` prints the file to create if it is missing.

Carried-over traps worth not re-earning:

- **It REFUSES to push a dirty tree.** The Mac builds HEAD, so an uncommitted fix is not in the build
  and "the fix did not work" is the wrong conclusion. On the sibling this was a warning, it scrolled
  past twice in one session, and cost two rounds of reasoning about code the Mac had never seen.
  `--allow-dirty` to override knowingly.
- **The simulator RID follows the MAC's architecture** (`iossimulator-x64` on Intel, `-arm64` on
  Apple Silicon) — asked over ssh, never assumed. This is the iOS twin of the ABI trap above: the
  build succeeds and the INSTALL is what fails, so the error names the wrong step.
- **`-o pipefail` when piping the build through `tail`.** Without it the pipeline reports tail's
  status, which is always 0, so a failed build sails through and the next step tries to install a
  binary that was never produced.
- **Tap coordinates need two conversions.** A screenshot is device PIXELS, the window is desktop
  POINTS, and the Simulator scales the device to fit. The harness reads the window geometry and the
  screenshot size together and derives the mapping, so nothing about the device model is hardcoded.
  Needs Accessibility permission on the Mac or every click silently does nothing.
- **Signing does not work over ssh.** An ssh login is a different AUDIT SESSION, so a login-keychain
  key fails with `errSecInternalComponent`. Only DEVICE builds need it; simulator builds sign ad-hoc.
  The sibling hands signing to Terminal.app via `osascript`; port that when a real iPhone is wanted.

And four more, all earned on the first real iOS run rather than inherited:

- **`mac log` filters BEFORE it tails, and that is not a nicety.** A MAUI process is ~99% WebKit
  lifecycle chatter (a `runJavaScriptInFrame` pair per notification tick), so a process-wide
  predicate plus `tail -n` shows a screen of noise and NONE of the app's lines — indistinguishable
  from a broken log sink. This is the same trap as `logcat -t N` above, rebuilt in the other harness
  despite being written down. The app reaches the unified log through `libSystem.Native`
  (Console → stdout), so the tag is on the MESSAGE, not a subsystem.
- **An Xcode older than the workload needs TWO flags** (`skipXcodeVersionCheck` in `local/mac.json`
  sets both): `ValidateXcodeVersion=false` clears the up-front equality gate, and
  `MtouchLink=SdkOnly` clears MT0180 from the ILLink Setup step, which separately wants the iOS SDK
  headers Xcode ships. `PublishTrimmed=false` is rejected outright and `MtouchLink=None` still fails
  MT0180 — don't retry either. **Simulator debug only**; matching the Xcode/workload pair is the real fix.
- **The client npm package must be built ON the Mac.** `dist/` is a gitignored build artifact, so
  pushing the branch does not carry it and the sample silently falls back to its hand-written inline
  transport — a quietly weaker proof than the Android run. `mac build` now builds it first.
- **Write the page for the superset of shells, not the one you tested.** The sample's markup was
  unchanged from Android and still put its heading under the status bar and the Dynamic Island,
  because an emulator has no insets to violate. `env(safe-area-inset-*)` + `viewport-fit=cover`.

### The drive loop, harvested from the sibling 2026-08-03 (`swipe` · `safari-eval` · `mirror`)

The first port took the build half and left the DRIVE half behind, which is what made the DM1 media
work slow: every question about page state had to be answered by screenshotting and reading pixels.

- **`mac safari-eval` is the one that changes how a session works.** A screenshot cannot report a
  number, a header or an array, and a `<video>` element can only ever say "no supported source"
  however it actually failed. Running a `fetch` in the page and reading the bytes back is what turned
  DM1 from three equally plausible hypotheses into one measurement (D44).
  ⚠ **It needs `ios-webkit-debug-proxy` on the Mac and that install is not yet done here** — see the
  command's own error text, which carries the exact diagnosis for this machine.
- **`mac tap` takes NATIVE screenshot pixels, not the size a tool DISPLAYED the PNG at.** A preview
  may downscale and label its own size; multiply back first or every tap misses. Hit live during DM1.
- **`tap` now says which mechanism landed it.** cliclick or the System Events fallback — the fallback
  can register as focus-only on some web controls, so a silent downgrade is a tap that "succeeded"
  and did nothing.
- ⚠ **A capability probe must run in the SAME SHELL as the command it gates.** `ssh()` uses
  `bash -lc` (login → Homebrew on PATH); the worker used a plain `bash -s` and answered "cliclick is
  not installed" for a Mac that has it, seconds after a direct check found it. `tap` read that answer
  and quietly took the weaker path. The worker is `bash -l -s` now. **The sibling still has this.**
- **The mirror defaults to 7674, NOT the sibling's 7672.** Both repos live on this machine and both
  mirrors point at the SAME simulator, so a collision answers `/frame` with a valid screenshot and a
  smoke test passes against the other repo's server. Observed on the first run; the port is now
  distinct and `EADDRINUSE` says all of this instead of throwing a raw stack.
- **The persistent ssh worker is why these are usable.** A fresh connection costs ~1.8 s against a
  ~322 ms screenshot, and `ControlMaster` multiplexing does not exist on the Windows ssh client — so
  one `bash -l -s` is held open and fed commands to a sentinel.

**Its public surface is gated differently, and more weakly.** `tests/Shenora.Tests` is
`net10.0-windows` and cannot reference an Android assembly, so `MetadataSurfaceTests` reads the built
DLL's IL metadata instead (`Api/MetadataBaselines/`). That catches an add, a removal or a rename, and
**cannot** catch a signature-only change the five full baselines would. Keep the package thin.

## Screenshots are auto-pruned

`shot`/`wgc` keep the newest `shotRetention` captures (24, in `project.config.mjs`) and delete the
rest BEFORE capturing, so the new file is never the one evicted. Every deletion is printed — a
cleanup that removes work silently is worse than one that never runs. Override once with
`--keep N`, or raise the config value while mid-investigation.

Why: captures are gitignored, transient, and cost a keystroke, so the folder only grows — 53 files /
7.5 MB by v0.1.0, and no doc referred to any of them. Evidence in this repo is recorded as NUMBERS
and prose (commit messages), never as a PNG.

## Scratch folders (`devtools/_*`)

Gitignored probes — the P6 consumers, the adoption adapters, the P7 profile proofs. They are
RE-RUNNABLE, so `clean` removes only their regenerable
build output and leaves the sources; `--all` is the opt-in destructive reading. (Verified: after a
`clean` that reclaimed ~60 MB, the profile probe still rebuilt from source and passed.)

## Desktop verification loop (no CDP needed)

Once the sample app exists (Phase 2), the desktop UI is driven natively: **`win-input`** posts
background mouse messages to the WebView2 render surface (fractions of the client rect — no cursor
move, no focus steal, works even occluded), and **`wgc`** / **`shot`** capture the result. Both
target the process from `project.config.mjs` (`processName`, passed via the `DEVTOOL_PROC` env
var — no project name is baked into the C# tools).
⚠ **A CEF window (the Chromium shell) captures as its bare background** — measured on Windows: the
page read over the DevTools protocol was fully rendered at the moment `wgc-shot` returned the window
blank. A blank capture of a Chromium window says nothing about the page; read it over the DevTools
protocol instead (`Page.captureScreenshot`, development with `DevToolsPort`). Typical loop:

```
node devtools/dev.mjs build
node devtools/dev.mjs sample
node devtools/dev.mjs input list           # find the window + its client size
node devtools/dev.mjs click 0.21 0.30      # click a control by fraction
node devtools/dev.mjs shot after-click     # capture → gitignored devtools/screenshots/after-click.png
```

(Two lines, not `&&` — the primary shell here is PowerShell 5.1, which has no `&&`.)

## The UI-thread responsiveness probe

`responsiveness` re-proves the claim the one-way IPC design rests on
(`docs/DECISIONS.md` D23): work left in a route's synchronous segment
stalls the UI thread; work handed off (`ctx.Run`) and streamed back does not. It clicks a control
via `win-input`, then samples `SendMessageTimeout(hwnd, WM_NULL, …, SMTO_ABORTIFHUNG, timeoutMs)` —
which returns only once the target thread's message loop actually PUMPS, so a failed call means the
thread is genuinely busy, not just slow. Sampling is sub-100ms by default (both the interval and each
sample's own timeout), because ~1s sampling cannot resolve a multi-second freeze (a real v0.1.0
mistake).

**It refuses to print numbers unless the click actually landed AND the operation actually started** —
four guards, in order, any of which aborts with a nonzero exit and NO sample stats:

1. A live process with a real main window is found (retries briefly — a GUI app can take a moment to
   create its window). Fixes the v0.1.0 mistake where the app never launched, the click never
   arrived, and the probe still reported "0 stalls" as if that were a pass.
2. One baseline `WM_NULL` sample succeeds BEFORE the click (the thread pumps at all) — catches a
   process that exists but is already stuck for an unrelated reason.
3. `win-input`'s own "click ok on hwnd=0x.." confirmation is present in its captured output.
4. **The window TITLE (`GetWindowText`) shows a marker substring (`--title-contains`, default
   `"SLOW running"`) within a short grace period after the click.** Guard 3 alone is NOT sufficient:
   `win-input` reports "click ok" for any coordinate that resolves to *some* leaf window under the
   point, and for a WebView2 host that leaf is the render surface, which spans the whole client area
   — so stale fraction coordinates, a moved button, or a disabled control would all still "land" a
   click and produce a clean `unresponsive=0` result that measured nothing real. `SampleModule` sets
   the title BEFORE either shape's slow work begins (see `RunningTitleMarker`'s doc comment there),
   deliberately, because in `block` mode the UI thread freezes for the rest of the route and a title
   set only during the freeze would not be observable in time — a window's title, unlike responses to
   most messages, is cached by Windows and readable cross-process even while the owning thread is
   hung (the same reason Task Manager / Alt-Tab still show a hung app's real title). A companion check
   (guard 1b) also refuses if the marker is ALREADY present *before* the click, so a stale "running"
   title left over from a prior, unfinished run cannot be mistaken for fresh evidence.

**Residual limit, named rather than hidden:** guard 4 proves *some* operation matching the title
marker started at roughly the right time — for a busier app with several concurrently-running,
same-marker operations it would not by itself say WHICH one. This sample has exactly one SLOW route
behind both buttons, so the ambiguity does not arise here; a consumer reusing this probe against a
busier app should give each operation kind its own marker. Guard 4 also requires the app under test
to cooperate with the title convention — unlike guards 1-3, it is not fully app-agnostic.

```
node devtools/dev.mjs sample --dev &            # or a second terminal — leave it running
node devtools/dev.mjs input list                # find the SLOW buttons' fractions once
node devtools/dev.mjs responsiveness 0.30 0.85 --label block  --duration 4000
node devtools/dev.mjs responsiveness 0.62 0.85 --label stream --duration 4000
```

Prints `RESULT label=<name> samples=<n> unresponsive=<n> longestStallMs=<n>` — record the numbers in
`local/PROJECT_NOTES.md`, never only in a screenshot (this repo's evidence is numbers and prose). A
wrong-coordinates run instead prints `REFUSING to report - ... the operation never appeared to start`
and exits nonzero, rather than a vacuous clean zero.

## Ground rules (keep the loop prompt-free)

- Drive everything through `dev.mjs` — don't invent ad-hoc shell for these steps.
- Don't prefix commands with `cd` (a compound `cd …` trips the sandbox permission prompt).
- Inspect code with the Read/Grep/Glob tools, not `cat`/`grep` in Bash.
- Throwaway/probe files go under `devtools/` and are prefixed `_` (gitignored); clean them up.
- Captures land in `devtools/screenshots/` (gitignored).

## Layout

- `dev.mjs` — the dispatcher (reads `project.config.mjs`).
- `project.config.mjs` — names, paths, ports + the `VersionPrefix` bridge. **Edit this to re-target.**
- `scripts/` — the standalone tools: `check-sensitive.mjs` (public-repo leak guard; private
  patterns load from gitignored `local/sensitive-patterns.txt`), `knowledge.mjs` (rule-base
  doctor), `shot-window.ps1` (PrintWindow + PW_RENDERFULLCONTENT capture). `git-scope.mjs` is the
  odd one out — not a tool but the shared answer to "would a CLONE have this path?", asked of git so
  the four prose scanners stop maintaining four lists of directory names.
- `hooks/pre-commit`, `hooks/commit-msg` — the tracked git hooks (installed via `install-hooks`).
- `win-input/` · `wgc-shot/` · `ui-responsiveness/` — native C# desktop-verification tools
  (background input, WGC capture, the `SendMessageTimeout` stall probe), built on demand into their
  gitignored `bin/`; retargeted via `project.config.mjs`, not their source.
- `_*` / `screenshots/` / `.cdp-port` — gitignored scratch.

Windows gotchas (PS5 UTF-8/BOM, Node `fs.cpSync` crash, WebView2 CDP arg clobber) live in
`.agents/knowledge/windows-dev-gotchas.md`.
