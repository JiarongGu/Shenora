# RELEASING.md — cutting and consuming releases

> ## ⚠ Never edit the version by hand — this cost 0.2.0 outright
>
> **A session must never change `<VersionPrefix>`, and never stamp the CHANGELOG's `## Unreleased`
> heading.** Both belong to the workflow (step 1 below), and editing either breaks it:
>
> - An empty `version` input means *bump from whatever `VersionPrefix` currently says*. On
>   2026-08-01 a session hand-bumped `0.1.2 → 0.2.0`; the next run bumped from there and published
>   **0.3.0**. Version 0.2.0 went from unreleased to skipped without anyone choosing to skip it, and
>   the registries read 0.1.2 → 0.3.0. On a post-1.0 repo the same slip lands on a MAJOR.
> - That same session hand-stamped the changelog heading to `## 0.2.0`, leaving the workflow no
>   `## Unreleased` to stamp — so **0.3.0 shipped with its section titled "0.2.0"**, the exact failure
>   stamping was automated to prevent.
>
> **Why nothing caught it:** `doctor` proved the version was *consistent* across props/npm/README/
> LICENSE, and a hand-bump keeps all four consistent. Consistency was never the property at risk —
> **authorship** was.
>
> **Now enforced, two layers:** `doctor` fails when `<VersionPrefix>` differs from the newest `v*`
> tag (between releases they must be equal, because the workflow bumps as part of releasing), and
> `devtools/scripts/check-version-bump.mjs` blocks the edit at pre-commit. If you genuinely are
> repairing a botched release, say so explicitly: `SHENORA_RELEASE=1 git commit …`.
>
> Want a specific number? Pass an explicit `version` input to the workflow. Never pre-set the file.

## The release pipeline (manual only)

Releases are cut from the GitHub **Actions** tab → **Release** workflow → *Run workflow*
(`.github/workflows/release.yml`). There is deliberately no tag-push or PR trigger (docs/DECISIONS.md D5).

Inputs: `version` (explicit, e.g. `0.2.0`; empty = bump) · `bump` (`none|patch|minor|major`,
default `patch`) · `create_tag` (default true) · `draft` (default true) · `prerelease` ·
`dry_run` (default false).

> ⚠ **`draft: true` is NOT a dry run.** It only makes the GitHub Release a draft — both registry
> pushes happen before that step, and both are effectively permanent (nuget.org never deletes a
> version, only unlists it; npm allows an unpublish briefly and only for a brand-new package).
> **Rehearse with `dry_run: true`:** it runs the gate, the pack and the OIDC login, then publishes
> nothing and touches no git. The OIDC login is the part worth rehearsing — that step exchanges the
> workflow's token against the trusted-publishing policy and fails loudly if the policy does not
> match this repo and workflow file, which is exactly what a first release gets wrong.

Steps, in order — the irreversible publishes happen BEFORE the bump commit, so a failed release
burns no version:

1. Resolve the new version; rewrite `<VersionPrefix>` in `src/Directory.Build.props`, **stamp the
   CHANGELOG's `## Unreleased` heading** (`dev.mjs changelog --fix --version X.Y.Z`), and **sync the
   derived files from VersionPrefix** (`dev.mjs doctor --fix` — rewrites both npm package.json versions,
   the README `## Status` headline, `docs/ARCHITECTURE.md`'s `## Current state` line, `TASKS.md`'s status
   paragraph and the Shenora `PackageReference` versions shown in tracked docs) — all in the working tree only. Stamping is automated because
   it was the one release edit left to a human, and the sibling library shipped a version whose
   section was still titled "Unreleased" because of it. The derived-file sync has to happen HERE (not
   in Pack) because `verify`'s `doctor` is deliberately non-fixing — a bump would otherwise create
   drift that Verify caught and blocked (P5.5 H5 combined with the release path is what earned this,
   in v0.1.1). The step then asks *git* whether any of those files (`derivedVersionFiles` in `devtools/project.config.mjs`) actually changed, rather than
   comparing version strings: the edits move independently, so a string compare would skip the commit
   when only one moved — and would produce an empty commit on a re-run that moved none.

   ⚠ **The stamp step now FAILS the release when `## Unreleased` is missing or has no entries**
   (2026-08-04, earned by v0.6.0). It used to warn and carry on, which is precisely how that release
   published **0.5.1's code**: the work had been committed locally and never pushed, so the workflow
   released the remote's tree, bumped correctly, found nothing to stamp, and shipped a version with no
   changelog entry at all. *The empty section was the signal, and it was there and unused.* If this
   stops your release, **first check that the commits you mean to ship are actually on the remote** —
   the empty changelog is far more often a symptom of that than of forgotten prose. There is no
   override flag on purpose: the fix is one bullet, and a burned version number is not recoverable
   (this repo has burned two — 0.2.0 consumed without shipping, 0.6.0 released stale).
   "Entries" means at least one **bullet**, because a `### Added` with nothing under it is exactly what
   a half-finished release leaves behind and would satisfy any looser test. Sabotage-verified in both
   directions across seven cases, including the two that must stay QUIET (a one-bullet section, and the
   titled `## Unreleased — <title>` form) and against a **CRLF** checkout, since "a gate that had never
   run on CRLF" is how one of the 0.4.0 gates broke.
2. **Verify gate**: `node devtools/dev.mjs verify --release` — the subset that protects the ARTIFACT.
   A release gate answers a narrower question than a dev gate: *could this harm a consumer?* So
   `--release` drops the rule-base checks (`knowledge check`/`footprint`), which police this repo's
   own assistant rules, ship nothing, and blocked the 0.4.0 release twice while the packages were
   perfect. Everything protecting the artifact still runs (dotnet build + tests, npm build + tests,
   typechecks, `check-sensitive --tree`, `doc-drift` — the README it checks ships in every nupkg —
   and `doctor`). It runs on the SDK `global.json` names (D108), as every job here does, and with that SDK's
   phone workloads, whatever newer .NET the runner's image has; the log says which, ahead of the build.
2b. **Account for every REMOVAL**: `node devtools/dev.mjs retired-audit <previous tag>` — which public
   types left the shipped surface with no `retired-names.txt` entry. **`verify` cannot answer this**:
   `doc-drift` and `stale-scan` both READ that file, so a name that never reached it is invisible to
   both, and the compiler is no help either because every remaining call site compiles.
   Measured 2026-08-08 against v0.10.0: 19 types had left and SIX were unregistered — one whole rename
   family (`*Facade` → `*Module`) plus D66's deletions. Each finding needs an entry saying what replaced
   it, then a `stale-scan` pass, and a `### Breaking` line with its migration if an adopter could have
   named it. **A break is cheap here (D47) but never silent.** Not folded into `verify` because it needs
   tags and CI clones are not always deep.
   - **It also audits `required`, which is a break that keeps every name.** Adding `required` to a property
     that already shipped stops an adopter's object initializer compiling, and *no* name gate can see it —
     nothing was renamed. That fails the audit unless `## Unreleased` names it. **Dropping** `required` only
     invalidates prose, so it prints and passes: measured 2026-08-12, `MediaConversionOptions.Convert` lost
     it under D70 and two docs went on calling it required for two days with every gate green.
   - Takes an optional second rev — `retired-audit v0.9.0 v0.10.0` audits a shipped release after the fact,
     and swapping the revs is how the `required` detector was verified against real history instead of a
     fake (a loss one way is a gain the other).
2c. **Hand an adopter the MOVES, not just the packages**: `node devtools/dev.mjs namespace-moves
   <previous tag> > docs/reference/namespace-moves.md` — old fully-qualified name → new one, for every
   type that changed namespace, read from the API baselines. **Earned by the first adoption harvest**
   (Yaorin, 0.10.0 → 0.11.0): the release notes carried the PACKAGE fold (`Shenora.Core` → `Shenora`)
   and an adopter applying it still met one `CS0246` per type, each a grep through the kit's source —
   because a fold re-namespaces WITHIN the package too. It found 154 moves where the notes named five.
   Generated rather than written, for D57's reason: a hand-kept move table is a second statement of
   every type's location. ⚠ Matched by type NAME, so a type that moved AND was renamed reports as gone
   — that half is `retired-names.txt`'s, which step 2b already covers.
2d. **Take the upgrade yourself, before the workflow runs**: `node devtools/dev.mjs consumer`, on Windows, and `consumer --wsl` for
   Linux. It packs the tree
   under a test version of its own and moves an app outside the solution (`tests/Shenora.Consumer`), on WebView2 and on the
   Chromium shell, from the last release to it, by the steps `upgrade.mjs` there has for each `### Breaking` entry. It fails
   on an entry with no step, on a compile error no entry mentions, and when the app, installed with the last release's
   launcher, does not update itself, come back over its data, restart and end with nothing left, however it is ended; the
   Chromium one as published too. Neither the gate nor `pack` can see any of that: both build from project references. For
   macOS, and from Windows for Linux, it only compiles the app and looks for their natives in the package. The workflow does
   not run it, for its windows.
   Then **start an app from nothing**: `node devtools/dev.mjs consumer new`, and `consumer new --wsl` for Linux. It takes the files and
   the commands out of `docs/guides/new-app.md` and follows them on the tree's packages: both desktop shells are used and closed,
   `@shenora/cli`, from its tarball, builds the Android `.apk`, and the iOS app's code compiles. Each desktop app is then released by the
   guide's command, installed, updated to a second release from a web server, damaged and mended, and started without its launcher. It fails when the
   guide, a package or the CLI does not do what the guide says.
3. **Pack**: `node devtools/dev.mjs pack` → `publish/packages/*.nupkg` + **two** npm tarballs
   (`@shenora/react` and the build-time `@shenora/cli`, D67 — both `package.json` versions and the README
   headline synced from `VersionPrefix`), each with its sha256 printed. It fails, before anything
   publishes, if a package lacks a file its own targets name, if `Shenora.Chromium` holds a native half that is no
   binary of its RID or a binding of another version, or if a package would ship a dependency floor other than
   the one `src/Directory.Packages.props` declares (0.17.0 required the MAUI its runner had installed).
   In the workflow (`SHENORA_RELEASE=1`) it also refuses, before it packs, a package it would have to leave out, a native no
   record ties to the commit, a stand-in, and a file under `src/` that is not as the commit has it (the version bump's own
   files excepted); and it ends by asking `pack --inspect` (below) of the set it made.
3b. **Look at the very packages, and use them**: the workflow keeps them with the run, as the artifact `packages`, a dry run's too. See
   "Checking a release's packages on your own machine" below.
4. **Publish NuGet** — Trusted Publishing (OIDC): `NuGet/login@v1` mints a short-lived key; no
   stored secret. One-time setup on nuget.org: Account → Trusted Publishing → policy for the
   repo + `release.yml`, scoped to the `Shenora.*` package glob. `--skip-duplicate` makes a re-run safe.
5. **Publish npm — BOTH tarballs**: `npm publish publish/packages/shenora-react-X.Y.Z.tgz --provenance
   --access public`, then the same for `shenora-cli-X.Y.Z.tgz`.
   Note it publishes the tarball **Pack produced**, not a rebuild: `npm publish` from the package
   directory would re-run `prepublishOnly` and ship a second artifact, so the thing whose sha256 step 3
   printed would not be the thing that shipped. **Both packages publish over Trusted Publishing (OIDC)**
   — the policies are configured on npmjs.com and 0.11.0 went out that way, which the registry records as
   `_npmUser: GitHub Actions <npm-oidc-no-reply@github.com>` — worth knowing as the way to CHECK a
   publish went out the way you think it did. **There is no token fallback**: npm no longer accepts a
   token publish, so a broken policy fails the release rather than quietly downgrading it.
   ⚠ **A second package doubles the ways a release half-lands.** The skip-if-already-published guard below
   must be applied per package, not once — otherwise a re-run after the react publish succeeded and the cli
   publish failed will stop at the first one and never reach the second.
   The step **skips when that exact version is already on the registry**, because npm has no
   `--skip-duplicate` and fails hard otherwise. That matters: the two registries can never be made
   atomic, so the goal is re-runnability — without the guard, any failure after both pushes (a
   rejected bump commit, a tag race) leaves every re-run stuck here, unable to complete the bump or
   the tag.
6. Commit `chore: release vX.Y.Z` — the files step 1 rewrote (props, CHANGELOG, README,
   ARCHITECTURE, getting-started, TASKS and both npm `package.json`s), named
   explicitly so no build artifact rides along — then push, then the annotated tag `vX.Y.Z`. The tag
   step is gated on `create_tag` and skipped if the tag already exists.
7. Generate release notes from conventional-commit subjects since the previous release tag
   (the highest tag STRICTLY LESS than the one being cut, compared numerically — "not equal" would
   pick a NEWER tag as the baseline when re-cutting an older version) → draft GitHub Release, with
   `feat`/`fix` bucketed and chores dropped. No binaries attached — nuget.org/npmjs.com are the
   canonical homes. The GitHub-release step is gated on `create_tag` too, because the action CREATES
   `tag_name` when it does not exist: gating only the tag step left `create_tag: false` still
   producing a tag, at the default-branch head rather than the published commit (fixed in P5.5 H5).

## Checking a release's packages on your own machine

```bash
gh run download <run id> -n packages -D <an empty folder>
node devtools/dev.mjs pack --inspect <that folder>
node devtools/dev.mjs consumer new --packages <that folder>          # and once more with --wsl
```

The last one makes an app of the guide on those files, with nothing packed here: the kit comes from that folder alone, whatever version of
it nuget.org or this machine has. It is the one check in which the packages that ship are used; the rest build their own. The first two lines
of what it prints say which packages those were.

`--inspect` reads the files and changes nothing: no build, no feed, no cache. For each package it prints the version, the commit and the sha256
(the workflow's Pack step prints the same ones), and where each part comes from: every `Shenora*.dll` by the version and commit
compiled into it, every native file by the sources it was built from. It exits 1, with the reasons, unless the set could be published:

| It finds | As |
|---|---|
| a package left out, twice there, or of another version or commit | the set is not one release's |
| a file a package's own targets, csproj or `package.json` names and the package lacks | the package is not whole |
| a stand-in, or a binary of another OS or architecture | no native of that RID |
| a native built from other sources than the commit's | the source file that differs is named |
| a native with no record, or with the record of another file | nothing says what it was built from |
| `-candidate.…` or any other label in the version, or `-dirty` after the commit | made on a dev box, from sources in no commit |

- **How a native is traced:** `built-from.json` (see "Whose build a staged native half is" below) goes into `Shenora.Chromium` and
  `Shenora.Launcher` as `built-from/<rid>/`, and is compared with those files at the package's commit, read out of git. Fetch first
  if the commit is not in your clone; it says so rather than pass. Inspect a release from a checkout of its time: which sources
  count is the tool's knowledge, not the package's.
- **A folder must be a whole release; files named one by one need not be**, so packages from nuget.org can be asked about too. Their
  sha256 is not the Pack step's: nuget.org adds its signature to the file. Releases up to 0.25.0 carry no record, so their natives
  read as "nothing says"; their versions, commits and architectures are still checked.
- **What it cannot see:** that a record tells the truth (it is written by the job that built the file, and is no signature), and which
  commit an npm tarball is of, since npm writes none into it.

## After a release that RENAMES a package

The workflow publishes the new id; it does nothing about the old one, which stays listed and
discoverable forever unless someone acts. Two steps, in this order, **after the release is live**:

1. **Deprecate** — nuget.org → the package → Manage → Deprecation → select all versions, tick
   "Other", set the alternate package, write the message. **This is the half consumers actually see**
   (a build warning naming the replacement), and it is web-UI only: there is no public API for it.
2. **Unlist** — `node devtools/dev.mjs nuget-retire` (dry run), then
   `--apply --api-key <key>` (or set `NUGET_API_KEY`). It prints the exact deprecation text for
   step 1, and **refuses to run until the replacement is published** — retiring the old ids first
   would leave a window where neither the old package (hidden) nor the new one (absent) can be found.

   Mint the key scoped **Unlist** only, glob `Shenora.*`, and revoke it when the retirement is done.
   The scope is what bounds the damage: such a key cannot publish, and unlisting is reversible. It is
   redacted from the tool's output, including the failure path — `execFile` embeds the whole command
   line in its error message and dotnet's stderr is often empty, so that branch would otherwise print
   the key on exactly the run most likely to be pasted somewhere.

Neither step breaks an existing build: unlisting hides a package from search but restore-by-exact-
version keeps working, and both are reversible from the Manage page. Versions are immutable
regardless — an unlisted version number can never be re-published.

⚠ **Do NOT run this yet, and that is a decision rather than a backlog item — D49.** `Shenora.WinForms`,
`Shenora.WebView2` and `Shenora.WebView2.Sessions` were merged into `Shenora.Windows` by D37 and are
deliberately left listed. **Every pre-1.0 id is retired in ONE pass, once the kit is a fully working app
framework** — the same milestone that makes a 1.0 freeze possible. The set is still moving (D48 has just
added two packages; one id came and went inside a day), so retiring in batches means repeating the
ceremony every time the shape changes.

Two things must stay true while it is deferred: **no doc may CLAIM the retirement has happened** — the
old ids carry no deprecation notice — and **the deferral stays written down with its trigger, not with a
release number.** "Once the next release ships" is not a trigger: four shipped, and a review then
re-raised the whole thing as a defect. **A deferral nobody records gets rediscovered as a bug.**

## Consuming pre-release (in-house siblings)

The packages are public on nuget.org, so this is for consuming a build that has NOT been released yet —
co-development against an unpublished change, or a pre-release smoke test:

```bash
node devtools/dev.mjs candidate
```

It packs all eight packages of the working tree, follows the guide on them (step 2d), and keeps them in `devtools/_candidate/<version>/` with the guide at that
version, a `nuget.config`, the logs, and a `README.md` that says how an app takes them and what they are good for. That folder is all an app needs.

- **The version is its own** (`X.Y.Z-candidate.<time>`, after the last release and before the next), so nothing a machine has cached can stand in for it, and it
  can be told from every release.
- ⚠ **Its natives are this machine's to build:** Windows' here, Linux' and its launcher where they were staged (`cef-native` and `launcher --stage`, in WSL), and
  a stand-in for each one that is missing, named in the `README.md`. `pack` makes the release's set and refuses to make it without all of them.
- Reference the shell you need and the rest arrive transitively; there are no optional feature packages to add (D55). An app inside this repository's
  tree must set `ManagePackageVersionsCentrally=false`.
- `@shenora/react` during co-development can also be a `file:` dependency on `src/Shenora.React`. The tarball works under native Node ESM, not just bundlers
  (the emitted imports carry explicit `.js` extensions; enforced by the package's NodeNext tsconfig).

> ⚠ **The NuGet GLOBAL cache beats every source, so re-packing the same version is not enough.**
> `~/.nuget/packages` is keyed on id+VERSION, and a cached copy wins over any feed — including this
> repo's `publish/packages`. Re-packing `0.1.0` therefore leaves consumers restoring whatever
> `0.1.0` they cached first, silently: no warning, no restore error, and `--no-cache` does not help
> (that flag is HTTP caching). Found in P6.1, and it is not a theoretical risk — a consumer resolved a
> web-hosting package cached from BEFORE the D19 re-layer, so the WinForms package it should have
> pulled was absent from its
> dependency graph and the build failed with "the namespace does not exist" while the freshly packed
> nupkg on disk was perfectly correct. The diagnosis is `obj/project.assets.json`: compare the
> dependencies it recorded against the `.nuspec` inside the nupkg you just built.
> **`dev.mjs pack` now evicts this repo's ids at that version after packing**, so the trap is closed
> for anyone packing from here. A consumer who obtained packages another way clears them with
> `dotnet nuget locals global-packages --clear` (blunt) or by deleting
> `~/.nuget/packages/<id>/<version>` (surgical, and what `pack` does).

Pin exact versions and upgrade deliberately — the same model the family already uses for its
other in-house library.

## Versioning policy

Lockstep across all packages from `src/Directory.Build.props` `<VersionPrefix>` — never edit the
npm version or README headline by hand (`dev.mjs doctor --fix` syncs; `doctor` fails on drift).
SemVer from 1.0; while every consumer is in-house, a documented break may ship in a minor, always
under a `### Breaking` heading in `CHANGELOG.md` and gated by the API-surface baseline tests.

### Docs date their claims; they do not version them

**A version number written into prose is a guess about the future** — the release workflow assigns the
version, and a hand-written one is stale the moment a release cuts. This is not hypothetical here:
design docs carried "Target 0.2.0" for a release that turned out never to exist, and `ARCHITECTURE.md`
had "0.3.0 PUBLISHED (2026-08-01)" typed into a heading by hand.

So (owner, 2026-08-02):

- **`DECISIONS.md` and `ARCHITECTURE.md`'s body mark time with DATES.**
  "2026-08-02 — the mission layer", not "0.3.0 — the mission layer".
- **`CHANGELOG.md` is where work meets a version number**, because that is the release-facing log and
  the workflow stamps its heading.
- **Exactly two lines in the docs carry a current version, and both are AUTO-SYNCED** from
  `<VersionPrefix>` by `doctor --fix` / `pack`, each marked with a `version-indicator` comment:
  `README.md`'s `## Status` headline and `docs/ARCHITECTURE.md`'s `## Current state` line. `doctor`
  fails on drift in either, so a stale one cannot survive the gate.
- Naming a version in HISTORY is fine and often necessary — "shipped in v0.1.0", "0.2.0 never
  released". The rule is about claims describing the PRESENT.

## Mechanics that still steer

> MOVED here from `TASKS.md` on 2026-08-13, verbatim. It is standing guidance, not open
> work, and it was one of four sections making that file 458 lines long while it held 7
> open items — the third occurrence of a drift its own header records twice.

- **NEVER touch `<VersionPrefix>` or the CHANGELOG's `## Unreleased` heading** — the release workflow owns
  both. A hand-bump moves the baseline and SKIPS a release; that is how **0.2.0 was consumed without ever
  shipping** (the registries read 0.1.2 → 0.3.0). Work written while that was in flight calls itself "the
  0.2.0 pass" — those names refer to the WORK, not to a release. Guard: `docs/RELEASING.md`.
- **A release only contains what is PUSHED.** 0.6.0 shipped 0.5.1's CODE because the work was committed
  locally and never pushed. `dev.mjs changelog` now fails a release whose `## Unreleased` is empty, with the
  message pointing at that cause first.
- **A break is CHEAP but never silent (D47).** One repo fully adopts the surface, so a break costs that one
  repo's compile errors — found by the compiler, fixed by whoever asked for the change. So prefer the
  CORRECT shape over the compatible one and ship no compatibility aliases; the test is *"would this be the
  shape on a greenfield surface?"* It still belongs under `### Breaking` with its migration, and it still
  shows as API-baseline drift. ⚠ This is a property of today's adoption count and reverts the moment a
  second repo fully adopts. 1.0 is a separate deliberate freeze, not yet cut.
- **The launcher binaries are BUILT BY THE RELEASE, both RIDs, and never committed.** `release.yml` has a
  matrix job (win-x64 + MSVC, linux-x64 + gcc) that builds and conformance-tests each one, and `publish`
  `needs:` it — so a launcher that fails conformance, or a missing RID, stops the release before anything
  is published rather than silently shipping a package short. Each job stages its binary with `dev.mjs launcher --stage`, which
  writes the same `built-from.json` as `cef-native` does, and the csproj asks for both binaries by name. ⚠ Committing them was tried and reverted the
  same day, history rewritten so the blob never existed: "a release might forget the download step" was a
  real risk solved in the wrong place — a build output in git, carrying only the ONE rid this machine
  builds, going stale the moment someone edited the C++ without rebuilding.
- **The Chromium shim is BUILT BY THE RELEASE too, and never committed.** The `chromium-shim` job downloads
  the CEF builds `cef.json` pins (SHA-1-checked), builds `shenora_chromium_shim.dll` for win-x64 and, cross-
  compiled, win-arm64 against their headers and the static nethost of the .NET the kit targets; the `chromium-helper-macos` job builds
  the macOS helper for osx-x64 and osx-arm64 with clang, and `chromium-helper-linux` the Linux helper for linux-x64
  and linux-arm64 with zig, which also builds each Linux RID's starter (C++ over the launcher's X11 code, so the job installs libx11-dev and
  libxrandr-dev first, which `cef-native` hands zig in a folder of their own: given a glibc to build for, it does not look in `/usr/include`,
  and given all of that it would build for the runner's glibc), as the macOS job builds the macOS ones; `publish` `needs:` all of them (and the launcher) and asserts all six native
  halves and the four starters, and `dev.mjs pack` compiles the macOS and Linux bindings it packs, once each, as `runtimes/osx/lib` and
  `runtimes/linux/lib`. Packing `Shenora.Chromium` without any one of them fails, so a Windows-only box cannot pack
  it: the macOS helpers need a Mac. ⚠ It first runs in CI on the release that first ships the package, so rehearse with
  `dry_run: true`.
- **Whose build a staged native half is, is recorded, not guessed.** `cef-native` writes `built-from.json` beside each RID's natives, a
  hash of every source they were built from (whatever its line endings) and of the files made. The jobs upload that folder whole, so `pack`
  finds what they built of the commit being released to be this tree's, and says nothing. On a development machine `pack` builds the ones
  that are not this tree's again where its OS can (Windows both of its own, which may fetch CEF for win-arm64), and lists the rest under
  the packages it made: a note, never a refusal, since no one machine builds them all. With `SHENORA_RELEASE=1` it builds none and refuses:
  the jobs' natives always match, so one that does not is a file from somewhere else. Packages of a tree with uncommitted changes under
  `src/` name their commit with `-dirty` after it, for they carry the last release's version and were not to be told from it. ⚠ `built-from.json` must keep
  a name without a leading dot, which `actions/upload-artifact` leaves out.
- **`Shenora.Chromium.Codecs.win-x64` is NOT in this release.** It is not in `packableProjects`, so `pack` and
  `release.yml` never touch it; `.github/workflows/cef-codecs.yml` (manual, a self-hosted runner, hours per run)
  builds CEF with the proprietary codecs and packs it as a workflow artifact, and pushing that `.nupkg` to nuget.org is
  a person's act (D99). Its version is CEF's, not `VersionPrefix`.
- **A one-platform build proves one platform.** The launcher's POSIX half went uncompiled until the 0.10.0
  release tried it and failed on two missing includes. Before a release that touches C++, run
  `node devtools/dev.mjs launcher --posix`; fix-log 2026-08-05.
- **NuGet lags npm on a release, by minutes.** 0.10.0 showed npm at the new version while all nine NuGet
  packages still read 0.9.1 and the three new IDs 404'd — that is the validation pipeline, not a failed
  push. All nine indexed within ~2 minutes. Re-check the feed before concluding anything is broken.

> **This library is the intended foundation for the author's apps**, so the bar on the published surface
> is an adopter's, not a maintainer's: docs that match the artifact, breaks documented with their
> migration, and readiness claims verified against a restored package rather than the tree.

> Shenora is the shared infrastructure library for ALL sibling projects — a "UI kit for non-web
> applications" in the headless sense: it holds the desktop shell that different applications boot
> their own logic on, and it must NOT depend on any UI component library. Purpose is to stop
> re-solving the same problems per project. In-scope common work explicitly includes:
> multi-form/multi-window, co-browsing (auxiliary browser sessions), drag-drop zones, the IPC
> package design, the event hub, frontend display optimizations, and the React hooks layer.
>
> Growth is harvest-driven — when something nice emerges while developing another application, it
> gets generalized and promoted into Shenora (common design/library/tool sharing). And the kit must
> be able to adopt MOBILE application logic too: Capacitor (and similar) shells speaking the same
> IPC envelope through a pluggable transport.
>
> **PLATFORM LOGIC is in scope, not just the shell.** This is a library for several platforms, so the
> more powerful its devtooling the better: less Swift for an iOS app to write (the Dynamic Island, say),
> and platform logic such as Now Playing carried by the kit. The measure of a platform capability is
> *how little native code an adopting app has to write*.
>
> **The API is optimised for correctness, not for compatibility, while adoption is one repo.** Sonora is
> the first app adopting every feature, so a fix can land in its best shape here at the cost of one
> repo's update. Full reasoning and its limits: **D47**.

> 🔴 **WHAT THE MEDIA TIER IS: a proper segmenting engine, a media interface to the frontend, and a
> well-designed conversion interface — for ffmpeg the kit supplies the conversion interface, never the
> binary. Three things, and an engine is not one of them.** That is the scope test to apply to any media
> proposal, and it settles the ffmpeg question by IDENTITY rather than by expedience — the kit is the
> SEAM, so "should we ship a codec" is not a cost/benefit question that a big enough benefit could flip.
> It also names what the tier must be GOOD at, which is the more useful half: the segmenting engine, the
> page-facing player interface, and the conversion interface an app plugs an engine into. D51 (no engine
> bytes), D52/D59 (what the translation layer is FOR) and D42 (the kit ships the QUESTION, never a codec
> list) are the same position argued from different directions; this is the one-line form.

> 🔴 **WHY the mobile media tier exists at all: OFFLINE.** The properly designed mobile media logic is
> there for its offline capability. The obvious objection — *"the server-backed profile already
> transcodes and streams, so why does a phone need any of this?"* — has exactly one answer, and it is
> decisive: **offline is the case where the server is not there.** A phone with no connection must
> serve, decode and if necessary repair what it already holds, locally.
> - So **the on-device converter is not a nicety, it is the offline path.**
> - It is also the scope test D52 asks for, answered properly: *does a React+C# app fail without it?*
>   Offline, yes — completely.
> - ⚠ And it is the line for HARVESTING from a server-backed sibling: a trick that needs the server is an
>   application architecture, not a shell capability. Offline is what tells the two apart.

> ⚠ **Designing anything in media? The reading list, in this order: `D59` (what the converter is FOR — the
> gap between what the DEVICE decodes and what its WEBVIEW accepts, nothing wider), `D58` (the interceptor
> route is the player's output pipe, not a parallel feature), `D51` (no engine byte ever ships), `D42`
> (the kit ships the QUESTION, never a codec list), then `D63` (the defect class this subsystem kept
> producing).** D52 and D53 are still true and are the earlier framing D59 sharpened.
