// Can an app outside this repository take the next release? Packs the working tree under a version of its own, and moves a
// .NET + React app (tests/Shenora.Consumer) from the last release to those packages, as its owner would.
//
//   node devtools/dev.mjs consumer [webview2|chromium]     (both, unless one is named; off Windows there is only chromium)
//   node devtools/dev.mjs consumer --wsl                   (from Windows: the Chromium one on Linux)
//   node devtools/dev.mjs consumer new                     (another app, started from the guide: consumer-new.mjs)
//
// The packages are made in consumer-packages.mjs, chosen and read as `dev.mjs pack` does it (chromium-natives.mjs, packed.mjs): native halves of this tree where
// this machine builds them, bindings compiled from it, and what is another tree's or stood in for said by name.
//
// The app is one, on two shells: WinForms and WebView2 (`Shenora.Windows`), and the kit's Chromium (`Shenora.Chromium`, whose
// build/ lays the app out: CEF's launcher as the exe, the kit's shim, CEF beside them). Each shell's app is taken through:
//
//   1. the same files on the new packages: the compiler says what the CHANGELOG's `### Breaking` says, and nothing else;
//   2. migrated by upgrade.mjs, which has a step for every such entry, it builds;
//   3. upgraded where it is installed: the last release's launcher starts the app as it was, on the release it was written for;
//      that app stages the migrated one with the kit's updater and restarts through the launcher, and the new one, once used,
//      restarts itself. Three lives over one data folder, each reporting the facts its release promises, and what the browser
//      keeps for the page still there; then no process is left and the install is the release, file for file. The launcher is
//      the published one because an update never replaces it: every installed copy keeps the one it came with. On Linux that is one
//      built from the published sources with the app's name in it, as an adopter builds it, and the migrated app then takes a
//      second release, whose programs are new files with no permission to run, as a download or a build on Windows leaves them;
//   4. ended by others: closed by a person while it starts, by Windows with the session (what an installer's Restart Manager
//      sends too), launched again while it runs, and on WebView2 with its browser process gone; on Linux told to end by a signal,
//      as it starts and as it runs. It ends by itself, its stop hooks run, and it reports no failure where there is none. On
//      Chromium its own start fails too: it ends, and not with a success;
//   5. Chromium: as its users get it, `dotnet publish`ed with what the layout offers (a .NET of its own, folders, a startup
//      screen), it runs too;
//   6. Chromium: compiled for the other OSes, which takes their binding out of the package, and the package's targets asked for each
//      RID's native half. That is as far as one OS sees of another: nothing of it runs here;
//   7. the shell's sample, compiled on the packages twice: as that release had it, migrated the same way, and as it is now.
//
// NOT a release step: the packages stay in devtools/_build/consumer, no file of the tree changes (`pack` writes versions and
// clears the machine's NuGet cache of them), and the version sorts after the last release and before the next. It opens the
// app's window a dozen times, for a few seconds each, so it is not in `verify`. Third-party packages come from the machine's caches or
// the registries, and CEF from the machine's cache (`%LOCALAPPDATA%\Shenora\cef`, `~/.cache/shenora/cef`) or CEF's own builds.
//
// On Linux it runs on a display of its own (linux-display.sh, which says what it needs) and needs a C++ compiler (CC and CXX, as
// cef-native.mjs takes them), the X11 headers and what desktop-lifecycle.mjs lists. `--wsl` passes SHENORA_LINUX_NODE,
// SHENORA_LINUX_SYSROOT, SHENORA_X11_INCLUDE, CC and CXX on, each as it is there; on a drive WSL mounts, what is built and run goes
// under ~/.cache/shenora/consumer.
//
// ⚠ Run on Windows and on Linux in WSL (x64). What it knows of macOS (`here`, below) is written from the package's targets and has never
// run: the first run there is the measurement. Steps 3 and 4 are left out there, for the kit has no update launcher for macOS.
import { spawn, spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { facts, from, logged, steps } from '../../tests/Shenora.Consumer/upgrade.mjs';
import { describe, endAll, finished, leftBy, runApp } from './app-run.mjs';
import { repo } from './cef-cache.mjs';
import { required, targets } from './chromium-natives.mjs';
import { errorsOf, read, workFolder, workshop, write } from './consumer-packages.mjs';
import { packagesIn } from './packed.mjs';

/**
 * What the Chromium package's layout makes of an app on this OS:
 * - `app`: what a person starts, below the folder it was built or published into.
 * - `folders`: the root of a publish with ShenoraChromiumPublishFolders, which a macOS bundle has no use for.
 * - `half`: the kit's native half, below the folder it was built into.
 */
const here = {
  win32: { os: 'win', app: 'MyApp.exe', half: 'MyApp.dll', folders: ['chrome_elf.dll', 'engine', 'lib', 'MyApp.dll', 'MyApp.exe'] },
  linux: { os: 'linux', app: 'MyApp', half: 'MyApp-helper', folders: ['engine', 'lib', 'MyApp'] },
  darwin: { os: 'osx', app: 'bundle/MyApp.app/Contents/MacOS/MyApp', half: 'bundle/MyApp.app/Contents/Frameworks/MyApp Helper.app/Contents/MacOS/MyApp Helper' },
}[process.platform];
const rid = `${here?.os}-${process.arch}`;
if (!targets[rid]) {
  console.error(`consumer: the kit has no desktop shell for ${process.platform} on ${process.arch}.`);
  process.exit(2);
}

/**
 * - `kit`: the package the app references, and `sample` the repository's own app on it.
 * - `assembly`, `output`, `app`: the app's own assembly, the folder the SDK builds it into, and what is started there.
 * - `images`: what its processes are called on Windows, its browser's among them, and `host` what it tells its page it is.
 */
const shells = {
  ...(process.platform === 'win32' ? { webview2: { kit: 'Shenora.Windows', sample: 'Desktop',
    assembly: 'MyApp', output: 'debug', app: 'MyApp.exe', images: ['MyApp.exe', 'msedgewebview2.exe'], host: 'winforms' } } : {}),
  chromium: { kit: 'Shenora.Chromium', sample: 'Chromium',
    assembly: 'MyApp.App', output: `debug_${rid}`, app: here.app, images: ['MyApp.exe'], host: 'chromium' },
};

const [windows, linux] = ['win32', 'linux'].map((name) => process.platform === name);
const named = process.argv.slice(2).filter((arg) => arg !== '--wsl');
// The same driver somewhere else: in WSL, or on Linux under a display of its own.
const again = (command, args, env = process.env) => {
  const r = spawnSync(command, args, { stdio: 'inherit', env });
  if (r.error) console.error(`consumer: ${r.error.message}`);
  process.exit(r.status ?? 1);
};
if (process.argv.includes('--wsl')) {
  if (!windows || named.some((name) => name !== 'chromium')) {
    console.error('consumer: --wsl is for Windows, and runs the chromium app.');
    process.exit(2);
  }
  const passed = ['SHENORA_LINUX_SYSROOT', 'SHENORA_X11_INCLUDE', 'CC', 'CXX', process.env.WSLENV].filter(Boolean).join(':');
  again('wsl.exe', ['--cd', repo, '--', process.env.SHENORA_LINUX_NODE ?? 'node', 'devtools/scripts/consumer.mjs', 'chromium'], { ...process.env, WSLENV: passed });
}
if (named.some((name) => !Object.hasOwn(shells, name))) {
  console.error(`consumer: the shells here are ${Object.keys(shells).join(' and ')}; got ${named.join(' ')}.`);
  process.exit(2);
}
if (linux && process.env.SHENORA_LINUX_DISPLAY !== '1')
  again('bash', [path.join(repo, 'devtools', 'scripts', 'linux-display.sh'), process.execPath, fileURLToPath(import.meta.url), ...named]);
const asked = Object.keys(shells).filter((name) => named.length === 0 || named.includes(name));
const stepsOf = (shell) => steps.filter((step) => !step.shell || step.shell === shell);

// ── The scratch place, and the packages (consumer-packages.mjs).
const { version, at, env, failures, check, run, must, machinePackages, packNuGet, packNpm } = workshop(workFolder('consumer'), rid);
// What an app is started with: on Linux with the libraries Chromium needs and the machine lacks, where a sysroot has them.
const appEnv = linux && process.env.SHENORA_LINUX_SYSROOT ? { ...env, LD_LIBRARY_PATH: path.join(process.env.SHENORA_LINUX_SYSROOT, 'usr/lib/x86_64-linux-gnu') } : env;

// ── Every entry an app has to act on has a step.
const changelog = read(path.join(repo, 'CHANGELOG.md'));
const last = changelog.indexOf(`\n## ${from} `);
if (last < 0) throw new Error(`CHANGELOG.md has no section for ${from}, which upgrade.mjs starts from.`);
const breaking = [...changelog.slice(0, last).matchAll(/^### Breaking\n([\s\S]*?)(?=^##|(?![\s\S]))/gm)]
  .flatMap(([, body]) => body.split(/^- /m).slice(1)).map((entry) => entry.replace(/\s+/g, ' ').trim());
const untried = breaking.filter((entry) => !steps.some((step) => entry.includes(step.entry)));
const stale = steps.filter((step) => !breaking.some((entry) => entry.includes(step.entry)));
check(untried.length === 0 && stale.length === 0, `each of the ${breaking.length} Breaking entries since ${from} has a migration step, and each step an entry`,
  [...untried.map((entry) => `no step for: ${entry.slice(0, 110)}…`), ...stale.map((step) => `no entry says: ${step.entry}`)]);

// ── The apps.
const fixture = path.join(repo, 'tests', 'Shenora.Consumer');

function edit(folder, edits) {
  for (const { file, find, with: replacement } of edits ?? []) {
    const parts = read(path.join(folder, file)).split(find);
    if (parts.length !== 2) throw new Error(`upgrade.mjs: ${file} has ${JSON.stringify(find)} ${parts.length - 1} times, and a step needs it once.`);
    fs.writeFileSync(path.join(folder, file), parts.join(replacement));
  }
}

/** The app on one shell, in a folder of its own, as somebody else's project; its page's npm packages. */
function copyApp(folder, shell, client) {
  const winForms = ['Notes.csproj', 'Program.cs', 'MainForm.cs'];   // the Chromium app has its own of these in chromium/, or none
  for (const file of listed('tests/Shenora.Consumer')) {
    const [top, ...rest] = file.split('/');
    if (file === 'upgrade.mjs' || (shell === 'chromium' ? winForms.includes(file) : top === 'chromium')) continue;
    write(path.join(folder, top === 'chromium' ? rest.join('/') : file), read(path.join(fixture, file)));
  }
  const manifest = JSON.parse(read(path.join(folder, 'page', 'package.json')));
  manifest.dependencies['@shenora/react'] = client;
  write(path.join(folder, 'page', 'package.json'), JSON.stringify(manifest, null, 2));
  return manifest;
}

/** The files of a folder that are, or could be, committed. */
function listed(folder) {
  const r = spawnSync('git', ['ls-files', '-co', '--exclude-standard', '.'], { cwd: path.join(repo, folder), encoding: 'utf8' });
  if (r.status !== 0) throw new Error(r.stderr);
  return r.stdout.split('\n').filter((file) => file && fs.existsSync(path.join(repo, folder, file)));
}

const install = (name, folder) => must(run(`install-${name}`, 'npm install --no-audit --no-fund', [], { cwd: folder, shell: true }));
const buildPage = (name, folder) => run(`page-${name}`, 'npm run build', [], { cwd: path.join(folder, 'page'), shell: true });
const buildHost = (name, project, kit, ...more) => run(`host-${name}`, 'dotnet', ['build', project, `-p:ShenoraVersion=${kit}`, '--artifacts-path', at('out', name), '-v', 'minimal', '-nologo', ...more]);
// For what is not run: the Chromium package lays an app out in 400 MB, which the apps that run have tried.
const compileOnly = '-p:ShenoraChromiumLayout=false';
/** The Chromium app's project names win-x64, as the README's quickstart does. Another RID is asked for on the command line, as an
 * adopter building for another OS does. */
const forRid = (one) => (one === 'win-x64' ? [] : ['-r', one]);
const screen = `-p:ShenoraChromiumStartupScreen=${path.join(repo, 'src', 'Shenora.Launcher', 'tests', 'screen.png')}`;

/** Build the app's page and then the host that embeds it. */
async function buildApp(name, folder, shell, kit) {
  const { assembly, output, app, kit: id } = shells[shell];
  await must(buildPage(name, folder));
  await must(buildHost(name, path.join(folder, 'Notes.csproj'), kit, ...(shell === 'chromium' ? forRid(rid) : [])));
  const out = at('out', name, 'bin', 'Notes', output);
  const deps = read(path.join(out, `${assembly}.deps.json`));
  const kits = ['Shenora', id].filter((one) => deps.includes(`"${one}/${kit}"`));
  if (kits.length !== 2) throw new Error(`${name}: the build did not take Shenora and ${id} ${kit}.`);
  return path.join(out, app);
}

/** The migrated Chromium app as its users get it: with a .NET of its own, in folders, behind a startup screen. */
async function publishApp(name, folder) {
  const out = at('out', name, 'app');
  await must(run(`publish-${name}`, 'dotnet', ['publish', path.join(folder, 'Notes.csproj'), '--self-contained', ...forRid(rid), `-p:ShenoraVersion=${version}`,
    '-p:ShenoraChromiumPublishFolders=true', screen, '-o', out, '--artifacts-path', at('out', name, 'build'), '-v', 'minimal', '-nologo']));
  if (here.folders) {
    const root = fs.readdirSync(out).sort((a, b) => a.localeCompare(b));
    check(isDeepStrictEqual(root, here.folders), `${name}: the publish is ${here.folders.join(', ')}, and nothing else`, [root.join(', ')]);
  }
  return path.join(out, here.app);
}

/**
 * The migrated Chromium app for the OSes this is not: what a build there takes out of the package, seen from here. NuGet must pick that
 * OS's binding over the Windows one in lib/, and the package's targets must find each RID's native half, and its starter, where the
 * package put them. Nothing of it runs, and a native stood in for is found like a real one.
 */
async function lookElsewhere(folder) {
  const project = path.join(folder, 'Notes.csproj');
  const carried = packagesIn(at('feed')).find(({ id }) => id === 'Shenora.Chromium');
  const picks = { 'win-x64': 'lib', 'linux-x64': 'runtimes/linux/lib', 'osx-arm64': 'runtimes/osx/lib' };
  const others = Object.keys(picks).filter((one) => targets[one].os !== process.platform);
  const wrong = (await Promise.all(others.map(async (one) => {
    const name = `chromium-${one}`;
    const result = await buildHost(name, project, version, ...forRid(one), compileOnly, '-p:UseAppHost=false');
    if (!result.ok) return errorsOf(result).map((error) => `${one}: ${error}`).concat(`${one}: ${path.relative(repo, result.log)}`);
    const taken = fs.readFileSync(at('out', name, 'bin', 'Notes', `debug_${one}`, 'Shenora.Chromium.dll'));
    return taken.equals(carried.read(`${picks[one]}/net10.0/Shenora.Chromium.dll`)) ? [] : [`${one}: its build took a binding that is not ${picks[one]}'s`];
  }))).flat();
  check(wrong.length === 0, `chromium, for ${others.join(' and ')}: it compiles, on that OS's binding from the package`, wrong);

  const asking = await Promise.all(Object.keys(targets).map(async (one) => [one, await run(`natives-${one}`, 'dotnet', ['build', project, '--no-restore', '-t:_ShenoraChromiumCheck',
    `-p:RuntimeIdentifier=${one}`, `-p:ShenoraVersion=${version}`, screen, '--artifacts-path', at('out', 'chromium-migrated'), '-v', 'minimal', '-nologo'])]));
  check(asking.every(([, { ok }]) => ok), `chromium: the package's targets find the native half and the starter of ${asking.length} RIDs`, asking.flatMap(([one, result]) => errorsOf(result).map((error) => `${one}: ${error}`)));
}

/** What processes that should have gone are doing: one that is suspended never goes by itself, and a busy one does. */
function doing(pids) {
  if (!windows) return [];   // each one's state is in its line already
  const each = '"$($_.Id) started $($_.StartTime.ToString(\'HH:mm:ss.fff\')), $([int]$_.TotalProcessorTime.TotalMilliseconds) ms of CPU, its threads: $(($_.Threads | ForEach-Object { "$($_.ThreadState) $($_.WaitReason)" } | Group-Object | ForEach-Object { "$($_.Count) $($_.Name)" }) -join \', \')"';
  const r = spawnSync('powershell', ['-NoProfile', '-Command', `Get-Process -Id ${pids.join(',')} -ErrorAction SilentlyContinue | ForEach-Object { ${each} }`], { encoding: 'utf8' });
  return r.stdout.split(/\r?\n/).filter(Boolean);
}

const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

/** What an ended app has left behind, ended now and said: what it is, and what it is doing. Empty for nothing. */
async function leftovers(app) {
  // Long, for a machine this driver keeps busy itself: a child that was only waiting for a CPU to end on was there for 10 s.
  const left = await leftBy(app, 30_000);
  const said = left.length ? [...left.map(describe), `the app ended at ${new Date(app.ended).toLocaleTimeString('en-GB')}`, ...doing(left.map((p) => p.pid))] : [];
  if (left.length) endAll(app);
  finished(app);
  return said;
}

/** Start an app and wait for its end: the run, what it said, and what it left. */
async function runOnce(name, shell, exe, args, onLine = () => {}) {
  const folder = at('data', name);
  fs.mkdirSync(folder, { recursive: true });
  const lines = [];
  const begun = Date.now();
  const app = await runApp(exe, ['--app-root', folder, ...args], { env: appEnv, folder, name: shells[shell].images, seconds: 60, onLine: (line) => { lines.push(line); onLine(line); } });
  write(at('logs', `run-${name}.log`), lines.join('\n'));
  return { app, lines, left: await leftovers(app), seconds: ((app.ended - begun) / 1000).toFixed(1) };
}

/** Whether what one run of an app said is what was expected of it. `expected`: the page's facts, and under `host` how it was started. */
function judge(name, shell, exe, lines, expected, said) {
  const told = (prefix) => {
    const line = lines.find((one) => one.startsWith(`${prefix}{`));
    return line && JSON.parse(line.slice(prefix.length));
  };
  const report = told('CONSUMER: ');
  const found = { ...report };
  const host = told('CONSUMER: host ');
  if (host) found.host = { ...host, runtime: host.runtime.startsWith(path.dirname(exe)) ? "the app's own" : "the machine's" };
  const wanted = { shell: shells[shell].host, ...expected };
  const wrong = Object.keys({ ...wanted, ...found }).filter((key) => !isDeepStrictEqual(found[key], wanted[key]));
  check(report !== undefined && wrong.length === 0, `${name}: it reported the ${Object.keys(wanted).length} facts expected`,
    [...wrong.map((key) => `${key}: ${JSON.stringify(found[key])}, expected ${JSON.stringify(wanted[key])}`), ...(report ? [] : lines.slice(-8))]);
  if (said) check(lines.some((line) => line.includes(said)), `${name}: the host's log says ${said}`, lines.slice(-8));
  if (shell === 'chromium') check(!lines.some((line) => line.includes('sandbox is OFF')), `${name}: Chromium runs in its sandbox`, lines.filter((line) => line.includes('sandbox')));
}

/** Run an app until its page has used it and closed it, and compare what it reported. */
async function use(name, shell, exe, expected, said) {
  const { app, lines, left, seconds } = await runOnce(name, shell, exe, []);
  judge(name, shell, exe, lines, expected, said);
  check(app.code === 0, `${name}: closed by its page, it ended by itself (exit: ${app.code}, ${seconds} s)`, app.stuck.map(describe));
  check(left.length === 0, `${name}: no process of its data folder is left`, left);
}

// ── The app where it is installed.

const filesOf = (folder) => fs.readdirSync(folder, { recursive: true, withFileTypes: true }).filter((entry) => entry.isFile())
  .map((entry) => path.relative(folder, path.join(entry.parentPath, entry.name)).replace(/\\/g, '/')).filter((file) => file !== 'manifest.json');
const sha256 = (file) => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
/** What a release pipeline writes beside a build (docs/guides/file-updates.md). */
const manifestOf = (folder, name) => ({ version: name, files: filesOf(folder).map((file) => ({ path: file, size: fs.statSync(path.join(folder, file)).size, sha256: sha256(path.join(folder, file)) })) });

/** The launcher as it was published: the one an installed copy has, since it is outside what an update replaces. */
async function publishedLauncher() {
  write(at('launcher', 'launcher.csproj'), `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup>
  <ItemGroup><PackageDownload Include="Shenora.Launcher" Version="[${from}]" /></ItemGroup>
</Project>
`);
  await must(run('restore-launcher', 'dotnet', ['restore', at('launcher', 'launcher.csproj'), '--artifacts-path', at('launcher', 'out')]));
  const found = (...file) => [at('nuget'), machinePackages].map((packages) => path.join(packages, 'shenora.launcher', from, ...file)).find((one) => fs.existsSync(one))
    ?? (() => { throw new Error(`Shenora.Launcher ${from} has no ${file.join('/')}.`); })();
  if (windows) return found('runtimes', rid, 'native', 'shenora-launcher.exe');
  // An adopter's: that release's sources, with the name of the app in its main.cpp. The stock one of 0.25.0 starts app/MyApp.exe here too.
  const [source, main, launcher] = [found('launcher-src'), at('launcher', 'main.cpp'), at('launcher', 'launcher')];
  write(main, read(path.join(source, 'template', 'main.cpp')).replace('"MyApp.exe"', '"MyApp"'));
  const cxx = (process.env.CXX?.trim() || process.env.CC?.trim().replace(/\bcc\b/, 'c++').replace(/gcc\b/, 'g++') || 'g++').split(/\s+/);
  await must(run('build-launcher', cxx[0], [...cxx.slice(1), '-std=c++17', '-O2', '-w', '-s', `-I${path.join(source, 'include')}`, main,
    ...fs.readdirSync(path.join(source, 'src')).filter((file) => file.endsWith('.cpp')).map((file) => path.join(source, 'src', file)), '-ldl', '-lpthread', '-o', launcher]));
  return launcher;
}

/** A release of the same app whose programs are other files, and which has no permissions at all: a download has none. */
function releaseWithNewPrograms(app) {
  const [was, next] = [path.dirname(app), at('out', 'chromium-next')];
  const programs = ['MyApp', 'MyApp.App', 'MyApp-helper'];
  for (const file of filesOf(was)) {
    const target = path.join(next, file);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.copyFileSync(path.join(was, file), target);
    if (programs.includes(file)) fs.appendFileSync(target, '\n');   // after an ELF file's end, where nothing looks
    fs.chmodSync(target, 0o644);
  }
  return path.join(next, path.basename(app));
}

/**
 * From one release to the next and on, by the app itself: three processes, one after another, each with a log of its own. `first` is what
 * the app reports before the update: the facts of its release, and the kit it is on.
 */
async function upgradeInstalled(shell, old, migrated, launcher, name = `${shell}-installed`, first = { ...facts.both, ...facts.before, kit: from }) {
  const [root, was, release] = [at('installed', name), path.dirname(old), path.dirname(migrated)];
  const { kit, ...known } = first;
  const [app, logs] = [path.join(root, 'app'), path.join(root, 'logs')];
  const next = manifestOf(release, 'the migrated app');
  const same = new Map(next.files.map((file) => [file.path, file.sha256]));
  for (const file of filesOf(was)) {
    const [source, target] = [path.join(was, file), path.join(app, file)];
    fs.mkdirSync(path.dirname(target), { recursive: true });
    // CEF, 400 MB of it: the same in both releases, so no update writes it, and a link will do.
    if (fs.statSync(source).size > 1e6 && same.get(file) === sha256(source)) fs.linkSync(source, target);
    else fs.copyFileSync(source, target);
  }
  write(path.join(app, 'dropped.txt'), 'The new release does not have this.');
  write(path.join(app, 'manifest.json'), JSON.stringify(manifestOf(app, kit)));
  write(path.join(release, 'manifest.json'), JSON.stringify(next));
  const starts = path.join(root, `launcher${windows ? '.exe' : ''}`);
  fs.copyFileSync(launcher, starts);
  fs.mkdirSync(logs);

  const begun = Date.now();
  spawn(starts, ['--update-from', release], { env: { ...appEnv, CONSUMER_LOGS: logs }, stdio: 'ignore' }).on('error', () => {});
  const lives = () => fs.readdirSync(logs).sort().map((file) => read(path.join(logs, file)).split('\n'));
  // On Linux an app on 0.25.0 is ended by Chromium the moment the launcher tells it to, with none of its stop hooks run: that release's
  // defect, which nothing in a later one can mend. TODO with `from`: out, once the app starts from a later release.
  const cutShort = !windows && kit === '0.25.0';
  const finishedLife = (lines, i) => (cutShort && i === 0) || (lines.includes('CONSUMER: stopped') && lines.includes('CONSUMER: ended'));
  const over = () => { const all = lives(); return all.length >= 3 && all.every(finishedLife); };
  while (!over() && Date.now() - begun < 120_000) await wait(200);
  const all = lives();
  write(at('logs', `run-${name}.log`), all.map((lines) => lines.join('\n')).join('\n--- the next process\n'));
  const left = await leftovers({ folder: root, name: ['launcher.exe', ...shells[shell].images], ended: Date.now(), stuck: [] });

  const exe = path.join(app, path.basename(migrated));
  const host = { runtime: "the machine's", startupScreen: false };
  const is = { ...facts.both, ...facts.after };
  judge(`${name}, as it was on ${kit}`, shell, exe, all[0] ?? [], { ...known, launches: 1, host: { ...host, kit } });
  judge(`${name}, updated by the published launcher`, shell, exe, all[1] ?? [], { ...is, launches: 2, host: { ...host, kit: version } }, logged);
  judge(`${name}, restarted by itself`, shell, exe, all[2] ?? [], { ...is, launches: 3, host: { ...host, kit: version } }, logged);
  const unended = all.filter((lines, i) => !finishedLife(lines, i));
  check(all.length === 3 && unended.length === 0, `${name}: three processes, each stopped and ended by itself${cutShort ? `, but for the first, on ${kit}` : ''} (${((Date.now() - begun) / 1000).toFixed(1)} s)`,
    [`${all.length} of them`, ...unended.map((lines) => `one ended on: ${lines.at(-1) || lines.at(-2)}`)]);
  check(left.length === 0, `${name}: no process of the install is left`, left);
  const here = new Map(filesOf(app).map((file) => [file, sha256(path.join(app, file))]));
  const off = [...new Set([...here.keys(), ...same.keys()])].filter((file) => here.get(file) !== same.get(file));
  if (!windows) {
    const idle = ['MyApp', 'MyApp.App', 'MyApp-helper'].filter((program) => fs.existsSync(path.join(app, program)) && (fs.statSync(path.join(app, program)).mode & 0o111) !== 0o111);
    check(idle.length === 0, `${name}: each of its programs may be run`, idle);
  }
  check(off.length === 0 && !fs.existsSync(path.join(root, '.update')), `${name}: the install is the new release, file for file, and nothing waits to be applied`,
    [...off.slice(0, 8), ...(fs.existsSync(path.join(root, 'launcher.log')) ? read(path.join(root, 'launcher.log')).trim().split('\n').slice(-5) : ['the launcher logged nothing'])]);
}

/** What a person, Windows and a crash do to a running app (tests/Shenora.Consumer/Driven.cs does it, to the app's own windows). */
async function endedByOthers(shell, exe) {
  const failure = (lines) => lines.filter((line) => /^(warn|fail|crit): |did not open|Unhandled/.test(line));
  const gone = ({ app, left }) => app.code === 0 && left.length === 0;
  const account = ({ app, lines, left }) => [`exit: ${app.code}`, ...lines.slice(-8), ...app.stuck.map(describe), ...left];

  await Promise.all([
    shell === 'chromium' && (async () => {
      const failed = await runOnce(`${shell}-start-fails`, shell, exe, ['--start-fails']);
      // By itself: an exit code, or off Windows the signal .NET ends itself with. What runApp ended is said in words.
      check((typeof failed.app.code === 'number' ? failed.app.code !== 0 : failed.app.code === 'SIGABRT') && failed.left.length === 0,
        `${shell}: its own start fails, and it ends with a failure (exit: ${failed.app.code}, ${failed.seconds} s)`, account(failed));
    })(),
    (async () => {
      const closed = await runOnce(`${shell}-closed-at-once`, shell, exe, ['--closed-at-once']);
      check(gone(closed) && closed.lines.includes('CONSUMER: stopped') && !closed.lines.some((line) => line.startsWith('CONSUMER: {')) && failure(closed.lines).length === 0,
        `${shell}: ${windows ? 'closed by a person' : 'told to end'} while it starts, it ends, and says nothing failed (${closed.seconds} s)`, account(closed));
    })(),
    (async () => {
      const session = await runOnce(`${shell}-session-ends`, shell, exe, ['--quick', '--session-ends']);
      const [stopped, answered] = ['CONSUMER: stopped', "CONSUMER: told of the session's end"].map((line) => session.lines.lastIndexOf(line));
      // A signal is not answered: whoever sent it waits for the process.
      check(gone(session) && stopped >= 0 && (stopped < answered || !windows) && session.lines.includes('CONSUMER: ended'),
        windows ? `${shell}: ended with the Windows session, or by an installer, its stop hooks have run before it answers (${session.seconds} s)`
          : `${shell}: told to end by another program, its stop hooks run and it ends by itself (${session.seconds} s)`, account(session));
    })(),
    (async () => {
      let again;
      const args = ['--open', 'a note.txt'];
      const folder = at('data', `${shell}-launched-again`);
      const first = await runOnce(`${shell}-launched-again`, shell, exe, ['--quick', '--until-launched-again'], (line) => {
        // Once it shows its page: what a launch meets in an app that is only starting is SingleInstanceGuard's tests'.
        if (line.startsWith('CONSUMER: {')) again = runApp(exe, ['--app-root', folder, ...args], { env: appEnv, folder, name: shells[shell].images, seconds: 30, onLine: () => {} });
      });
      const second = await again;
      if (second) finished(second);
      check(gone(first) && second?.code === 0 && first.lines.some((line) => line.startsWith('CONSUMER: activated ') && line.endsWith(args.join(' '))),
        `${shell}: launched again, the running app hears it, with its arguments, and the second one goes`, [`the second: ${second?.code}`, ...account(first)]);
    })(),
    shell === 'webview2' && (async () => {
      const crash = await runOnce(`${shell}-browser-dies`, shell, exe, ['--quick', '--browser-dies']);
      const died = crash.lines.indexOf('CONSUMER: its browser process ended');
      check(gone(crash) && died >= 0 && crash.lines.slice(died).some((line) => line.startsWith('CONSUMER: {')),
        `${shell}: with its browser process gone, the app opens its page again and goes on (${crash.seconds} s)`, account(crash));
    })(),
  ]);
}

/** The samples as somebody else's projects: the kit by package, whose own build targets come with it. */
function samplesAsApps(folder) {
  for (const name of ['Logic', ...asked.map((shell) => shells[shell].sample)]) {
    const file = path.join(folder, 'samples', `Shenora.Sample.${name}`, `Shenora.Sample.${name}.csproj`);
    const text = read(file);
    const own = text.replace(/<ProjectReference Include="[^"]*\\src\\([\w.]+)\\[^"]*"(?: AdditionalProperties="[^"]*")? \/>/g, '<PackageReference Include="$1" Version="[$(ShenoraVersion)]" />')
      .replace(/<Import Project="[^"]*\\src\\[^"]*" \/>/g, '')
      .replace('<ManagePackageVersionsCentrally>true<', '<ManagePackageVersionsCentrally>false<');
    if (own === text || own.includes('\\src\\')) throw new Error(`${path.basename(file)}: its references to the kit are not where this looks.`);
    fs.writeFileSync(file, own);
  }
}

const samples = ['Logic', 'Web', ...asked.map((shell) => shells[shell].sample)].map((name) => `samples/Shenora.Sample.${name}`);
async function compileSamples(name, folder) {
  const types = run(`types-${name}`, process.execPath, [at('new', 'node_modules', 'typescript', 'bin', 'tsc'), '--noEmit', '-p', path.join(folder, 'samples', 'Shenora.Sample.Web')]);
  await Promise.all(asked.map(async (shell) => {
    const project = `Shenora.Sample.${shells[shell].sample}`;
    const results = await Promise.all([types, buildHost(`${shell}-${name}`, path.join(folder, 'samples', project, `${project}.csproj`), version, compileOnly)]);
    const errors = errorsOf(...results);
    check(results.every((r) => r.ok), `${shell}-${name}: the shell's sample and its page compile on the packages`,
      errors.length ? errors : results.filter((r) => !r.ok).map((r) => path.relative(repo, r.log)));
  }));
}

/** The untouched app on the new packages: the errors the CHANGELOG has, and no other. */
async function compileUntouched(shell) {
  const name = `${shell}-untouched`;
  const folder = at('new', name);
  const results = await Promise.all([buildHost(name, path.join(folder, 'Notes.csproj'), version, compileOnly), buildPage(name, folder)]);
  const errors = errorsOf(...results);
  const seen = stepsOf(shell).filter((step) => step.breaks);
  const unsaid = errors.filter((error) => !seen.some((step) => step.breaks.test(error)));
  const quiet = seen.filter((step) => !errors.some((error) => step.breaks.test(error)));
  const mute = errors.length === 0 ? results.filter((r) => !r.ok) : [];
  check(unsaid.length === 0 && quiet.length === 0 && mute.length === 0,
    `${name}, on the new packages: ${seen.length ? `the compiler says the ${seen.length} break(s) the CHANGELOG says it will, and nothing else` : 'it compiles, and the CHANGELOG has no break a compiler would see'}`,
    [...unsaid.map((error) => `not in the CHANGELOG: ${error}`), ...quiet.map((step) => `compiled after all: ${step.entry}`), ...mute.map((r) => `failed: ${path.relative(repo, r.log)}`)]);
}

/** Each shell's app at one side of the upgrade, built; one that does not build is said, and is not run. */
async function buildAll(state, what, folderOf, kit) {
  return Object.fromEntries(await Promise.all(asked.map(async (shell) => {
    const name = `${shell}-${state}`;
    try {
      const exe = await buildApp(name, folderOf(name), shell, kit);
      check(true, `${name}: ${what}`);
      return [shell, exe];
    } catch (error) {
      check(false, `${name}: ${what}`, [error.message]);
      return [shell, undefined];
    }
  })));
}

const started = Date.now();
console.log(`consumer: ${from} -> ${version} (${asked.join(', ')})`);

// ── The apps as they were. They need nothing of the tree, so they are built meanwhile.
const before = (async () => {
  const { dependencies, devDependencies } = asked.map((shell) => copyApp(at('before', `${shell}-before`), shell, from))[0];
  write(at('before', 'package.json'), JSON.stringify({ private: true, dependencies, devDependencies }, null, 2));
  await install('before', at('before'));
  const [built, launcher] = await Promise.all([
    buildAll('before', `the app as it was builds on ${from}`, (name) => at('before', name), from),
    windows || linux ? publishedLauncher() : undefined,
  ]);
  return { ...built, launcher };
})();
before.catch(() => {});   // awaited below, where it is said

try {
  // Shenora.Windows, the first of the two shells, has Shenora.Chromium under it.
  const packed = packNuGet([shells[asked[0]].kit], asked.includes('chromium'));
  packed.catch(() => {});   // awaited below, once the page's side is ready too
  const tarball = await packNpm('src/Shenora.React');

  // The new side's apps lie under one node_modules, so its packages are installed once.
  let manifest;
  for (const shell of asked) {
    manifest = copyApp(at('new', `${shell}-untouched`), shell, `file:${tarball}`);
    copyApp(at('new', `${shell}-migrated`), shell, `file:${tarball}`);
    for (const step of stepsOf(shell)) edit(at('new', `${shell}-migrated`), step.edits);
  }
  const { dependencies, devDependencies } = manifest;
  const sample = JSON.parse(read(path.join(repo, 'samples', 'Shenora.Sample.Web', 'package.json')));
  write(at('new', 'package.json'), JSON.stringify({ private: true, dependencies, devDependencies: { ...sample.devDependencies, ...devDependencies } }, null, 2));

  const then = at('new', `sample-${from}`);
  const archive = spawnSync('git', ['archive', '--output', at('sample.tar'), `v${from}`, ...samples], { cwd: repo, encoding: 'utf8' });
  if (archive.status !== 0) throw new Error(`the samples of v${from}: ${archive.stderr}`);
  fs.mkdirSync(then, { recursive: true });
  // Windows' own tar there: Git's takes the drive letter for a host.
  const tar = process.platform === 'win32' ? path.join(process.env.SystemRoot, 'System32', 'tar.exe') : 'tar';
  const unpack = spawnSync(tar, ['-xf', at('sample.tar'), '-C', then], { encoding: 'utf8' });
  if (unpack.status !== 0) throw new Error(`the samples of v${from}: ${unpack.stderr ?? unpack.error?.message}`);
  edit(then, steps.flatMap((step) => step.sample ?? []).filter(({ file }) => samples.some((folder) => file.startsWith(`${folder}/`))));
  samplesAsApps(then);
  const now = at('new', 'sample-now');
  for (const folder of samples) for (const file of listed(folder)) {
    fs.mkdirSync(path.dirname(path.join(now, folder, file)), { recursive: true });
    fs.copyFileSync(path.join(repo, folder, file), path.join(now, folder, file));
  }
  samplesAsApps(now);

  await Promise.all([packed, install('new', at('new'))]);
  const client = JSON.parse(read(at('new', 'node_modules', '@shenora', 'react', 'package.json'))).version;
  if (client !== version) throw new Error(`npm installed @shenora/react ${client}, not ${version}.`);

  // ── 1, 2 and 7, at once.
  const compiled = Promise.all([...asked.map(compileUntouched), compileSamples(`sample-${from}`, then), compileSamples('sample-now', now)]);
  const [old, migrated] = await Promise.all([before, buildAll('migrated', 'the migrated app builds on the new packages', (name) => at('new', name), version)]);
  await compiled;

  // ── The runs, at once. An app's processes are known by its data folder, so no folder's path may begin another's.
  const is = { ...facts.both, ...facts.after, launches: 1 };
  const next = linux && migrated.chromium && releaseWithNewPrograms(migrated.chromium);   // before an update writes its manifest beside the other
  await Promise.all([
    ...asked.filter((shell) => old[shell] && migrated[shell]).flatMap((shell) => (old.launcher
      ? [upgradeInstalled(shell, old[shell], migrated[shell], old.launcher), endedByOthers(shell, migrated[shell]),
        linux && upgradeInstalled(shell, migrated[shell], next, old.launcher, `${shell}-next`, { ...facts.both, ...facts.after, kit: version })]
      : [use(`${shell}-before`, shell, old[shell], { ...facts.both, ...facts.before, launches: 1, host: { runtime: "the machine's", startupScreen: false, kit: from } }),
        use(`${shell}-migrated`, shell, migrated[shell], { ...is, host: { runtime: "the machine's", startupScreen: false, kit: version } }, logged)])),
    migrated.chromium && lookElsewhere(at('new', 'chromium-migrated')),
    migrated.chromium && (async () => {
      const [half] = required().filter((one) => one.native && one.rid === rid);
      const same = fs.readFileSync(at('out', 'chromium-migrated', 'bin', 'Notes', shells.chromium.output, here.half)).equals(fs.readFileSync(at('shim', half.file)));
      check(same, "chromium-migrated: the layout has the kit's native half the package was given");
      const exe = await publishApp('chromium-published', at('new', 'chromium-migrated'))
        .catch((error) => { check(false, 'chromium-published: the migrated app publishes', [error.message]); });
      const host = { runtime: "the app's own", startupScreen: true, kit: version };
      if (exe) await use('chromium-published', 'chromium', exe, { ...is, host }, logged);
    })(),
  ]);
} catch (error) {
  check(false, error.message);
}

console.log(`\nlogs: ${at('logs')} (${Math.round((Date.now() - started) / 1000)} s)`);
console.log(failures.length === 0 ? 'CONSUMER: RESULT PASS' : `CONSUMER: RESULT FAIL (${failures.length})`);
process.exitCode = failures.length === 0 ? 0 : 1;
