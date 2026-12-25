# docs/ — the index

**Two audiences, and the split is the point.** Using the library is a different job from maintaining it.
A migration story ordered end to end serves the maintainer and leaves someone who wants ONE capability
with no way in — hence the guides, and `ADOPTION.md` for the whole adoption.

## Using Shenora

| You want | Read |
|---|---|
| To start a NEW app | **[getting-started.md](getting-started.md)** — packages, a window (on macOS or Linux, the Chromium shell: 2b), a typed IPC round trip, onto a device |
| One capability, on its own | **[guides/](guides/)** — [a new app, file by file](guides/new-app.md) · [missions](guides/missions.md) · [file updates](guides/file-updates.md) · [media](guides/media.md) · [mobile](guides/mobile.md) · [sessions](guides/sessions.md) |
| To move an EXISTING desktop app across | **[ADOPTION.md](ADOPTION.md)** — staged, so your app ships at every step |
| To run a page on Chromium instead of WebView2 | [ADOPTION.md](ADOPTION.md)'s *Stage 2 on Chromium* (`ChromiumView` in a WinForms app), [getting-started.md](getting-started.md)'s 2b (the `UseChromium` shell, on every OS; `samples/Shenora.Sample.Chromium` is the whole app) and [packages.md](packages.md)'s `Shenora.Chromium` section |
| The package table | [the root README](../README.md#packages) |
| How the package set is shaped, and per-package basics | **[packages.md](packages.md)** |
| The strings your PAGE types — routes, events, error codes, capabilities | **[reference/wire.md](reference/wire.md)** — generated from the source constants |
| The device loop (`shenora ios deploy`, `android deploy`) | [`@shenora/cli`'s README](../src/Shenora.Cli/README.md) |
| Why any of it is the way it is | [DECISIONS.md](DECISIONS.md) — numbered, cited from shipped XML docs |

🔴 **A guide says HOW; `DECISIONS.md` says WHY, and a guide LINKS it rather than restating it.** That is
the rule D57 exists to keep — five design docs were retired precisely because a third copy of the
reasoning goes stale while nobody notices, and a per-feature guide is the ideal place for that to happen
again.

---

## Maintaining Shenora

The router: match your task below, read that doc (and the matched rules — scan
`.agents/INDEX.md`'s *Applies when* column). When a doc is added or a system changes,
update the relevant entry HERE — this file is the durable index.

**`DECISIONS.md` is the permanent home for a WHY**: code cites a `D<n>`, never a dated doc's `§`, so no doc
becomes impossible to retire. A pre-implementation plan earns its keep until the thing is built, and then
competes with `ARCHITECTURE.md` for "what is true now" and loses (D57); plans live outside `docs/`.

## Read this when…

| Task | Read |
|---|---|
| Getting oriented / new session | This file, then `docs/ARCHITECTURE.md` + `local/PROJECT_NOTES.md` (private status) |
| Understanding what Shenora is and why | `CLAUDE.md`'s opening (the identity + the thesis that decides what is worth building) + `docs/DECISIONS.md` **D53**–**D56** |
| Package layering / where a contract belongs / mobile-shareable logic | `docs/DECISIONS.md` D19+D20 (one Windows shell layer, portable contracts in Core) + `docs/ARCHITECTURE.md` for the as-built graph |
| Sending IPC without awaiting / long-running work / correlating streamed results | `docs/DECISIONS.md` D23 (why the event pipe is the default, not request/response) |
| Changing the module contract / tracking a long operation / hosting on a non-WinForms base | `docs/DECISIONS.md` **D23** + **D66** (`IModuleContext`, request tracking, `NotificationPump`; D66 merged the old operations cluster into `IpcRequest`) + `.agents/knowledge/ipc-contracts.md` |
| "Why is it done this way?" | `docs/DECISIONS.md` (numbered rationale — don't relitigate; correct a wrong entry in place) |
| **About to CHANGE a subsystem — how does it work as built?** | **`docs/design/<feature>.md`** (D77) — the stages, the seams, what each promises. Maintainer-facing, written FROM the code. ⚠ It states the design and LINKS a `D<n>` for anything that needs defending; the moment it argues instead of describes it becomes the stale third copy D57 deleted five of. Today: [cli-remote](design/cli-remote.md) · [ipc](design/ipc.md) · [media](design/media.md) · [missions-and-files](design/missions-and-files.md) · [mobile-shells](design/mobile-shells.md) · [shells](design/shells.md) · [update](design/update.md) |
| What did a DEVICE actually do — a codec table, a range pattern, a background window? | [`docs/design/mobile-shells.md`](design/mobile-shells.md) — every figure cost a device run. ⚠ True of the device and DATE in its heading, never a promise the platform makes |
| Picking the next piece of work | `TASKS.md` (root — OPEN only, in the owner's work order) |
| **About to propose something the kit deliberately does NOT do** | `docs/DECISIONS.md` → "Anti-goals" (not in `TASKS.md`, where a list of what is NOT being built reads as a backlog) |
| Looking for maintenance work, or filing a RECURRING pass | `.agents/knowledge/standing-habits.md` — habits to re-run, never backlog entries, because an entry that can never be deleted stops the length tracking the work |
| Why a FINISHED decision was made that way | `docs/DECISIONS.md` — and if it is not there, `git log`. There is no closed-backlog file |
| What shipped already / verifying history | `CHANGELOG.md`, then `git log` |
| Reviewing the codebase (full/whole-tree review) | `docs/REVIEW-GUIDE.md` (orientation: invariants by area, risk hotspots, settled decisions, coverage map) |
| Extracting code from a sibling app | `.agents/knowledge/extraction-sources.md` (tracked, de-identified) + `local/EXTRACTION-MAP.md` (private, named) |
| Keeping the library generic | `.agents/knowledge/generic-library.md` |
| When did this break? | `git log -S "<distinctive token>" -- <path>` — there is no fix log; commit messages carry root causes |
| Adopting Shenora into an existing desktop app | `docs/ADOPTION.md` (stage order, what replaces what, what stays the app's own) |
| Changing a DESKTOP shell — the WinForms shell and WebView2 hosting, or the Chromium shell: the run sequence, the window, the splash, native services | [`docs/design/shells.md`](design/shells.md) — the order the runner depends on, the STA rule, the DPI rule, and what is deliberately absent. INVARIANTS: `.agents/knowledge/winforms-shell.md` + `.agents/knowledge/webview2-hosting.md`. WHY: `docs/DECISIONS.md` **D19**+**D20** (the layer and its direction) + **D37** (one shell package per platform) + **D81**–**D97** (the Chromium engine and its shell) + **D99** (the codecs engine package) |
| Running the same app logic on MOBILE (a MAUI shell) | `docs/guides/mobile.md` (what transfers, what does not, and the traps already paid for) + `docs/DECISIONS.md` **D32**–**D34** (a second shell is a PEER; absent vs differently-satisfied capabilities; why its API baseline is weaker) + **D36** (the host advertises capabilities in the handshake, so ONE web bundle serves both shells) + **D39** (why the auxiliary-session stack does NOT port, even though both shells host a webview) |
| Replacing a hand-rolled file-operation planner, job queue or resource gate | `docs/DECISIONS.md` **D27**–**D31** (the one-scheduler-two-key-kinds claim) + **D57** (why a policy is safe to expose: it chooses among LEGAL moves) + `docs/guides/missions.md` (adopter-facing mapping) |
| Serializing filesystem MUTATIONS, atomic replace, crash-atomicity, cross-process file locks | `docs/DECISIONS.md` **D30**+**D31** (why the file queue is separate from scheduling; why locking is two mechanisms) + **D48**+**D55**+**D65** (the layering, and why it is the `Shenora.Engine.Files` namespace inside `Shenora` rather than a package) + `docs/guides/file-updates.md` |
| Multi-step missions, or where the pending queue lives | `docs/DECISIONS.md` **D28**+**D29** (a chain is ONE queue entry; the queue's store, and the pluggable async queue that was rejected) |
| Shipping app updates: a staged/two-phase updater, an update manifest, or a native launcher | [`docs/design/update.md`](design/update.md) — the staging pipeline, the on-disk contract, the four things a commit verifies, and the path rule the manifest must pass. WHY: `docs/DECISIONS.md` **D50** (the launcher is a library + a template; the topology that deletes a bug class) + **D57** (why two phases at all, and the two-sibling evidence) + **D56** (this is PRODUCT, not devtools) |
| Probing, planning or **playing a file the webview cannot decode** | `docs/DECISIONS.md` **D52** (what the translation layer IS and the scope test it gives) + **D51** (why no engine byte ever ships) + **D53** (why it lives in `Shenora` and not its own package), then `docs/guides/media.md` for the adopter-facing HOW and `docs/ARCHITECTURE.md`'s `src/` tree for where each pipeline stage lives |
| **The SHELL draws the picture** — a native layer under a hole the page leaves (`useMediaSurface`, `useMediaTransport`, `IMediaSurface`) | **D80**, then `docs/guides/media.md`'s "The shell draws the picture" for the adopter recipe — including the page-side STAGE, whose second half (your own content out of the way, not just a transparent background) is what an app that gets this wrong is missing. Measured layer-by-layer in `docs/design/media.md` |
| Cutting or consuming a release | `docs/RELEASING.md` |
| Touching an invariant / gotcha | `.agents/INDEX.md` — read the matched rule |
| Dev loop commands | `devtools/README.md` |
| Anything FINISHED — closed tasks, shipped phases, past fixes | **`git log`.** There is no archive tier (D9): finished work is deleted, not filed. A doc nobody reads and that grows fastest is an archive wearing another name |

## Where things live (fast map)

- `src/` — the packable projects, ONE shell per platform since 0.5.0 (D37). ⚠ **The authoritative set is
  the table at the top of `DECISIONS.md` and nowhere else** — a second copy of it here is how a folded
  feature tier goes on being listed. Alongside them: `Shenora.Mobile/` as the SOURCE (no csproj) compiled into both mobile packages,
  `Shenora.React/` and `Shenora.Cli/` (the two npm packages), and `Directory.Build.props` (the ONLY
  version source).
- `engines/` — `Shenora.Chromium.Codecs.win-x64`, CEF's bytes with H.264, AAC and HEVC (D99). Outside `src/` on
  purpose: its version is CEF's, not the lockstep, and `dev.mjs pack` and the release workflow never touch it.
- `tests/Shenora.Tests` — the single test project (folders mirror src).
- `samples/` — five: `Sample.Logic` (portable `net10.0`, the D20 tripwire), `Sample.Desktop`,
  `Sample.Chromium` (the Chromium shell on its own, outside the solution: its layout fetches CEF), `Sample.Web`
  (both desktop pages) and `Sample.Maui`. `Sample.Desktop` and `Sample.Maui` double as the e2e subject on
  Windows, Android and iOS.
- `devtools/` — one-entry dev loop (`node devtools/dev.mjs <cmd>`); config in `project.config.mjs`.
- `local/` — gitignored private context (real paths, sibling names, session notes).
- `.github/workflows/release.yml` — the manual release pipeline; `cef-codecs.yml` builds the codecs engine (D99).

## Doc inventory

| Doc | Holds | Nature |
|---|---|---|
| `DECISIONS.md` | Numbered load-bearing choices + why | Living; a wrong entry is corrected in place |
| `ARCHITECTURE.md` | The as-built map: projects, subsystem kinds, dependency rules. **Not the public surface** — that is the API baselines and the XML docs | Keep in sync with reality |
| `getting-started.md` | The GREENFIELD path: packages, a window, a typed IPC round trip, onto a device. Every snippet is lifted from a sample the gate compiles | Keep in sync with the samples |
| `reference/wire.md` | GENERATED from the source constants (`dev.mjs verify` fails when it drifts): the module names, route types, event types, error codes and capability names a PAGE types by hand | Never edit — regenerate |
| `reference/namespace-moves.md` | GENERATED (`dev.mjs namespace-moves`): the 0.11.0 namespace moves, type by type, for an app upgrading across them; the rename tools read it | Never edit — regenerate |
| `guides/` | One page per capability, and `new-app.md`, a whole app whose files `dev.mjs consumer new` takes out of the page and builds; moved VERBATIM out of `ADOPTION.md` (they said "not a stage" while living inside a staged migration). Says HOW; links `DECISIONS.md` for WHY | Keep in sync with the public surface |
| `ADOPTION.md` | The staged adoption guide for an existing app: order, primitive-by-primitive mapping, migration traps, and the permanent "stays yours" list | Keep in sync with the public surface |
| `RELEASING.md` | How releases are cut and consumed pre-release | Keep in sync with reality |
| `REVIEW-GUIDE.md` | Orientation for a whole-codebase review: invariants by area, risk hotspots, settled decisions, coverage map | Keep in sync with reality |
| `../CHANGELOG.md` | Per-version release log (Breaking/Added/Changed/Fixed) | Append per release |
| `../TASKS.md` | OPEN backlog only — a done entry is DELETED, not checked off in place | Living |
| `../README.md` | The landing page (D98): the pitch, a quickstart, the package table, the status and the agent rules. **Ships inside every nupkg**, so every link in it is absolute; its `## Status` version headline is tool-synced (`dev.mjs pack`/`doctor --fix`) — never hand-edit that line. A new capability gains at most a row here; its documentation goes in a guide or `packages.md` | Keep in sync with reality |
| `packages.md` | How the package set is shaped, and enough of each package to get it working | Keep in sync with the public surface |
| `../llms.txt`, `../context7.json` | For coding agents (D98): an index of the adopter docs, and the Context7 index's configuration. Both carry the README's agent-rules block, held equal by `doc-drift` | Keep in sync with the README |
| `assets/` | The package icon and the repository's social-preview card, each a PNG rendered from the SVG beside it, and the README's logo, an SVG used as is (`shenora-logo.svg`: the icon's drawing at 36 px) | Re-render after editing an SVG; copy an edit of the icon's drawing into the logo |
| `../src/Shenora.React/README.md` | The npm package's own README (shipped to npmjs via `files`) | Keep in sync with the client API |
