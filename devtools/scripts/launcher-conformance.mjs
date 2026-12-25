#!/usr/bin/env node
// launcher-conformance — drive a PREBUILT launcher over sandbox directories and check it agrees with
// the C# half of the two-phase update protocol.
//
// WHY THIS SHAPE. `dev.mjs verify` cannot compile C++ and should not try (§5); the design doc takes the
// sibling's model instead — test the BINARY, not the source, so the check needs no compiler at the
// moment it runs. And every stage here is written by the REAL C# implementation (`update-probe
// --stage-only`), never by a fixture this file invents: the whole risk D50 names is that a protocol
// implemented twice, once per language, drifts. Fixtures written on this side would agree with
// themselves and prove nothing.
//
// Usage: node devtools/scripts/launcher-conformance.mjs <launcher-exe> <update-probe-exe>
//          [--screen <screen-launcher> <wide-launcher> <fake-app>] [--only <part of a case's name>] [--not <part of a case's name>] [--part <n>/<of>]
// --part takes every so-manieth case, for several runs at once to share them; each case has a folder of its own. Run the `screen:` cases by
// themselves: they time a screen, and a busy machine fails them.
// --screen adds the startup screen's cases: launchers built with SHENORA_LAUNCHER_TESTS=ON (the template with a small
// screen compiled in) and the fake app they start, which records its arguments and closes, leaves or ignores the screen.
// The same build's other test binaries (the stripes and corrupt launchers, the Windows console host) are found beside
// the screen launcher.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const [launcher, probe] = process.argv.slice(2);
if (!launcher || !probe) {
  console.error('usage: launcher-conformance.mjs <launcher-exe> <update-probe-exe>');
  process.exit(2);
}
for (const [what, exe] of [['launcher', launcher], ['update-probe', probe]]) {
  if (!fs.existsSync(exe)) {
    console.error(`launcher-conformance: no ${what} at ${exe} — build it first.`);
    process.exit(2);
  }
}

let failures = 0;
const cases = [];
const test = (name, fn) => cases.push([name, fn]);

/** A sandbox laid out the way Sonora's topology (D50/§2) does: launcher at {root}, app in {root}/app. */
function sandbox() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'shenora-launcher-'));
  fs.mkdirSync(path.join(root, 'app'), { recursive: true });
  fs.mkdirSync(path.join(root, 'release'), { recursive: true });
  // The launcher resolves the install root from its OWN location, so it has to sit in the sandbox.
  const placed = path.join(root, path.basename(launcher));
  fs.copyFileSync(launcher, placed);
  return { root, app: path.join(root, 'app'), release: path.join(root, 'release'), exe: placed };
}

const write = (file, text) => {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text);
};

/** Stage `release` into `root` using the REAL C# implementation. */
const stage = (box) =>
  execFileSync(probe, [box.release, '--stage-only', box.root], { encoding: 'utf8' });

/** Run the launcher's apply path and parse its machine-readable line. */
function apply(box) {
  let out = '';
  let code = 0;
  try {
    out = execFileSync(box.exe, ['--apply-and-exit'], { encoding: 'utf8', cwd: box.root });
  } catch (e) {
    out = (e.stdout ?? '') + (e.stderr ?? '');
    code = e.status ?? 1;
  }
  const fields = Object.fromEntries(
    [...out.matchAll(/(\w+)=([^\s]*)/g)].map((m) => [m[1], m[2]]));
  return { code, out, ...fields };
}

const assert = (cond, message) => { if (!cond) throw new Error(message); };
const isPending = (box) => fs.existsSync(path.join(box.root, '.update', 'ready.json'));
const text = (box, name) => fs.readFileSync(path.join(box.app, name), 'utf8');
/** The baseline of an install that has these files: each one's name, and what it holds. */
const installedAs = (box, files) => write(path.join(box.app, 'manifest.json'), JSON.stringify({ version: '1.0',
  files: Object.entries(files).map(([name, body]) => ({ path: name, size: body.length, sha256: crypto.createHash('sha256').update(body).digest('hex') })) }));

// ── The cases ───────────────────────────────────────────────────────────────────────────────────────

test('applies a stage the C# side produced', (box) => {
  write(path.join(box.app, 'app.dll'), 'v1');
  write(path.join(box.release, 'app.dll'), 'v2');
  write(path.join(box.release, 'libs/new.dll'), 'added');
  stage(box);

  const r = apply(box);
  assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
  assert(fs.readFileSync(path.join(box.app, 'app.dll'), 'utf8') === 'v2', 'the file was not replaced');
  assert(fs.existsSync(path.join(box.app, 'libs/new.dll')), 'the added file did not land');
  assert(fs.existsSync(path.join(box.app, 'manifest.json')), 'the baseline was not written');
  assert(!fs.existsSync(path.join(box.root, '.update')), 'the stage was not cleared');
});

test('a SECOND run does nothing — the marker is gone', (box) => {
  write(path.join(box.release, 'app.dll'), 'v2');
  stage(box);
  assert(apply(box).applied === '1', 'first apply should succeed');

  // Idempotency is the property that matters at boot: a launcher runs on EVERY start, and one that
  // re-applies a cleared stage would overwrite the running install on every launch.
  const second = apply(box);
  assert(second.attempted === '0', `second run should find nothing staged, got: ${second.out.trim()}`);
});

test('REMOVALS are tracked paths only — user data survives', (box) => {
  // §4 and D30: user data lives in the same tree, so "delete what the release does not list" would
  // destroy it. This is the guard whose failure loses data rather than merely failing.
  write(path.join(box.app, 'old.dll'), 'dropped by the new release');
  write(path.join(box.release, 'app.dll'), 'v2');
  stage(box);
  // Baseline says old.dll was installed; the release does not list it, so it must go...
  const baseline = { version: '1.0', files: [{ path: 'old.dll', size: 5, sha256: 'x' }] };
  write(path.join(box.app, 'manifest.json'), JSON.stringify(baseline));
  // ...while these two were never tracked and must survive.
  write(path.join(box.app, 'data/user.db'), 'the user\'s own file');
  write(path.join(box.app, 'stray.log'), 'not tracked, not deleted');

  const r = apply(box);
  assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
  assert(!fs.existsSync(path.join(box.app, 'old.dll')), 'a tracked-and-dropped file was NOT removed');
  assert(fs.existsSync(path.join(box.app, 'data/user.db')), 'USER DATA WAS DELETED');
  assert(fs.existsSync(path.join(box.app, 'stray.log')), 'an untracked file was deleted');
});

test('refuses when the staged manifest is missing', (box) => {
  write(path.join(box.release, 'app.dll'), 'v2');
  stage(box);
  fs.rmSync(path.join(box.root, '.update', 'staged', 'manifest.json'));

  const r = apply(box);
  assert(r.applied === '0' && r.attempted === '1', `expected a refusal, got: ${r.out.trim()}`);
  // The same refusal the C# ApplyAsync gives, for the same reason: removals are installed-minus-release
  // and an absent release manifest would delete every tracked path, including what was just overlaid.
  assert(!isPending(box), 'the stage no start can ever apply still waits, so the app never asks for another');
});

test('refuses when the staged manifest lists nothing', (box) => {
  write(path.join(box.release, 'app.dll'), 'v2');
  stage(box);
  write(path.join(box.root, '.update', 'staged', 'manifest.json'), '{"version":"2.0","files":[]}');
  assert(apply(box).applied === '0', 'an empty release manifest must be refused, not obeyed');
  assert(!isPending(box), 'the stage no start can ever apply still waits');
});

test('REFUSES a staged manifest whose path escapes the app root', (box) => {
  // 🔴 The manifest is the only input this program takes from a remote server, and it drives
  // `fs::remove`. `std::filesystem::operator/` REPLACES its left side when the right is absolute —
  // byte for byte the trap C#'s `Path.Combine` has — so a rooted or `..` path would delete outside
  // the tree. `parse_manifest` refuses the whole manifest, and step 2 turns that into a refusal.
  // The C# owner is `ManifestDiff.IsSafeRelativePath`; these two must agree, which is why this case
  // lives beside the "reads what the C# side WRITES" mirror rather than in the C# suite.
  write(path.join(box.release, 'app.dll'), 'v2');
  stage(box);
  const staged = path.join(box.root, '.update', 'staged', 'manifest.json');
  for (const escaping of ['../escape.txt', '..\\escape.txt', '/etc/passwd', 'C:\\Windows\\evil.dll']) {
    stage(box);
    write(staged, JSON.stringify({
      version: '2.0',
      files: [{ path: escaping, size: 2, sha256: 'x' }],
    }));
    assert(apply(box).applied === '0',
      `an escaping manifest path was accepted and applied: ${escaping}`);
  }
});

test('the manifest parser reads what the C# side WRITES', (box) => {
  // The conformance case proper. `update-probe --stage-only` wrote this file with System.Text.Json:
  // camelCase names, indented, and it carries members the C++ parser does not model. If the parser
  // rejected unknown members, or tripped on the formatting, this is where it shows.
  write(path.join(box.release, 'nested/deep/x.dll'), 'v2');
  write(path.join(box.release, 'Mixed Case Name.dll'), 'v2');
  stage(box);
  const written = fs.readFileSync(path.join(box.root, '.update', 'staged', 'manifest.json'), 'utf8');
  assert(written.includes('"path"'), 'the C# side did not write camelCase — the mirror assumption is wrong');

  const r = apply(box);
  assert(r.applied === '1', `C#-written manifest was not applied: ${r.out.trim()}`);
  assert(fs.existsSync(path.join(box.app, 'nested/deep/x.dll')), 'a nested path did not land');
  assert(fs.existsSync(path.join(box.app, 'Mixed Case Name.dll')), 'a spaced/mixed-case path did not land');
});

test('a file name outside ASCII lands, and a tracked one is removed', (box) => {
  // Manifest paths are UTF-8, and on Windows a narrow path is read in the ANSI code page: the removal looked for
  // another name, and a name that code page cannot hold threw out of the apply. Two scripts, so the case fails on a
  // Western code page and on a CJK one alike.
  write(path.join(box.release, 'café-中.dll'), 'v2');
  stage(box);
  write(path.join(box.app, 'vieux-ğ-旧.dll'), 'dropped by the new release');
  write(path.join(box.app, 'manifest.json'),
    JSON.stringify({ version: '1.0', files: [{ path: 'vieux-ğ-旧.dll', size: 5, sha256: 'x' }] }));

  const r = apply(box);
  assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
  assert(fs.existsSync(path.join(box.app, 'café-中.dll')), 'a non-ASCII file name did not land');
  assert(!fs.existsSync(path.join(box.app, 'vieux-ğ-旧.dll')), 'a tracked non-ASCII file was not removed');
});

test('an overlay that fails part-way leaves the installed version whole', (box) => {
  // A write that failed mid-overlay left two versions in the tree, and the template then STARTED it.
  write(path.join(box.app, 'a.dll'), 'v1');
  write(path.join(box.app, 'locked/b.dll'), 'v1');
  write(path.join(box.release, 'a.dll'), 'v2');
  write(path.join(box.release, 'locked/b.dll'), 'v2');
  write(path.join(box.release, 'c-new.dll'), 'v2');
  stage(box);
  // Read-only: its overwrite fails, whatever the walk order. Off Windows the folder is what decides whether a file in it is replaced.
  const [locked, open] = process.platform === 'win32' ? [path.join(box.app, 'locked/b.dll'), 0o644] : [path.join(box.app, 'locked'), 0o755];
  fs.chmodSync(locked, open & 0o555);
  try {
    const r = apply(box);
    assert(r.applied === '0' && r.attempted === '1', `expected a failed apply, got: ${r.out.trim()}`);
    assert(fs.readFileSync(path.join(box.app, 'a.dll'), 'utf8') === 'v1', 'a replaced file was not put back');
    assert(!fs.existsSync(path.join(box.app, 'c-new.dll')), 'a file the failed overlay added was left behind');
    assert(fs.existsSync(path.join(box.root, '.update', 'ready.json')), 'the stage was not kept for a retry');
    assert(fs.readFileSync(path.join(box.app, 'locked/b.dll'), 'utf8') === 'v1', 'the file it could not write is not the installed one');
  } finally {
    fs.chmodSync(locked, open);
  }
});

test('a stage that lost a file is dropped, and nothing of it is applied', (box) => {
  // A virus scanner took it after it was verified. Applied without it, the new baseline said the release was whole, and no later update mended it.
  const was = { 'a.dll': 'v1', 'b.dll': 'v1' };
  for (const [name, body] of Object.entries(was)) write(path.join(box.app, name), body);
  installedAs(box, was);
  for (const name of Object.keys(was)) write(path.join(box.release, name), 'v2');
  stage(box);
  fs.rmSync(path.join(box.root, '.update', 'staged', 'b.dll'));
  const r = apply(box);
  assert(r.applied === '0' && r.attempted === '1', `expected a refusal, got: ${r.out.trim()}`);
  assert(text(box, 'a.dll') === 'v1' && text(box, 'b.dll') === 'v1', 'files of two versions are together');
  assert(!isPending(box), 'the stage still waits, so the app never fetches it again');
});

test('a stage fetched for the install before this one is dropped', (box) => {
  // Fetched by 1.0, which has the same b.dll as 2.0. Then 3.0 was installed over it by hand, with a b.dll of its own.
  write(path.join(box.release, 'a.dll'), 'v2');
  write(path.join(box.release, 'b.dll'), 'v1');
  stage(box);
  fs.rmSync(path.join(box.root, '.update', 'staged', 'b.dll'));   // the changeset: what 1.0 has already is not in it
  const now = { 'a.dll': 'v3', 'b.dll': 'v3' };
  for (const [name, body] of Object.entries(now)) write(path.join(box.app, name), body);
  installedAs(box, now);
  const r = apply(box);
  assert(r.applied === '0' && r.attempted === '1', `expected a refusal, got: ${r.out.trim()}`);
  assert(text(box, 'a.dll') === 'v3' && text(box, 'b.dll') === 'v3' && !isPending(box), 'the install is a mix of two versions, or the stage still waits');
});

test('a changeset is applied to the install it was fetched for', (box) => {
  const was = { 'a.dll': 'v1', 'b.dll': 'v1' };
  for (const [name, body] of Object.entries(was)) write(path.join(box.app, name), body);
  installedAs(box, was);
  write(path.join(box.release, 'a.dll'), 'v2');
  write(path.join(box.release, 'B.dll'), 'v1');   // the same file: paths are compared without regard to case
  stage(box);
  fs.rmSync(path.join(box.root, '.update', 'staged', 'B.dll'));
  const r = apply(box);
  assert(r.applied === '1' && text(box, 'a.dll') === 'v2' && text(box, 'b.dll') === 'v1', `expected applied=1, got: ${r.out.trim()}`);
});

test('a launcher that is killed during the overlay leaves nothing that a failed retry would start', async (box) => {
  // The retry began by deleting the copies of what the first one had replaced, and so put back a mix of both versions.
  const parts = Array.from({ length: 600 }, (_, i) => `part-${String(i).padStart(4, '0')}.dll`);
  const last = 'zz.dll';
  const was = Object.fromEntries([...parts, last].map((name) => [name, 'v1']));
  for (const [name, body] of Object.entries(was)) { write(path.join(box.app, name), body); write(path.join(box.release, name), 'v2'); }
  installedAs(box, was);
  stage(box);
  const first = spawn(box.exe, ['--apply-and-exit'], { cwd: box.root, stdio: 'ignore' });
  const gone = new Promise((r) => first.on('exit', r));
  // Seen by the copies it keeps, never by reading what it writes: on Windows that would hold the file against it.
  const kept = () => { try { return fs.readdirSync(path.join(box.root, '.update', 'rollback')).length; } catch { return 0; } };
  for (const end = Date.now() + 20_000; Date.now() < end && kept() < 20;) await new Promise((r) => setImmediate(r));
  first.kill('SIGKILL');
  await gone;
  const cut = [...parts, last].filter((name) => text(box, name) === 'v2').length;
  assert(cut > 0 && cut < parts.length && isPending(box), `the launcher was not caught during the overlay (${cut} written)`);

  const [locked, open] = process.platform === 'win32' ? [path.join(box.app, last), 0o644] : [box.app, 0o755];
  fs.chmodSync(locked, open & 0o555);
  try {
    assert(apply(box).applied === '0', 'the retry was to fail');
    if (process.platform === 'win32') {   // off Windows the locked folder keeps the first run's files from being put back, too
      const mixed = [...parts, last].filter((name) => text(box, name) !== 'v1');
      assert(mixed.length === 0, `${mixed.length} of ${parts.length + 1} files are the new version's, and the app would be started so`);
    }
  } finally { fs.chmodSync(locked, open); }
  const r = apply(box);
  assert(r.applied === '1' && [...parts, last].every((name) => text(box, name) === 'v2'), `the update is not whole in the end: ${r.out.trim()}`);
  assert(!fs.existsSync(path.join(box.root, '.update')), 'something of the stage was left');
});

test('what an update that was cut short had replaced is not put into another version, installed since', (box) => {
  // An update of 1.0 was cut short, the app no longer started, and a person unpacked 3.0 over it.
  write(path.join(box.release, 'a.dll'), 'v2');
  write(path.join(box.release, 'b.dll'), 'v1');
  stage(box);
  fs.rmSync(path.join(box.root, '.update', 'staged', 'b.dll'));
  installedAs(box, { 'a.dll': 'v1', 'b.dll': 'v1' });
  const rollback = path.join(box.root, '.update', 'rollback');
  write(path.join(rollback, 'a.dll'), 'v1');
  fs.renameSync(path.join(box.app, 'manifest.json'), path.join(rollback, 'manifest.json'));
  const now = { 'a.dll': 'v3', 'b.dll': 'v3' };
  for (const [name, body] of Object.entries(now)) write(path.join(box.app, name), body);
  installedAs(box, now);
  const r = apply(box);
  assert(r.applied === '0' && text(box, 'a.dll') === 'v3' && text(box, 'b.dll') === 'v3', `an older version's file is in the install: ${r.out.trim()}`);
  assert(!fs.existsSync(path.join(box.root, '.update')), 'the stage of the install before was left');
});

test('a process whose path only STARTS like the app tree is left running', (box) => {
  // `…/app` matched `…/app-old/…` as a bare string prefix, and the apply closed, then killed, that process.
  const tool = process.platform === 'win32' ? path.join(process.env.SystemRoot, 'System32', 'PING.EXE') : '/bin/sleep';
  const copy = path.join(box.root, 'app-old', path.basename(tool));
  fs.mkdirSync(path.dirname(copy));
  fs.copyFileSync(tool, copy);
  const child = spawn(copy, process.platform === 'win32' ? ['-n', '60', '127.0.0.1'] : ['60'], { stdio: 'ignore' });
  try {
    write(path.join(box.release, 'app.dll'), 'v2');
    stage(box);
    const r = apply(box);
    assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
    let alive = true;
    try { process.kill(child.pid, 0); } catch { alive = false; }
    assert(alive, 'the apply stopped a process outside the app tree (app-old/)');
  } finally {
    child.kill();
  }
});

// Which app is started. The apps here are the fake one of the screen's cases, so these need --screen too.
const fakeAt = process.argv.indexOf('--screen') + 3;
if (fakeAt > 2 && process.argv[fakeAt]) {
  const fake = path.resolve(process.argv[fakeAt]);
  const suffix = process.platform === 'win32' ? '.exe' : '';
  const own = process.platform === 'win32' ? 'hostpolicy.dll' : 'libhostpolicy.so';
  const withoutDotnet = path.join(path.dirname(fake), `shenora-launcher-without-dotnet${suffix}`);
  const put = (from, ...to) => {
    const target = path.join(...to);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.copyFileSync(from, target);
    fs.chmodSync(target, 0o755);
    return target;
  };
  /** Start a launcher, and wait for the app in `folder` to have written what it was passed. */
  const starts = async (exe, folder) => {
    const child = spawn(exe, [], { cwd: path.dirname(exe), stdio: 'ignore' });
    try {
      const file = path.join(folder, 'args.txt');
      for (let t = 0; t < 5000 && !(fs.existsSync(file) && fs.readFileSync(file, 'utf8').includes('--app-root')); t += 50) await new Promise((r) => setTimeout(r, 50));
      return fs.existsSync(file);
    } finally {
      child.kill();   // on Windows a launcher that starts nothing is held by its message box
    }
  };

  test('the stock launcher, given an app\'s name, starts that app', async (box) => {
    const named = put(launcher, box.root, `Notes${suffix}`);
    put(fake, box.app, `Notes${suffix}`);
    assert(await starts(named, box.app), 'app/Notes was not started by a launcher called Notes');
  });

  test('a launcher whose name no app has starts the one its main.cpp names', async (box) => {
    const named = put(launcher, box.root, `Start${suffix}`);
    put(fake, box.app, `MyApp${suffix}`);
    assert(await starts(named, box.app), 'app/MyApp was not started');
  });

  test('an app with a .NET of its own is started on a machine with none', async (box) => {
    // Beside the app, and in lib/ as a Chromium app published into folders has it.
    for (const [index, folder] of ['', 'lib'].entries()) {
      const app = path.join(box.root, `case-${index}`, 'app');
      const exe = put(withoutDotnet, path.dirname(app), `MyApp${suffix}`);
      put(fake, app, `MyApp${suffix}`);
      write(path.join(app, folder, 'MyApp.runtimeconfig.json'), '{}');
      write(path.join(app, folder, own), '');
      assert(await starts(exe, app), `refused for the machine's .NET, with one in app/${folder}`);
    }
  });

  // A launch the app handed over (LaunchTransfer): what runs from app/ is somebody's, or on its way out, and nothing of it is closed.
  const app = `MyApp${suffix}`;
  const wait = (ms) => new Promise((r) => setTimeout(r, ms));
  const logOf = (box) => (fs.existsSync(path.join(box.root, 'launcher.log')) ? fs.readFileSync(path.join(box.root, 'launcher.log'), 'utf8') : '');
  const pending = (box) => fs.existsSync(path.join(box.root, '.update', 'ready.json'));
  /** A program that runs from the app's folder until `end`; `ended` is its exit code, a signal's name, or undefined while it runs. */
  const runs = (box, name) => {
    const one = { ended: undefined, end: () => write(path.join(box.app, 'stop.txt'), '') };
    const child = spawn(put(fake, box.app, name), [], { env: { ...process.env, SHENORA_FAKE_APP: 'stay' }, stdio: 'ignore' });
    one.pid = child.pid;
    one.gone = new Promise((r) => child.on('exit', (code, signal) => { one.ended = signal ?? code; r(); }));
    return one;
  };
  /** Start the launcher; `from`: the process that handed the launch over. Resolves with what it printed and its exit code. */
  const starting = (box, args, from, env = {}) => new Promise((resolve) => {
    const child = spawn(box.exe, args, { cwd: box.root, stdio: ['ignore', 'pipe', 'ignore'], env: { ...process.env, ...env, ...(from ? { SHENORA_HANDOVER: `${from}|${box.root}` } : {}) } });
    let out = '';
    child.stdout.on('data', (text) => { out += text; });
    child.on('exit', (code) => resolve({ code, out }));
  });
  const updated = (box) => fs.existsSync(path.join(box.app, 'app.dll')) && fs.readFileSync(path.join(box.app, 'app.dll'), 'utf8') === 'v2';
  const staged = (box) => { write(path.join(box.app, 'app.dll'), 'v1'); write(path.join(box.release, 'app.dll'), 'v2'); stage(box); };

  test('handed over: the app that handed over is waited for, and ends by itself', async (box) => {
    staged(box);
    const from = runs(box, app);
    const applying = starting(box, ['--apply-and-exit'], from.pid);
    await wait(1500);
    assert(from.ended === undefined && pending(box) && !updated(box), 'the update did not wait for it');
    from.end();
    const r = await applying;
    assert(r.out.includes('applied=1') && updated(box), `expected applied=1, got: ${r.out.trim()} ${logOf(box)}`);
    await from.gone;
    assert(from.ended === 0, `it was ended (${from.ended})`);
  });

  test('handed over: an app in use is not closed, and the update waits for a later start', async (box) => {
    staged(box);
    const used = runs(box, app);
    try {
      const r = await starting(box, ['--apply-and-exit'], process.pid);
      assert(r.out.includes('attempted=1') && r.out.includes('applied=0'), `expected no apply, got: ${r.out.trim()}`);
      assert(used.ended === undefined, `the app in use was ended (${used.ended})`);
      assert(pending(box) && !updated(box) && logOf(box).includes('in use'), `the stage was not left as it was: ${logOf(box)}`);
    } finally { used.end(); }
    await used.gone;
    const later = await starting(box, ['--apply-and-exit'], process.pid);
    assert(later.out.includes('applied=1') && updated(box), `the later start did not apply it: ${later.out.trim()}`);
  });

  test('launchers started together apply the update once, and each starts the app with its own arguments', async (box) => {
    put(fake, box.app, app);
    fs.copyFileSync(path.join(box.app, app), path.join(box.release, app));
    for (let i = 0; i < 300; i++) write(path.join(box.release, `part-${i}.dll`), `v2 ${i} `.repeat(4000));
    staged(box);
    const seen = path.join(box.root, 'seen');
    fs.mkdirSync(seen);
    const files = ['one file.txt', 'say "two".txt', 'ends\\', 'four'];
    // All of them there, with a program to wait for, before any can begin: a launcher takes longer to start than to apply this.
    const from = runs(box, `other${suffix}`);
    const starts = files.map((file) => starting(box, ['--open', file], from.pid, { SHENORA_FAKE_ARGS: seen }));
    await wait(3000);
    from.end();
    const ran = await Promise.all(starts);
    for (let t = 0; t < 5000 && fs.readdirSync(seen).length < files.length; t += 50) await wait(50);
    await wait(200);
    assert(ran.every((r) => r.code === 0), `a launcher failed: ${ran.map((r) => r.code).join(', ')}`);
    const log = logOf(box);
    assert(log.split('applied version').length === 2 && !log.includes('not applied'), `expected one apply: ${log.slice(0, 600)}`);
    assert(updated(box) && !fs.existsSync(path.join(box.root, '.update')), 'the update is not whole');
    for (let i = 0; i < 300; i++) assert(fs.readFileSync(path.join(box.app, `part-${i}.dll`), 'utf8') === `v2 ${i} `.repeat(4000), `part-${i}.dll is not the release's`);
    const passed = fs.readdirSync(seen).map((file) => fs.readFileSync(path.join(seen, file), 'utf8').split(/\r?\n/).filter(Boolean).slice(-2));
    assert(JSON.stringify(passed.sort()) === JSON.stringify(files.map((file) => ['--open', file]).sort()), `the app was passed ${JSON.stringify(passed)}`);
  });

  test('a launcher that waited for another\'s failed apply closes nothing, and starts the app', async (box) => {
    // The first one has started the app by then. This second one was started by a person, who handed nothing over.
    put(fake, box.app, app);
    staged(box);
    const [locked, open] = process.platform === 'win32' ? [path.join(box.app, 'app.dll'), 0o644] : [box.app, 0o755];
    const from = runs(box, `other${suffix}`);
    const first = starting(box, [], from.pid);
    await wait(700);
    const seen = path.join(box.root, 'seen');
    fs.mkdirSync(seen);
    const second = starting(box, ['second'], undefined, { SHENORA_FAKE_ARGS: seen });
    await wait(700);
    from.end();
    await from.gone;
    fs.chmodSync(locked, open & 0o555);
    try {
      await Promise.all([first, second]);
      for (let t = 0; t < 5000 && fs.readdirSync(seen).length === 0; t += 50) await wait(50);
      assert(logOf(box).includes('another launcher has just left the update'), `the second one went on: ${logOf(box)}`);
      assert(fs.readdirSync(seen).length === 1 && pending(box), 'the app was not started, or the stage is gone');
    } finally { fs.chmodSync(locked, open); }
  });

  if (process.platform === 'win32') {   // elsewhere a program that runs is replaced all the same
    test('handed over: an app started once more during the overlay is waited for, and the update is whole', async (box) => {
      // A person who clicks a pin twice. It holds its own program, which comes last here, so the overlay is taken back and done again.
      for (let i = 0; i < 1500; i++) write(path.join(box.release, `part-${i}.dll`), `v2 ${i}`);
      staged(box);
      put(fake, box.app, `zz${suffix}`);
      write(path.join(box.release, `zz${suffix}`), 'v2');
      stage(box);
      const applying = starting(box, ['--apply-and-exit'], process.pid);
      for (let t = 0; t < 5000 && !fs.existsSync(path.join(box.root, '.update', 'rollback')); t++) await wait(1);
      const again = spawn(path.join(box.app, `zz${suffix}`), [], { env: { ...process.env, SHENORA_FAKE_APP: 'stay' }, stdio: 'ignore' });
      const gone = new Promise((r) => again.on('exit', r));
      await wait(2500);
      write(path.join(box.app, 'stop.txt'), '');
      const code = await gone;
      const r = await applying;
      assert(logOf(box).includes('could not write'), 'the overlay was over before the app ran: nothing was tried');
      assert(code === 0 && r.out.includes('applied=1'), `the app ended with ${code}; the launcher said ${r.out.trim()}`);
      assert(fs.readFileSync(path.join(box.app, `zz${suffix}`), 'utf8') === 'v2' && fs.readFileSync(path.join(box.app, 'part-1499.dll'), 'utf8') === 'v2 1499', 'the update is not whole');
    });
  }

  if (process.platform !== 'win32') {   // there a message box would wait for somebody
    test('an app that needs the machine\'s .NET is refused where there is none, and launcher.log says why', (box) => {
      const exe = put(withoutDotnet, box.root, 'MyApp');
      put(fake, box.app, 'MyApp');
      write(path.join(box.app, 'MyApp.runtimeconfig.json'), '{}');
      const r = spawnSync(exe, [], { encoding: 'utf8', cwd: box.root });
      assert(r.status === 3 && !fs.existsSync(path.join(box.app, 'args.txt')), `the launcher exited ${r.status}`);
      const log = fs.readFileSync(path.join(box.root, 'launcher.log'), 'utf8');
      assert(log.includes('needs the .NET'), `launcher.log gives no reason: ${JSON.stringify(log.trim())}`);
    });
  }
}

// Off Windows a file has to be allowed to run, and one can be replaced while it runs.
if (process.platform !== 'win32') {
  const mode = (file) => fs.statSync(file).mode & 0o777;

  test('a program the update replaces, and one it adds, can be run', (box) => {
    // A download has no permissions: the app was updated to files nobody could start.
    write(path.join(box.app, 'MyApp'), '#!/bin/sh\necho v1\n');
    fs.chmodSync(path.join(box.app, 'MyApp'), 0o755);
    write(path.join(box.release, 'MyApp'), '#!/bin/sh\necho v2\n');
    fs.mkdirSync(path.join(box.release, 'engine'));
    fs.writeFileSync(path.join(box.release, 'engine/MyApp-helper'), fs.readFileSync('/bin/true'));   // an ELF file, new in this release
    write(path.join(box.release, 'app.dll'), 'v2');
    stage(box);
    const r = apply(box);
    assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
    assert(execFileSync(path.join(box.app, 'MyApp'), { encoding: 'utf8' }) === 'v2\n', 'the replaced program is not the new one');
    execFileSync(path.join(box.app, 'engine/MyApp-helper'));   // throws when it may not be run
    assert((mode(path.join(box.app, 'app.dll')) & 0o111) === 0, 'a file that is no program was made one');
  });

  test('a program stays one where whoever staged it kept no permission', (box) => {
    // What an app on 0.25.0 or older stages, and an app that stages by itself.
    write(path.join(box.app, 'MyApp'), '#!/bin/sh\necho v1\n');
    fs.chmodSync(path.join(box.app, 'MyApp'), 0o755);
    write(path.join(box.release, 'MyApp'), '#!/bin/sh\necho v2\n');
    stage(box);
    fs.chmodSync(path.join(box.root, '.update/staged/MyApp'), 0o644);
    const r = apply(box);
    assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()}`);
    assert(execFileSync(path.join(box.app, 'MyApp'), { encoding: 'utf8' }) === 'v2\n', 'the replaced program is not the new one');
  });

  test('a program that still runs, and was not found, is replaced all the same', (box) => {
    // The kernel refuses to write over a program that runs (ETXTBSY). A second name for it, outside the tree, is how it goes unseen here.
    fs.copyFileSync('/bin/sleep', path.join(box.app, 'tool'));
    fs.linkSync(path.join(box.app, 'tool'), path.join(box.root, 'elsewhere'));
    const child = spawn(path.join(box.root, 'elsewhere'), ['60'], { stdio: 'ignore' });
    try {
      write(path.join(box.release, 'tool'), 'v2');
      stage(box);
      const r = apply(box);
      assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()} ${fs.readFileSync(path.join(box.root, 'launcher.log'), 'utf8').trim()}`);
      assert(fs.readFileSync(path.join(box.app, 'tool'), 'utf8') === 'v2', 'it was not replaced');
      assert(child.exitCode === null && child.signalCode === null, 'the program that ran was ended');
    } finally {
      child.kill();
    }
  });

  test('a process that has ended, and whose parent never collects it, does not hold the update', async (box) => {
    // A script that starts the app and then becomes something else (a session's window manager), a container with no init.
    fs.copyFileSync('/bin/sleep', path.join(box.app, 'tool'));
    const parent = spawn('/bin/sh', ['-c', '"$0" 60 & echo started; exec sleep 60', path.join(box.app, 'tool')], { stdio: ['ignore', 'pipe', 'ignore'] });
    try {
      await new Promise((resolve) => { parent.stdout.once('data', resolve); });
      write(path.join(box.release, 'app.dll'), 'v2');
      stage(box);
      const began = Date.now();
      const r = apply(box);
      assert(r.applied === '1', `expected applied=1, got: ${r.out.trim()} ${fs.readFileSync(path.join(box.root, 'launcher.log'), 'utf8').trim()}`);
      assert(Date.now() - began < 5000, `the apply waited ${Date.now() - began} ms for it`);
    } finally {
      parent.kill();
    }
  });

  test('an app that cannot be started is said, with the reason, and not passed over', (box) => {
    write(path.join(box.app, 'MyApp'), '#!/bin/sh\n');
    fs.chmodSync(path.join(box.app, 'MyApp'), 0o644);
    const r = spawnSync(box.exe, [], { encoding: 'utf8', cwd: box.root });
    assert(r.status === 4, `the launcher exited ${r.status}: ${r.stderr}`);
    const log = fs.readFileSync(path.join(box.root, 'launcher.log'), 'utf8');
    assert(/Could not start .*MyApp: \S/.test(log), `launcher.log gives no reason: ${JSON.stringify(log.trim())}`);
  });
}

// ── The startup screen (--screen) ───────────────────────────────────────────────────────────────────
// What the app is passed, that the screen is up before the app starts, the three ways it ends (the app closes it, the
// app exits, the timeout), and the frame the compositor draws. The stock launcher, built with no screen, passes nothing.

const screenAt = process.argv.indexOf('--screen');
const screenRoots = [];   // removed at the end: a fake app in "close" mode holds its exe a few seconds more
if (screenAt > 0) {
  const [screenLauncher, wideLauncher, fakeApp] = process.argv.slice(screenAt + 1, screenAt + 4);
  for (const [what, exe] of [['screen launcher', screenLauncher], ['wide launcher', wideLauncher], ['fake app', fakeApp]]) {
    if (!exe || !fs.existsSync(exe)) {
      console.error(`launcher-conformance: no ${what} at ${exe} — build with -DSHENORA_LAUNCHER_TESTS=ON.`);
      process.exit(2);
    }
  }
  const appName = process.platform === 'win32' ? 'MyApp.exe' : 'MyApp';   // the template's kAppExecutable

  /** A sandbox with `launcherExe` at its root and the fake app as the app. */
  const screenBox = (launcherExe) => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'shenora-screen-'));
    screenRoots.push(root);
    fs.mkdirSync(path.join(root, 'app'));
    const exe = path.join(root, path.basename(launcherExe));
    fs.copyFileSync(launcherExe, exe);
    fs.copyFileSync(fakeApp, path.join(root, 'app', appName));
    if (process.platform !== 'win32') {
      fs.chmodSync(exe, 0o755);
      fs.chmodSync(path.join(root, 'app', appName), 0o755);
    }
    return { root, exe, app: path.join(root, 'app') };
  };

  /** Run the launcher with the fake app in `mode`; resolve with how long the launcher ran, in ms. */
  const runScreen = (box, mode) => new Promise((resolve, reject) => {
    const started = Date.now();
    const child = spawn(box.exe, [], { cwd: box.root, env: { ...process.env, SHENORA_FAKE_APP: mode }, stdio: 'ignore' });
    const timer = setTimeout(() => { child.kill(); reject(new Error('the launcher did not exit within 20 s')); }, 20000);
    child.on('error', (e) => { clearTimeout(timer); reject(e); });
    child.on('exit', (code) => { clearTimeout(timer); resolve({ code, ms: Date.now() - started }); });
  });
  const read = (file) => (fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '');
  const argsOf = (box) => read(path.join(box.app, 'args.txt')).split(/\r?\n/).filter(Boolean);
  const until = async (ok, ms) => { for (let t = 0; t < ms && !ok(); t += 100) await new Promise((r) => setTimeout(r, 100)); };

  /** A launcher's frame, from --startup-screen-dump: w, h, then premultiplied 0xAARRGGBB, top row first. */
  const dump = (launcherExe, phase) => {
    const file = path.join(os.tmpdir(), `shenora-dump-${process.pid}-${path.basename(launcherExe)}.bin`);
    execFileSync(launcherExe, ['--startup-screen-dump', file, String(phase)]);
    const buf = fs.readFileSync(file);
    fs.rmSync(file, { force: true });
    const w = buf.readInt32LE(0), h = buf.readInt32LE(4);
    return { w, h, px: (x, y) => buf.readUInt32LE(8 + (y * w + x) * 4) };
  };
  const hex = (v) => '0x' + (v >>> 0).toString(16).padStart(8, '0');

  test('screen: the app is passed --startup-screen, the screen is up when it starts, and its close ends the launcher', async () => {
    const box = screenBox(screenLauncher);
    const { ms } = await runScreen(box, 'close');
    const args = argsOf(box);
    const at = args.indexOf('--startup-screen');
    assert(at >= 0 && /^\d+$/.test(args[at + 1] ?? ''), `no --startup-screen <id> in ${JSON.stringify(args)}`);
    assert(read(path.join(box.app, 'seen.txt')).includes('visible=1'), 'the screen was not visible when the app started');
    assert(ms < 2500, `the launcher ran ${ms} ms: its screen's close did not end it before the 3 s timeout`);
    assert(read(path.join(box.root, 'launcher.log')).includes('startup screen closed by the app'), 'launcher.log does not say the app closed it');
  });

  test('screen: an app that exits at once (a second launch handed over) ends it', async () => {
    const box = screenBox(screenLauncher);
    await runScreen(box, 'exit');   // Windows looks at each new program as it first starts: over a second for the two of them, measured
    const { ms } = await runScreen(box, 'exit');
    assert(ms < 2500, `the launcher outlived the app by ${ms} ms`);
  });

  test('screen: an app that never closes it is outlived only by the timeout', async () => {
    const box = screenBox(screenLauncher);
    try {
      const { ms } = await runScreen(box, 'stay');
      assert(ms >= 2800 && ms < 8000, `the launcher exited after ${ms} ms, not at its 3 s timeout`);
    } finally {
      fs.writeFileSync(path.join(box.app, 'stop.txt'), '');
    }
  });

  // X11 only: Windows cannot destroy another process's window, and its WM_DESTROY is handled anyway. Xlib's default
  // error handler EXITS the process, so a launcher that kept drawing to a destroyed window died, before or after
  // starting the app.
  if (process.platform !== 'win32') {
    test('screen: a window destroyed from outside ends the screen, not the launch', async () => {
      const box = screenBox(screenLauncher);
      const { code, ms } = await runScreen(box, 'destroy');
      assert(code === 0, `the launcher exited ${code} after its window was destroyed`);
      assert(ms < 2500, `the launcher ran ${ms} ms after its window was destroyed`);
      assert(/startup screen (closed|ended)/.test(read(path.join(box.root, 'launcher.log'))), 'launcher.log says nothing of the screen');
    });
  }

  // Beside the screen launcher, built by the same SHENORA_LAUNCHER_TESTS=ON build.
  const besideScreen = (name) => path.join(path.dirname(screenLauncher), name + (process.platform === 'win32' ? '.exe' : ''));
  const stripesLauncher = besideScreen('shenora-launcher-stripes');
  const corruptLauncher = besideScreen('shenora-launcher-corrupt');

  test('screen: a fractional shrink weighs each source pixel by how much of it a pixel covers', () => {
    // 3x1 red, green, blue into 2x1: the left pixel covers all of red and half of green, the right half of green and
    // all of blue, so 2:1 weights — not the 1:1 a whole-pixel box gives.
    const { w, h, px } = dump(stripesLauncher, 0);
    assert(w === 2 && h === 1, `frame ${w}x${h}`);
    assert(px(0, 0) === 0xffaa5500, `the left pixel ${hex(px(0, 0))}, not 0xffaa5500`);
    assert(px(1, 0) === 0xff0055aa, `the right pixel ${hex(px(1, 0))}, not 0xff0055aa`);
  });

  test('screen: a PNG that does not decode says why, and the app still starts with no argument', async () => {
    const box = screenBox(corruptLauncher);
    await runScreen(box, 'exit');
    const file = path.join(box.app, 'args.txt');
    await until(() => fs.existsSync(file), 5000);
    assert(fs.existsSync(file), 'the app never started');
    assert(!argsOf(box).includes('--startup-screen'), 'a launcher with no screen passed --startup-screen');
    const log = read(path.join(box.root, 'launcher.log'));
    assert(/would not decode: \S/.test(log), `launcher.log gives no reason: ${JSON.stringify(log.trim())}`);
  });

  if (process.platform !== 'win32') {
    test('screen: a killed X connection ends the screen, not the launch', async () => {
      const box = screenBox(screenLauncher);
      const { code, ms } = await runScreen(box, 'kill');
      assert(code === 0, `the launcher exited ${code} after its X connection was killed`);
      assert(ms < 2500, `the launcher ran ${ms} ms after its X connection was killed`);
    });
  }

  // Windows only: the launcher is a GUI-subsystem program, so in a terminal its stdout is no console at all — which the
  // pipes the apply cases read hide. The console host runs it as a shell does and reads the console back.
  if (process.platform === 'win32') {
    test('--apply-and-exit prints its line to the terminal it was started from', (box) => {
      const host = besideScreen('shenora-console-host');
      assert(fs.existsSync(host), `no console host at ${host} — build with -DSHENORA_LAUNCHER_TESTS=ON`);
      const out = path.join(box.root, 'console.txt');
      // Hidden, with no stdio: libuv then starts the host with a windowless console of its own, so a run from a
      // terminal never flips that terminal's screen. The host's own failures land in `out`, named.
      try {
        execFileSync(host, [out, box.exe, '--apply-and-exit'], { windowsHide: true, stdio: 'ignore' });
      } catch { /* reported from `out` below */ }
      const text = read(out);
      assert(/applied=0 attempted=0/.test(text), `the terminal showed ${JSON.stringify(text.trim())}`);
    });
  }

  test('screen: a launcher built with no screen passes no argument', async () => {
    const box = screenBox(launcher);
    await runScreen(box, 'exit');
    // The stock launcher does not wait for the app: give it a moment to write what it was passed.
    const file = path.join(box.app, 'args.txt');
    await until(() => fs.existsSync(file), 5000);
    assert(fs.existsSync(file), 'the app never started');
    assert(!argsOf(box).includes('--startup-screen'), 'the stock launcher passed --startup-screen');
  });

  test('screen: the frame — rounded corners, the background, the image centred, the bar', () => {
    const { w, h, px } = dump(screenLauncher, 0.5);
    assert(w === 200 && h === 100, `frame ${w}x${h}`);
    assert(px(0, 0) >>> 24 === 0, `a rounded corner is opaque: ${hex(px(0, 0))}`);
    assert(px(4, 50) === 0xff102030, `the background ${hex(px(4, 50))}`);
    assert(px(100, 50) === 0xff00ff00, `the image's centre ${hex(px(100, 50))}`);   // 100x100 green fits 100x100, centred
    assert(px(40, 50) === 0xff102030, `left of the image ${hex(px(40, 50))}`);
    assert(px(100, 99) === 0xffff0000, `the bar at phase 0.5 ${hex(px(100, 99))}`);
  });

  test('screen: a wide image keeps its aspect (square corners, no bar)', () => {
    const { px } = dump(wideLauncher, 0.5);
    assert(px(0, 0) === 0xff102030, `a square corner is not the background: ${hex(px(0, 0))}`);
    assert(px(100, 50) === 0xff0000ff, `the 4:1 image is not across the middle: ${hex(px(100, 50))}`);   // 200x50 at 200 wide
    assert(px(100, 10) === 0xff102030, `above the 4:1 image is not the background: ${hex(px(100, 10))}`);
    assert(px(100, 99) === 0xff102030, `a launcher with no bar drew one: ${hex(px(100, 99))}`);
  });
}

// ── Run ─────────────────────────────────────────────────────────────────────────────────────────────

console.log(`launcher : ${launcher}`);
console.log(`probe    : ${probe}\n`);
const option = (flag) => (process.argv.includes(flag) ? process.argv[process.argv.indexOf(flag) + 1] : undefined);
const [only, not] = [option('--only') ?? '', option('--not')];
const [part, parts] = (option('--part') ?? '1/1').split('/').map(Number);
const chosen = cases.filter(([name]) => name.includes(only) && !(not && name.includes(not))).filter((_, i) => i % parts === part - 1);
if (chosen.length === 0) { console.error(`launcher-conformance: no case is called ${JSON.stringify(only)}.`); process.exit(2); }
for (const [name, fn] of chosen) {
  const box = sandbox();
  try {
    await fn(box);
    console.log(`  ok    ${name}`);
  } catch (e) {
    failures++;
    console.error(`  FAIL  ${name}\n        ${e.message}`);
  } finally {
    try { fs.rmSync(box.root, { recursive: true, force: true }); } catch { /* best effort */ }
  }
}

// The screen cases' sandboxes, once their fake apps have let go of their executables.
for (let attempt = 0; attempt < 50 && screenRoots.length; attempt++) {
  for (const root of [...screenRoots]) {
    try { fs.rmSync(root, { recursive: true, force: true }); screenRoots.splice(screenRoots.indexOf(root), 1); } catch { /* still held */ }
  }
  if (screenRoots.length) await new Promise((r) => setTimeout(r, 200));
}

console.log(failures === 0
  ? `\nlauncher-conformance: ${chosen.length}${chosen.length < cases.length ? ` of ${cases.length}` : ''} case(s) PASSED against a prebuilt binary`
  : `\nlauncher-conformance: ${failures} of ${chosen.length} FAILED`);
process.exitCode = failures === 0 ? 0 : 1;
