---
name: probe-diagnostics
applies_when: "writing or debugging a sample probe, or a probe reports FAIL"
enforces: "a probe reading system-wide state survives other processes' failures; a diagnostic naming a bare exception reads as evidence and is worse than none"
---

# Probes and diagnostics — a probe is CODE, and a bad one accuses the kit

The sample's probes (`samples/Shenora.Sample.*`) are how behavioural claims get proven, so a defect in a
probe reads as a defect in the framework. Both rules below were earned by probes that reported a HEALTHY
subsystem as broken, and each cost a day.

## The rules

- 🔴 **A probe that reads OTHER PROCESSES' state must survive them — their failure is not your result.**
  The Windows playback probe walked every app's SMTC session and aborted on the first that threw
  (`0x80070015 ERROR_NOT_READY` — another app's session mid-transition), so the kit's own session was
  never reached and `WindowsPlaybackSession` was reported as never publishing. It had been publishing
  correctly the whole time: title, artist, album, `status=Playing`, ff/rw buttons, timeline. **Guard each
  iteration separately and keep going**; the enumeration is shared-machine state, not yours. Fixed
  2026-08-08 → `PLAYBACK SESSION: PASS`. Applies to any sweep over system-wide enumerations (media
  sessions, windows, devices, processes).

- 🔴 **A diagnostic that names an exception and nothing about it is WORSE than none — it reads as
  evidence.** The same failure was undiagnosable for a day because the output was `COMException: ` with an
  empty message: WinRT COMExceptions routinely carry none, so the probe printed a confident-looking line
  that contained zero information. **Print the HRESULT and the failing STEP** — doing so named the cause on
  the very first run afterwards. Before trusting a diagnostic, ask what it prints when the thing it watches
  is FINE, and what it prints when the failure is one it did not anticipate.

## Gotchas / traps

- ⚠ **"The probe says FAIL" is a hypothesis about the probe as much as about the kit.** Both incidents
  ended with the kit innocent — as did the renderer-crash hunt in `work-loop.md`, where the harness
  was the author. When a probe fails, the cheapest first move is to make it print MORE about its own
  execution, not to start eliminating suspects in the code under test.
- ⚠ A probe asserting an absence proves nothing until it has been seen to FAIL. See D63 in
  `docs/DECISIONS.md`: absent is indistinguishable from working, so a probe must supply a fake and assert
  it was USED.
- 🔴 **A QUERY THAT COULD NOT BE PERFORMED MUST NEVER BE INDISTINGUISHABLE FROM A NEGATIVE RESULT**, and a
  diagnostic that conflates them sends every reader to the wrong half of the system. The two need opposite
  responses: "this device genuinely cannot" is the file's problem, "nothing was ever asked" is the
  composition's. So say WHICH — the media pipeline names whether a dropped stream had a codec seam supplied
  at all (D70), and `WhoHolds` returning empty means "cannot tell" rather than "nobody" (D32). ⚠ The tell
  that you have this bug: a report that is correct, actionable-looking, and points at code that is fine.
- 🔴 **Asking for a crash is not a crash: time the app from the ENGINE's word that the renderer is gone.** `Page.crash` is
  refused while a navigation is under way ("Page has pending navigations, not killing"), and a browser is listed before its
  renderer runs, which then dies only once it has started (up to 6 s with three Chromium apps starting at once; about 1 s on
  an idle WebView2). The lifecycle probe dropped the answer and timed from the asking, which is most likely why two runs on a
  busy machine read as an app that lost the signal: a renderer held for 9 s gives the same line, and the app reported every
  death that was measured. `LifecycleSteps.EndRendererAsync` waits for the engine.
- ⚠ **A probe's click can come before the page's first frame, and Chromium drops it** without a word: the page is ready, visible and
  hit-tests right, and the app never hears of it (11 of 37 starts of the Chromium sample on Linux; 0 of 37 with
  `--allow-pre-commit-input`). Nobody can aim at a page that is not drawn, so it is the probe's to fix: pass that switch, or wait
  for a frame. The tell is a first step that times out with no request in the log, and every later one passing.
- ⚠ **Two runs named by the millisecond can be one folder.** Two apps started together shared a data folder that way, and one died of
  a SIGTRAP that read as a renderer-crash defect. Name a run by its process id or its mode as well.
- ⚠ **A Windows Chromium app that cannot find .NET puts a MODAL error dialog on the owner's screen and
  waits** (the kit's shim, for a GUI app). A probe that started one with a `DOTNET_ROOT` naming no runtime
  saw only a port that never answered, and no exit: the tell is a child with no log line and no exit code.
  Set `DOTNET_ROOT` only where it is right, a Mac's per-user install.
