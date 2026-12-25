// Do the desktop samples' stream pane and stop panel survive what a person does while a browser starts, on the real engines?
// Builds each sample with its packaged page, runs its lifecycle probe (samples/Shenora.Sample.Logic/LifecycleSteps.cs, one list
// of steps for both) and looks for processes left behind. About a minute each, the build included.
//
//   node devtools/dev.mjs desktop-lifecycle [webview2|chromium] [--no-build] [--exe <path>] [--limit <seconds>] [-- <app arguments…>]
//   node devtools/dev.mjs desktop-lifecycle --wsl        from Windows: the Chromium sample on Linux
//   node devtools/dev.mjs desktop-lifecycle --check      this driver on an app that misbehaves (desktop-lifecycle-check.mjs)
//
//   1. at once, each on a new data folder: `stops` (stop and start at different points of a browser's start and of the last
//      one's end) and `documents` (a reload, a renderer or a browser process that dies, the stop panel); each then closes the
//      window while a stream starts;
//   2. `again`: the profiles `stops` left, in a new process, and the window closed over a running stream and a slow request.
// After each the app must have ended by itself, soon, and no process of its data folder may be left.
//
// The data folders are new every time and removed after a pass. It opens the samples' windows but takes no input: the clicks and
// the F5 are the app's own, sent to itself, so it also runs on a desktop nobody looks at. NOT in `verify`, for the windows and
// the CEF layout. `--exe` runs a build made elsewhere (an executable, a Mac's .app, or a Node script standing in for one), which is
// how an older sample is measured with the same steps (webview2 unless `chromium` is named; off Windows there is only chromium).
//
// Where it runs, besides Windows:
// - Linux: on an X display of its own that nobody sees (linux-display.sh, which says what it needs), or with `--on-desktop` on the
//   one the terminal is on. Needs the kit's helper (`dev.mjs cef-native --rid linux-x64`). `--wsl` runs exactly this from Windows,
//   where the page is built; SHENORA_LINUX_NODE names WSL's node where it is not on the PATH.
// - macOS: on the desktop, from Terminal in the login session (over ssh, through `dev.mjs mac gui`). Needs the helper as well. Never
//   run there yet: `--check` first says whether the driver itself works on that machine.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, endAll, finished, leftBy, processesOf, runApp } from './app-run.mjs';
import { repo } from './cef-cache.mjs';

const [windows, mac, linux] = ['win32', 'darwin', 'linux'].map((name) => process.platform === name);
const stop = (why) => { console.error(`desktop-lifecycle: ${why}`); process.exit(2); };
if (!windows && !mac && !linux) stop(`no sample runs on ${process.platform}.`);

const dashes = process.argv.indexOf('--');
const args = process.argv.slice(2, dashes < 0 ? undefined : dashes);
const appArgs = dashes < 0 ? [] : process.argv.slice(dashes + 1);
const names = ['webview2', 'chromium'];
const valued = ['--exe', '--limit'];
const unknown = args.filter((arg, i) => ![...names, ...valued, '--no-build', '--no-pages', '--wsl', '--on-desktop'].includes(arg) && !valued.includes(args[i - 1]));
if (unknown.length) stop(`what is ${unknown.join(' ')}? The app's own arguments go after a --.`);
const valueOf = (name) => (args.includes(name) ? args[args.indexOf(name) + 1] ?? stop(`${name} needs a value.`) : undefined);
if (!windows && args.includes('webview2')) stop('WebView2 is Windows\' own; only chromium runs here.');
if (!windows && args.includes('--wsl')) stop('--wsl is for Windows; here, leave it out.');
const limit = Number(valueOf('--limit') ?? 100);   // seconds a run may take, `again` 40 % of it
if (!(limit > 0)) stop('--limit is a number of seconds.');

// A drive WSL mounts (9p) is no place for the app: Chromium cannot map its cache's index there, so a second run on a data folder
// never showed its page, and a start reads CEF's hundreds of MB through it. The build and the data folders then go beside the kit's
// CEF cache in the home folder, away from Windows' own build of the same tree; the logs stay in the repository.
const mounted = linux && fs.statfsSync(repo).type === 0x01021997;
const inRepo = path.join(repo, 'devtools', '_build', 'desktop-lifecycle');
const artifacts = mounted ? path.join(homedir(), '.cache', 'shenora', 'desktop-lifecycle') : inRepo;
const rid = `${windows ? 'win' : mac ? 'osx' : 'linux'}-${process.arch}`;
const sample = (name, page, output, processes, build = [], args = []) => ({
  project: path.join(repo, 'samples', name, `${name}.csproj`), page, processes, build, args,
  exe: path.join(artifacts, 'bin', name, output, ...(mac ? ['bundle', `${name}.app`] : [`${name}${windows ? '.exe' : ''}`])),
});
const shells = {
  webview2: sample('Shenora.Sample.Desktop', 'build', 'debug', 'msedgewebview2.exe'),
  // CEF's processes are the app's own exe. Two of its windows open at once, and Chromium hides a page another window covers:
  // it then takes no input, and the clicks were lost (measured on Windows: `visibilityState` was `hidden`). So it is told not to
  // look; the Mac's switch is Chromium's own for its tests and has not been tried here. An X server covers nothing.
  // And it drops the input to a page whose first frame is not out yet, where nobody could have aimed at anything: the probe clicks as
  // soon as the page says it is ready, and that click was lost in 11 of 37 starts on Linux, and in none of 37 with this switch.
  chromium: sample('Shenora.Sample.Chromium', 'build:chromium', `debug_${rid}`, 'Shenora.Sample.Chromium.exe', ['-r', rid],
    ['--allow-pre-commit-input', ...(windows ? ['--disable-features=CalculateNativeWinOcclusion'] : mac ? ['--disable-backgrounding-occluded-windows'] : [])]),
};
const given = args.includes('--exe') ? path.resolve(valueOf('--exe')) : undefined;
const standIn = given?.endsWith('.mjs') ?? false;   // no app, so nothing an app needs
const named = names.filter((name) => args.includes(name));
const wanted = named.length ? named : !windows || args.includes('--wsl') ? ['chromium'] : given ? ['webview2'] : names;
if (args.includes('--wsl') && (given || wanted.includes('webview2'))) stop('--wsl runs the Chromium sample it builds there.');

// Linux: under a display of its own, looked for before a build that takes minutes. The build is made outside it.
const display = linux && !standIn && !args.includes('--on-desktop') && process.env.SHENORA_LINUX_DISPLAY !== '1'
  ? path.join(repo, 'devtools', 'scripts', 'linux-display.sh') : undefined;
if (display && spawnSync('bash', [display, 'true'], { stdio: 'inherit' }).status !== 0) stop('there is no display to run on (above).');

// A .NET under the home folder goes first, as in linux-tests.sh. The app's own launcher finds that one by DOTNET_ROOT alone.
const ownDotnet = !windows && fs.existsSync(path.join(homedir(), '.dotnet', 'dotnet')) ? path.join(homedir(), '.dotnet') : undefined;

if (!given && !args.includes('--no-build')) {
  // The page is embedded, so it is built first or the run is about whatever bundle was on disk (dev.mjs `sample`).
  const pages = args.includes('--no-pages') ? []
    : [['src/Shenora.React', 'build'], ...wanted.map((name) => ['samples/Shenora.Sample.Web', shells[name].page])];
  for (const [dir, script] of pages) {
    if (spawnSync(`npm run ${script}`, { cwd: path.join(repo, dir), shell: true, stdio: 'inherit' }).status !== 0) {
      console.error(`desktop-lifecycle: ${dir} did not build (its packages come from \`npm ci\` there).`);
      process.exit(1);
    }
  }
  for (const name of args.includes('--wsl') ? [] : wanted) {
    const build = ['build', shells[name].project, ...shells[name].build, '-v', 'minimal', '--artifacts-path', artifacts,
      ...(windows ? [] : ['--disable-build-servers'])];   // nothing of the build is left running on somebody's machine
    if (spawnSync(ownDotnet ? path.join(ownDotnet, 'dotnet') : 'dotnet', build, { stdio: 'inherit' }).status !== 0) {
      console.error(`desktop-lifecycle: the ${name} sample did not build${name === 'chromium' ? ` (its ${windows ? 'shim' : 'helper'} comes from \`dev.mjs cef-native${windows ? '' : ` --rid ${rid}`}\`)` : ''}.`);
      process.exit(1);
    }
  }
}

// The same driver somewhere else, with what is built: in WSL, or under the display.
const again = (command, before, options) => {
  const r = spawnSync(command, [...before, ...args.filter((arg) => arg !== '--wsl'), ...options, ...(appArgs.length ? ['--', ...appArgs] : [])], {
    stdio: 'inherit',
    env: { ...process.env, WSLENV: ['SHENORA_LINUX_SYSROOT', process.env.WSLENV].filter(Boolean).join(':') },
  });
  if (r.error) stop(r.error.message);
  return r.status ?? 1;
};
if (args.includes('--wsl')) {
  const status = again('wsl.exe', ['--cd', repo, '--', process.env.SHENORA_LINUX_NODE ?? 'node', 'devtools/scripts/desktop-lifecycle.mjs'], ['--no-pages']);
  if (status === 127) console.error('desktop-lifecycle: WSL has no node on its PATH; name one with SHENORA_LINUX_NODE.');
  process.exit(status);
}
if (display) process.exit(again('bash', [display, process.execPath, fileURLToPath(import.meta.url)], ['--no-build']));

const kept = path.join(inRepo, mounted ? 'wsl' : '', given ? 'exe' : '');   // a run beside this one keeps its own
const runs = path.join(mounted ? artifacts : kept, `run-${Date.now()}-${process.pid}`);
const logs = standIn ? runs : kept;
fs.mkdirSync(logs, { recursive: true });

// What starts the app, and the environment of a packaged one: in development it would load the page from Vite.
const launch = (shell) => {
  const exe = given ?? shells[shell].exe;
  if (standIn) return [process.execPath, exe];
  return [exe.endsWith('.app') ? path.join(exe, 'Contents', 'MacOS', path.basename(exe, '.app')) : exe];
};
const packaged = { ...process.env };
delete packaged.ASPNETCORE_ENVIRONMENT;
delete packaged.DOTNET_ENVIRONMENT;
if (ownDotnet) packaged.DOTNET_ROOT ??= ownDotnet;
// The libraries Chromium needs and the machine lacks, from the sysroot linux-display.sh takes its Xvfb from.
if (linux && process.env.SHENORA_LINUX_SYSROOT) packaged.LD_LIBRARY_PATH = path.join(process.env.SHENORA_LINUX_SYSROOT, 'usr/lib/x86_64-linux-gnu');

if (linux && !standIn) {
  // Said by name here: the app itself says only that it could not load CEF.
  const cef = ['', 'engine'].map((folder) => path.join(path.dirname(launch('chromium')[0]), folder, 'libcef.so')).find((file) => fs.existsSync(file));
  const missing = cef ? [...(spawnSync('ldd', [cef], { env: packaged, encoding: 'utf8' }).stdout ?? '').matchAll(/^\s*(\S+) => not found/gm)] : [];
  if (missing.length) stop(`Chromium needs libraries this machine does not have: ${missing.map(([, name]) => name).join(', ')} (install them, or unpack them where SHENORA_LINUX_SYSROOT says).`);
}
if (mac && !standIn) {
  const session = spawnSync('launchctl', ['managername'], { encoding: 'utf8' }).stdout?.trim();
  if (session !== 'Aqua') console.log(`NOTE  this is not the Mac's login session (launchctl: ${session}). If no page opens, run it from Terminal, or over ssh through \`dev.mjs mac gui\`.`);
}
if (!standIn) console.log(`desktop-lifecycle: ${wanted.join(' and ')} on ${rid}, ${linux && process.env.SHENORA_LINUX_DISPLAY === '1' ? 'on a display of its own (Xvfb)' : 'on this desktop'}`);

// How long an app's own part of its end may take once its window was closed. The Chromium sample says when that is over: what
// comes after is CEF's shutdown, which is the machine's (0.2 s on an idle one, 14 s with every core taken, and the same with no
// session browser ever opened), so its time is said and not judged.
const exitLimit = 5_000;

const failures = [];

// A step about a stream that starts can find it started: a warm start takes under 100 ms on Linux. It then says nothing of the app,
// so it is no failure where the shell's other run met it, and one where none did (`passed`).
const tooLate = /^(.+?): not starting \d+ ms in: (?:waiting for the first frame|streaming )/;
const missed = [];
const passed = new Set();

async function run(shell, mode, folder, seconds) {
  fs.mkdirSync(path.join(runs, `${shell}-${folder}`), { recursive: true });
  // As the system names it, links followed: the app's processes are known by it.
  const root = fs.realpathSync(path.join(runs, `${shell}-${folder}`));
  // Said at its end, in one piece: two of these run at once.
  const said = [`\n--- ${shell}: ${mode} ---`];
  const check = (ok, what) => {
    said.push(`${ok ? 'PASS' : 'FAIL'}  ${what}`);
    if (!ok) failures.push(`${shell} ${mode}: ${what}`);
  };
  const lines = [];
  let closing = 0;
  let stopped = 0;
  let at = 'its start';
  const onLine = (line) => {
    lines.push(line);
    const step = /^LIFECYCLE: (\d+) (\w+) ?(.*)$/.exec(line);
    const late = step?.[2] === 'FAIL' && tooLate.exec(step[3]);
    if (late) {
      missed.push({ shell, mode, step: late[1] });
      said.push(`MISS  ${step[3]}`);
    } else if (step?.[2] === 'PASS' || step?.[2] === 'FAIL') check(step[2] === 'PASS', step[3]);
    if (step?.[2] === 'PASS') passed.add(`${shell} ${step[3].split(': ')[0]}`);
    if (step?.[2] === 'INFO') said.push(`      ${step[3]}`);
    else if (step?.[2] === 'BEGIN') at = step[3];
    else if (step?.[2] === 'CLOSE') closing = Number(step[1]);
    if (step?.[3] === 'the app has stopped') stopped = Number(step[1]);
  };
  const [command, ...before] = launch(shell);
  const app = await runApp(command, [...before, '--app-root', root, ...shells[shell].args, ...appArgs], {
    env: { ...packaged, SHENORA_SAMPLE_LIFECYCLE_PROBE: mode }, folder: root, name: standIn ? path.basename(process.execPath) : shells[shell].processes, seconds, onLine,
  });
  if (lines.length > 0) fs.writeFileSync(path.join(logs, `${shell}-${mode}.log`), lines.join('\n'));
  check(closing > 0, `the probe reached its end${closing > 0 ? '' : ` (it was at: ${at})`}`);
  check(app.code === 0, `the app ended by itself (${app.code === 0 ? `${app.ended - closing} ms after its window was closed` : `exit: ${app.code}`})`);
  for (const p of app.stuck) said.push(`      at the limit: ${describe(p)}`);
  // Chromium on a machine with no D-Bus says so dozens of times, and that is never why.
  if (app.code !== 0) for (const line of lines.filter((l) => l && !/^LIFECYCLE: |:ERROR:dbus\//.test(l)).slice(-8)) said.push(`      it said: ${line}`);
  const own = (stopped || app.ended) - closing;
  if (app.code === 0) check(own < exitLimit, `${stopped ? "all but CEF's own shutdown was over" : 'it ended'} within ${exitLimit / 1000} s of the close (${own} ms)`);

  try {
    const left = await leftBy(app, 10_000);
    check(left.length === 0, left.length === 0
      ? `no process of its data folder is left (looked until ${Date.now() - app.ended} ms after)`
      : `${left.length} processes are left 10 s after the app: ${left.map((p) => p.pid).join(', ')}`);
    for (const p of left) said.push(`      left: ${describe(p)}`);
    if (left.length > 0) {
      endAll(app);
      await new Promise((resolve) => setTimeout(resolve, 500));
      for (const p of processesOf(app)) said.push(`      and it could not be ended: ${describe(p)}`);
    }
  } catch (error) {
    check(false, error.message);   // unknown, which is not none
  }
  finished(app);
  if (mode === 'documents') {
    // The new document has to find the start still under way, or the step was the one before it.
    const begin = lines.findIndex((line) => line.includes('BEGIN reloaded while it starts'));
    const end = lines.findIndex((line, i) => i > begin && line.startsWith('LIFECYCLE: '));
    check(begin >= 0 && lines.slice(begin, end).some((line) => line.startsWith('Cancelled STREAM handling STREAM/START')),
      'the reload found the start under way, and the host cancelled it');
  }
  console.log(said.join('\n'));
}

// Interrupted, or thrown out of: what there is to look at is still said.
let keep = true;
process.on('exit', () => { if (keep) console.log(`the data folders are kept: ${runs}`); });

// One shell at a time: what they are timed by is the machine.
for (const shell of wanted) {
  await Promise.all([run(shell, 'stops', 'a', limit), run(shell, 'documents', 'b', limit)]);
  await run(shell, 'again', 'a', limit * 0.4);
}
for (const { shell, mode, step } of missed) {
  const met = passed.has(`${shell} ${step}`);
  console.log(`\n${met ? 'NOTE' : 'FAIL'}  ${shell} ${mode}: "${step}" came too late to say anything${met ? '; the other run met it' : ', and no other run met it: run it again'}`);
  if (!met) failures.push(`${shell} ${mode}: ${step}`);
}

console.log(`\nlogs: ${logs}${path.sep}{${wanted.join(',')}}-{stops,documents,again}.log`);
keep = failures.length > 0;
if (!keep) fs.rmSync(runs, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
console.log(failures.length === 0 ? 'DESKTOP LIFECYCLE: RESULT PASS' : `DESKTOP LIFECYCLE: RESULT FAIL (${failures.length})`);
process.exitCode = failures.length === 0 ? 0 : 1;
