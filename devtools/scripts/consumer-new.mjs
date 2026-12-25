// Can somebody start an app from the guide, on the next release? Takes docs/guides/new-app.md at its word: writes the files it shows
// into an empty folder, runs the commands it gives, on packages of the working tree, and uses the app that comes out.
//
//   node devtools/dev.mjs consumer new               everything this machine can build
//   node devtools/dev.mjs consumer new --no-phone    without Android and iOS: no workload, no Android SDK, no JDK
//   node devtools/dev.mjs consumer new --wsl         from Windows: on Linux, without the phones
//   node devtools/dev.mjs consumer new --packages <folder>   any of them on packages that are made already: what a run of release.yml
//                                                    left as its `packages` artifact, or what `dev.mjs candidate` keeps
//
// consumer.mjs is the other half: an app that exists, moved from the last release. Here nothing is kept in the repository beside the
// guide, so what is tried is what an adopter reads, and three packages are tried that nothing else outside the solution takes:
//
//   1. the files and the commands come out of the guide; a command this does not run is a failure, or the guide could grow one
//      nobody has tried;
//   2. the packages: the kit's desktop shells, `Shenora.Android`, `Shenora.iOS`, and both npm tarballs, `@shenora/cli` among them;
//   3. the page is built, and the CLI, installed from its tarball, puts it into the phone's app;
//   4. Android: the CLI builds the .apk, which must hold that page, its version stamp and both processors' native halves. iOS: the
//      app's code compiles on the package, and the package's build targets are in it. Off a Mac that is as far as an iOS app goes;
//   5. each desktop shell this OS has is built and used as a person would: a note typed and added, an empty one refused, the window
//      closed. For that alone something is added to the guide's files: a page script that types, a module that writes down what the
//      page then shows (`eyes`, below). They go into a copy of the app: the phone's is the guide's to the letter;
//   6. the same app is released by the guide's command, installed (the release folder, moved), and started by its launcher; it finds the
//      next release at its feed, a small web server here in the place of the guide's address, and the launcher puts it in place at the
//      next start. The first download is damaged on its way, and nothing of it is used;
//   7. the installed app is damaged. With a file gone and one that holds something else it starts, here without its launcher, as from a
//      taskbar pin, and the next start has them back. With its logic gone it starts no more, and the guide's way out is taken: app/
//      deleted, and the release unpacked over the rest;
//   8. a second install of it is never started by its launcher, as by a person who only has a pin or opens files with it: with an update
//      waiting and the app in use, what is opened next reaches it and nothing closes it; closed, three files opened at once
//      start the next release, put in place once by the launcher, with all three.
//
// Nothing runs on a phone or an emulator. It opens each desktop shell's window nine times for a few seconds, so it is not in `verify`,
// and it is no release step: the packages stay in devtools/_build/new.
//
// ⚠ Run on Windows, and on Linux in WSL (x64), where the Chromium app is the one shell; what it needs there is consumer.mjs's. Never on
// macOS.
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { describe, endAll, finished, leftBy, runApp } from './app-run.mjs';
import { repo } from './cef-cache.mjs';
import { targets } from './chromium-natives.mjs';
import { required as launcherFiles } from './launcher-natives.mjs';
import { sha256 } from './native-record.mjs';
import { errorsOf, read, workFolder, workshop, write } from './consumer-packages.mjs';
import { everyId, inspect, inspected } from './package-origin.mjs';
import { zipEntries, bytesOf } from './packed.mjs';

const windows = process.platform === 'win32';
const rid = `${{ win32: 'win', linux: 'linux', darwin: 'osx' }[process.platform]}-${process.arch}`;
const args = process.argv.slice(2).filter((arg) => arg !== '--wsl');
const madeAt = args.indexOf('--packages');
const made = madeAt < 0 ? undefined : path.resolve(args.splice(madeAt, 2)[1] ?? '');
if (made && (madeAt < 0 || !fs.existsSync(made) || !fs.statSync(made).isDirectory())) { console.error(`consumer new: there is no folder ${made}.`); process.exit(2); }
// A candidate has the guide beside its packages, and an app is made of what is handed over, not of what is here.
const besides = made && path.join(made, '..', 'new-app.md');
const guide = besides && fs.existsSync(besides) ? besides : path.join(repo, 'docs/guides/new-app.md');
if (windows && process.argv.includes('--wsl')) {
  const passed = ['SHENORA_LINUX_SYSROOT', 'SHENORA_X11_INCLUDE', 'CC', 'CXX', process.env.WSLENV].filter(Boolean).join(':');
  const there = made ? ['--packages', spawnSync('wsl.exe', ['wslpath', '-a', made.replace(/\\/g, '/')], { encoding: 'utf8' }).stdout.trim()] : [];
  const r = spawnSync('wsl.exe', ['--cd', repo, '--', process.env.SHENORA_LINUX_NODE ?? 'node', 'devtools/scripts/consumer-new.mjs', '--no-phone', ...there], { stdio: 'inherit', env: { ...process.env, WSLENV: passed } });
  process.exit(r.status ?? 1);
}
const phone = !args.includes('--no-phone');
if (!targets[rid] || args.some((arg) => arg !== '--no-phone')) {
  console.error(targets[rid] ? 'consumer new: the options are --no-phone, --wsl and --packages <folder>.' : `consumer new: the kit has no desktop shell for ${rid}.`);
  process.exit(2);
}
if (phone && !windows) {
  console.error('consumer new: with the phone it is written for Windows; pass --no-phone here.');
  process.exit(2);
}
if (process.platform === 'linux' && process.env.SHENORA_LINUX_DISPLAY !== '1') {
  const r = spawnSync('bash', [path.join(repo, 'devtools', 'scripts', 'linux-display.sh'), process.execPath, fileURLToPath(import.meta.url), ...args, ...(made ? ['--packages', made] : [])], { stdio: 'inherit' });
  process.exit(r.status ?? 1);
}

const exe = windows ? '.exe' : '';
/** Each desktop shell of the guide that runs here: the folder it is in, the command that builds it there, and what is started then; the
 * command that makes a release of it, where the kit has a launcher, and whose .NET that release runs on; where the shell's options begin. */
const desktops = [
  windows && { name: 'windows', command: 'dotnet run --project windows', app: 'windows/bin/Debug/net10.0-windows/MyApp.exe', images: ['MyApp.exe', 'msedgewebview2.exe'],
    options: 'new WindowsHostOptions {',
    release: 'dotnet build windows -t:ShenoraRelease -p:Version=1.0.0', runtime: "the machine's" },
  { name: 'chromium', command: 'dotnet build chromium', images: ['MyApp.exe'], options: 'new ChromiumHostOptions\n        {\n',
    release: 'dotnet build chromium -t:ShenoraRelease -p:Version=1.0.0 --self-contained', runtime: "the app's own",
    app: `chromium/bin/Debug/net10.0/${rid}/${{ win32: 'MyApp.exe', linux: 'MyApp', darwin: 'bundle/MyApp.app/Contents/MacOS/MyApp' }[process.platform]}` },
].filter(Boolean);

/** What is added to the guide's app to use it and to see what it shows, and where. */
const eyes = {
  'page/src/eyes.ts': `import { BaseModuleService } from '@shenora/react';

class Eyes extends BaseModuleService<{ REPORT: Record<string, unknown> }> {
  constructor() { super('EYES'); }
  report(facts: Record<string, unknown>): Promise<void> { return this.send('REPORT', { payload: facts }); }
}
const shown = (selector: string): string => document.querySelector(selector)?.textContent ?? '';
const input = (): HTMLInputElement => document.querySelector('input')!;
async function until(what: () => boolean): Promise<void> {
  for (const end = Date.now() + 10_000; !what() && Date.now() < end;) await new Promise((r) => setTimeout(r, 50));
}
async function add(title: string): Promise<void> {
  // As typing does it: React listens to the event, and keeps the element's own setter to itself.
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input(), title);
  input().dispatchEvent(new Event('input', { bubbles: true }));
  await new Promise((r) => setTimeout(r, 50));
  document.querySelector('button')!.click();
}
void (async () => {
  await until(() => shown('footer') !== '');
  const facts: Record<string, unknown> = { shell: shown('footer'), heading: shown('h1') };
  await add('bread');
  await until(() => shown('li') !== '' && input().value === '');
  await add(' ');
  await until(() => shown('[role=alert]') !== '');
  facts.notes = [...document.querySelectorAll('li')].map((item) => item.textContent);
  facts.refused = shown('[role=alert]');
  await new Eyes().report(facts);
})();
`,
  'logic/Eyes.cs': `using System.Diagnostics;
using System.Runtime.InteropServices;
using Shenora.Core.Ipc;

namespace MyApp;

public sealed class EyesModule : ModuleBase
{
    public override string ModuleName => "EYES";

    protected override Task<object?> RouteMessageAsync(IpcRequest request, IModuleContext context, CancellationToken cancellationToken)
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory().StartsWith(AppContext.BaseDirectory) ? "the app's own" : "the machine's";
        var seen = $"SEEN: {runtime}: {request.Payload?.GetRawText().ReplaceLineEndings(" ")}";
        Console.WriteLine(seen);
        // An app its launcher started has no output anybody reads.
        if (Environment.GetEnvironmentVariable("EYES_LOG") is { Length: > 0 } log) File.AppendAllLines(log, [seen]);
        _ = Task.Run(async () =>
        {
            // A person closes it some time after the next release has come.
            if (Environment.GetEnvironmentVariable("EYES_AWAIT") is { Length: > 0 } file)
                for (var i = 0; i < 300 && !File.Exists(file); i++) await Task.Delay(100);
            await Task.Delay(300);
            if (OperatingSystem.IsWindows()) Close();
            else Process.Start("kill", $"-TERM {Environment.ProcessId}");
        });
        return Task.FromResult<object?>(null);
    }

    /// <summary>What a launch was given: the app's own as it starts, and each later one it is handed.</summary>
    public static void Given(IEnumerable<string> arguments, string folder)
    {
        if (Environment.GetEnvironmentVariable("EYES_LOG") is { Length: > 0 } log)
            File.AppendAllLines(log, [$"GIVEN: {System.Text.Json.JsonSerializer.Serialize(new { arguments, folder })}"]);
    }

    // What the X of the title bar sends. By title: the process has other windows, and Process.MainWindowHandle may be one of them.
    private static void Close()
    {
        for (nint window = 0; (window = FindWindowExW(0, window, null, "My App")) != 0;)
        {
            GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId) PostMessageW(window, 0x0112, 0xF060, 0);
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string? type, string title);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint w, nint l);
}
`,
};
const eyesIn = [
  { file: 'page/src/main.tsx', find: "import { notes, type Note } from './notes';\n", add: "import './eyes';\n" },
  ...desktops.map(({ name }) => ({ file: `${name}/Program.cs`, find: 'builder.Services.AddIpcModule<NotesModule>();\n', add: `        builder.Services.AddIpcModule<EyesModule>();
        builder.OnStarting(_ => EyesModule.Given(Environment.GetCommandLineArgs()[1..], Environment.CurrentDirectory));
` })),
  ...desktops.map(({ name, options }) => ({ file: `${name}/Program.cs`, find: options,
    add: ' SingleInstance = new() { OnActivated = (_, launch) => EyesModule.Given(launch.Arguments, launch.WorkingDirectory) },' })),
];
const feed = 'https://example.com/myapp/';
/** The RIDs the kit has an update launcher for. */
const launchers = launcherFiles().map((one) => one.rid);

const { version, at, env, failures, check, run, must, packNuGet, packLauncher, packNpm, tarballOf } = workshop(workFolder('new'), rid, { made });
const app = (...parts) => at('MyApp', ...parts);
const page = (release, ...parts) => at('page', `${release}`, ...parts);   // the page with eyes, as the first release and the next have it
const used = (name, ...parts) => at('used', name, ...parts);   // each desktop shell's copy of the app, with eyes, to build at once
const ios = (...parts) => at('ios', ...parts);     // a copy of its own, for the two phones to build at once
const started = Date.now();
console.log(`consumer new: ${path.relative(repo, guide)} on ${version}${made ? `, as made: ${made}` : ''}`);

// ── The guide.
const text = read(guide);
const files = [...text.matchAll(/^\*\*`([^`]+)`\*\*\n\n```\w+\n([\s\S]*?)^```$/gm)].map(([, file, body]) => ({ file, body }));
const commands = [...text.matchAll(/^```bash\n([\s\S]*?)^```$/gm)].flatMap(([, body]) => body.trim().split('\n')).filter((line) => line !== 'cd page');
const untried = new Set(commands);
/** A command of the guide's, as it stands there, now that it is run. */
const said = (command) => {
  if (!commands.includes(command)) throw new Error(`${guide} does not say \`${command}\`, which this runs.`);
  untried.delete(command);
  return command;
};

/** Run a command of the guide's in a folder of the app. `as`: what it is here, where that differs. */
const follow = (name, command, folder, as = command) => {
  said(command);
  return must(run(name, as, [], { cwd: app(folder), shell: true }));
};

// The app is below the repository, whose own build files are not this app's.
write(at('Directory.Build.props'), '<Project />\n');
write(at('Directory.Build.targets'), '<Project />\n');
write(at('Directory.Packages.props'), '<Project />\n');

async function buildPhone() {
  const built = await follow('android', 'npx shenora android build --configuration Debug', 'page');
  const apk = /^shenora: (.+\.apk)\s*$/m.exec(built.out)?.[1];
  if (!apk) throw new Error('the CLI named no .apk.');
  const { buf, entries } = zipEntries(apk);
  const inside = (name) => { const entry = entries.find((one) => one.name === name); return entry && bytesOf(apk, buf, entry); };
  const page = fs.readdirSync(app('page/dist'), { recursive: true, withFileTypes: true }).filter((one) => one.isFile())
    .map((one) => path.relative(app('page/dist'), path.join(one.parentPath, one.name)).replace(/\\/g, '/'));
  const wrong = [
    ...page.filter((file) => !inside(`assets/wwwroot/${file}`)?.equals(fs.readFileSync(app('page/dist', file)))).map((file) => `it has no ${file}, or another one`),
    ...(inside('assets/wwwroot/shenora-pack.json') ? [] : ['it has no version stamp']),
    ...['arm64-v8a', 'x86_64'].filter((abi) => !entries.some((one) => one.name.startsWith(`lib/${abi}/`))).map((abi) => `it has nothing for ${abi}`),
  ];
  check(wrong.length === 0, `Android: the CLI builds an .apk with the page's ${page.length} files, its version and both processors' code (${(buf.length / 1e6).toFixed(0)} MB)`, wrong);

  // Each head takes its own shell of the kit, and no other's.
  const { targets: graph } = JSON.parse(read(app('phone/obj/project.assets.json')));
  const kits = Object.fromEntries(Object.entries(graph).filter(([name]) => !name.includes('/'))
    .map(([name, libraries]) => [/android|ios/.exec(name)?.[0], Object.keys(libraries).filter((one) => one.startsWith('Shenora')).sort()]));
  const expected = { android: [`Shenora.Android/${version}`, `Shenora/${version}`], ios: [`Shenora.iOS/${version}`, `Shenora/${version}`] };
  check(isDeepStrictEqual(kits, expected), 'each phone\'s app takes its own shell and Shenora, of this version', [JSON.stringify(kits)]);
}

/** An app bundle takes Xcode; the code of the app takes only the SDK's reference assemblies. */
async function compileIos() {
  const project = ios('phone', 'MyApp.Phone.csproj');
  const built = await run('ios', 'dotnet', ['build', project, '-f', 'net10.0-ios', '-p:_CanOutputAppBundle=false', '-v', 'minimal', '-nologo']);
  check(built.ok, 'iOS: the app\'s code compiles on the package', errorsOf(built).concat(path.relative(repo, built.log)));
  const asked = await run('ios-targets', 'dotnet', ['msbuild', project, '-p:TargetFramework=net10.0-ios', '-getProperty:ShenoraLiveActivityModule', '-nologo']);
  check(asked.out.trim() === 'ShenoraLiveActivity', 'iOS: the package\'s own build targets are in the app\'s build', [asked.out.trim() || 'they set nothing']);
}

/** Build a desktop shell's app, use it, and close it. */
async function useDesktop({ name, command, app: program, images }) {
  said(command);
  const built = await run(`host-${name}`, 'dotnet', ['build', name, '-v', 'minimal', '-nologo'], { cwd: used(name) });
  if (!check(built.ok, `${name}: it builds`, errorsOf(built).concat(path.relative(repo, built.log)))) return false;
  check(warningsOf(built).length === 0, `${name}: with no warning`, warningsOf(built));

  const folder = at('data', name);
  fs.mkdirSync(folder, { recursive: true });
  const { ran, left, lines, facts } = await runOnce(name, used(name, program), ['--app-root', folder], folder, images);
  check(isDeepStrictEqual(facts, expected(name, 1, "the machine's")), `${name}: a note typed in its window is listed, and an empty one refused`, [`it showed ${JSON.stringify(facts)}`, ...lines.slice(-8)]);
  check(ran.code === 0 && left.length === 0, `${name}: closed, it ends and leaves nothing (exit: ${ran.code})`, [...ran.stuck, ...left].map(describe));
  return true;
}

const warningsOf = (built) => [...new Set([...built.out.matchAll(/\bwarning (?:(\w+): |: )(.*?)(?: \[[^\]]*\])?\s*$/gm)].map(([, code, warning]) => `${code ?? ''} ${warning}`))];
const headings = { 1: 'Notes', 2: 'Notes, and more' };
const expected = (shell, release, runtime) => ({ runtime, shell, heading: headings[release], notes: ['bread'], refused: 'NOTE_EMPTY' });
/** What the eyes wrote in one line. */
const read1 = (line) => { const [, runtime, facts] = /^SEEN: ([^:]+): (.*)$/.exec(line ?? '') ?? []; return facts && { runtime, ...JSON.parse(facts) }; };
// What an app is started with: on Linux with the libraries Chromium needs and the machine lacks, where a sysroot has them.
const sysroot = process.env.SHENORA_LINUX_SYSROOT;
const appEnv = sysroot ? { ...env, LD_LIBRARY_PATH: path.join(sysroot, 'usr/lib/x86_64-linux-gnu') } : env;

/** Start an app itself, and wait for its end. */
async function runOnce(name, program, args, folder, images, more = {}) {
  const lines = [];
  const ran = await runApp(program, args, { env: { ...appEnv, ...more }, folder, name: images, seconds: 30, onLine: (line) => { lines.push(line); } });
  write(at('logs', `run-${name}.log`), lines.join('\n'));
  const left = await leftBy(ran, 30_000);
  if (left.length) endAll(ran);
  finished(ran);
  return { ran, left, lines, facts: read1(lines.find((line) => line.startsWith('SEEN: '))) };
}

// ── Releases of it.

/**
 * The guide's feed: each shell's release folder, below the shell's name. What was asked for is kept. A file in `damaged` arrives with its
 * first byte wrong, once; when the last of them has gone out, the file `damaged` has for it is written. So is the one `told` has for a
 * file, once that has gone out.
 */
async function serve() {
  const asked = [];
  const [damaged, told] = [new Map(), new Map()];
  const server = http.createServer((request, response) => {
    const file = decodeURIComponent(request.url.slice(1));
    const [name, ...rest] = file.split('/');
    asked.push(file);
    const from = rest.includes('..') ? undefined : used(name, name, 'bin', 'shenora-release', ...rest);
    if (!from || !fs.existsSync(from)) { response.writeHead(404).end(); return; }
    if (!damaged.has(file)) {
      const tell = told.get(file);
      told.delete(file);
      if (tell) response.on('finish', () => write(tell, ''));
      fs.createReadStream(from).pipe(response.writeHead(200));
      return;
    }
    const bytes = fs.readFileSync(from);
    bytes[0] ^= 0xff;
    const then = damaged.get(file);
    damaged.delete(file);
    response.writeHead(200).end(bytes, () => { if (![...damaged.values()].includes(then)) write(then, ''); });
  });
  await new Promise((resolve) => { server.listen(0, '127.0.0.1', resolve); });
  return { asked, damaged, told, address: `http://127.0.0.1:${server.address().port}/`, close: () => server.close() };
}

/** Make a release by the guide's command, or its like for the next one. Resolves with its folder, or undefined where it failed. */
async function release({ name, release: command }, number) {
  const made = await run(`release-${name}-${number}`, number === 1 ? said(command) : command.replace('1.0.0', '1.1.0'), [], { cwd: used(name), shell: true });
  const folder = used(name, name, 'bin', 'shenora-release', rid);
  const there = made.ok ? fs.readdirSync(folder).sort() : [];
  const ok = check(made.ok && isDeepStrictEqual(there, [`MyApp${exe}`, 'app'].sort()) && warningsOf(made).length === 0, `${name}: release ${number} is made by one command, with no warning`,
    [...errorsOf(made), ...warningsOf(made), there.join(', '), path.relative(repo, made.log)]);
  return ok ? folder : undefined;
}

/** Start the installed app as a person does, by its launcher, and wait until it is gone. `after`: a file it is closed after, for what is on its way. */
async function launched(name, root, images, after) {
  const log = at('logs', `installed-${name}.log`);
  const told = () => (fs.existsSync(log) ? read(log).split('\n').filter((line) => line.startsWith('SEEN: ')) : []);
  const before = told().length;
  // Off Windows there may be no .NET on the machine at all: an app with its own is started all the same.
  const { DOTNET_ROOT, ...bare } = appEnv;
  spawn(path.join(root, `MyApp${exe}`), [], { env: { ...bare, EYES_LOG: log, ...(after ? { EYES_AWAIT: after } : {}) }, stdio: 'ignore' }).on('error', () => {});
  for (const begun = Date.now(); told().length === before && Date.now() - begun < 60_000;) await new Promise((r) => setTimeout(r, 100));
  const run = { folder: root, name: images, ended: Date.now(), stuck: [] };
  const left = await leftBy(run, 45_000);   // the wait for the release is in it
  if (left.length) endAll(run);
  return { facts: read1(told()[before]), left };
}

const manifestOf = (root) => JSON.parse(read(path.join(root, 'app', 'manifest.json')));

/** From a first release to the next, and a start without the launcher. */
async function updateInstalled(desktop, served) {
  const { name, images, runtime } = desktop;
  const first = await release(desktop, 1);
  if (!first) return;
  const root = at('installed', name);
  fs.mkdirSync(path.dirname(root), { recursive: true });
  fs.renameSync(first, root);
  const pinnedRoot = at('installed', `${name}, pinned`);
  copyFolder(root, pinnedRoot);
  // The next one: another page, and a higher version.
  fs.rmSync(used(name, 'page', 'dist'), { recursive: true });
  copyFolder(page(2, 'page', 'dist'), used(name, 'page', 'dist'));
  const second = await release(desktop, 2);
  if (!second) return;
  const [was, next] = [manifestOf(root), manifestOf(second)];
  const had = new Map(was.files.map((file) => [file.path, file.sha256]));
  const differing = next.files.filter((file) => had.get(file.path) !== file.sha256).map((file) => file.path).sort();
  /** What it asked its feed for since the last time this was asked, by name. */
  let asks = 0;
  const askedFor = () => {
    const all = served.asked.filter((file) => file.startsWith(`${name}/`)).map((file) => file.slice(`${name}/${rid}/app/`.length));
    const since = all.slice(asks).sort();
    asks = all.length;
    return since;
  };
  const waits = path.join(root, '.update', 'ready.json');
  const log = () => (fs.existsSync(path.join(root, 'launcher.log')) ? read(path.join(root, 'launcher.log')).trim().split('\n').slice(-5) : ['the launcher logged nothing']);
  const whole = ['manifest.json'];
  /** A file that is there once the app has asked which release there is, for one that ends before it has says nothing of what it fetches. */
  let times = 0;
  const askedWhich = () => {
    const file = at('data', `${name}-asked-${times++}`);
    served.told.set(`${name}/${rid}/app/manifest.json`, file);
    return file;
  };
  /** Is it this release that starts, by the launcher, and does it end? */
  const starts = (seen, release) => isDeepStrictEqual(seen.facts, expected(name, release, runtime)) && seen.left.length === 0;
  const said = (seen, ...more) => [JSON.stringify(seen.facts), ...seen.left.map(describe), ...log(), ...more];

  // The first download arrives damaged.
  const gone = at('data', `${name}-damaged-download`);
  for (const file of differing) served.damaged.set(`${name}/${rid}/app/${file}`, gone);
  const bad = await launched(name, root, images, gone);
  check(starts(bad, 1), `${name}, installed: its launcher starts release 1.0.0, on ${runtime} .NET`, said(bad));
  const first1 = askedFor();
  check(isDeepStrictEqual(first1, ['manifest.json', ...differing].sort()) && !fs.existsSync(waits) && offIn(root, was).length === 0,
    `${name}, installed: of 1.1.0 it asks for the ${differing.length} of ${next.files.length} files that differ, which arrive damaged, and uses none`, [`asked for ${first1.join(', ')}`, `a stage waits: ${fs.existsSync(waits)}`, ...offIn(root, was)]);
  const one = await launched(name, root, images, waits);
  const again = askedFor();
  check(starts(one, 1) && isDeepStrictEqual(again, first1) && fs.existsSync(waits), `${name}, installed: the next start is 1.0.0 still, and fetches them again`, said(one, `asked for ${again.join(', ')}`));

  const two = await launched(name, root, images, askedWhich());
  check(starts(two, 2), `${name}, installed: the next start is release 1.1.0`, said(two));
  const after = askedFor();
  check(offIn(root, next).length === 0 && manifestOf(root).version === '1.1.0' && !fs.existsSync(path.join(root, '.update')) && isDeepStrictEqual(after, whole),
    `${name}, installed: the update is whole, and there is nothing more to fetch`, [...offIn(root, next), `asked for ${after.join(', ')}`]);

  // Damaged, and it still starts: here without its launcher.
  const [lost, changed] = next.files.map((file) => file.path).filter((file) => file.endsWith('.pdb')).slice(-2);
  fs.rmSync(path.join(root, 'app', lost));
  fs.writeFileSync(path.join(root, 'app', changed), Buffer.alloc(fs.statSync(path.join(root, 'app', changed)).size));
  const pinned = await runOnce(`${name}-pinned`, path.join(root, 'app', `MyApp${exe}`), [], root, images, { EYES_AWAIT: waits });
  const mending = askedFor();
  check(isDeepStrictEqual(pinned.facts, expected(name, 2, runtime)) && pinned.ran.code === 0 && pinned.left.length === 0 && fs.existsSync(path.join(root, 'data')) && !fs.existsSync(path.join(root, 'app', 'data'))
    && isDeepStrictEqual(mending, ['manifest.json', lost, changed].sort()) && fs.existsSync(waits),
  `${name}, damaged: started without its launcher it has the same data folder, and fetches the file that is gone and the one that holds something else`,
  [JSON.stringify(pinned.facts), `exit: ${pinned.ran.code}`, fs.readdirSync(root).join(', '), `asked for ${mending.join(', ')}`, ...pinned.lines.slice(-8), ...pinned.left.map(describe)]);
  const mended = await launched(name, root, images, askedWhich());
  const nothing = askedFor();
  check(starts(mended, 2) && offIn(root, next).length === 0 && isDeepStrictEqual(nothing, whole), `${name}, damaged: the next start has them back`, said(mended, ...offIn(root, next), `asked for ${nothing.join(', ')}`));

  // Damaged, and it starts no more.
  write(path.join(root, 'data', 'mine.txt'), 'kept');
  fs.rmSync(path.join(root, 'app', logicOf(root)));
  const broken = await fails(name, root, images);
  fs.rmSync(path.join(root, 'app'), { recursive: true });
  copyFolder(second, root);
  const back = await launched(name, root, images, askedWhich());
  check(broken && starts(back, 2) && offIn(root, next).length === 0 && read(path.join(root, 'data', 'mine.txt')) === 'kept' && isDeepStrictEqual(askedFor(), whole),
    `${name}, damaged: without its logic it does not start; its release, unpacked over what is left, does, and has its data`, said(back, `it did not start: ${broken}`, ...offIn(root, next)));

  await updatePinned(desktop, pinnedRoot, next);
}

/** The files of a release that an install does not have as the release has them. */
const offIn = (root, release) => release.files.filter((file) => { const at = path.join(root, 'app', file.path); return !fs.existsSync(at) || sha256(fs.readFileSync(at)) !== file.sha256; }).map((file) => file.path);

/** The assembly with the app's logic, which a Chromium app published into folders has in `lib/`. */
const logicOf = (root) => manifestOf(root).files.map((file) => file.path).find((file) => path.posix.basename(file) === 'MyApp.Logic.dll');

/** Start an app that cannot start, by its launcher. Resolves with whether it showed nothing and is gone. */
async function fails(name, root, images) {
  const log = at('logs', `installed-${name}.log`);
  const before = read(log);
  const { DOTNET_ROOT, ...bare } = appEnv;
  const launcher = spawn(path.join(root, `MyApp${exe}`), [], { env: { ...bare, EYES_LOG: log }, stdio: 'ignore' });
  await new Promise((resolve) => { launcher.on('exit', resolve).on('error', resolve); });
  const run = { folder: root, name: images, ended: Date.now(), stuck: [] };
  const left = await leftBy(run, 20_000);
  if (left.length) endAll(run);   // a message box, which a person would close
  return read(log) === before;
}

/** An install nobody ever starts by its launcher: from a taskbar pin, and by opening files with the app, which both start app/MyApp. */
async function updatePinned({ name, images, runtime }, root, next) {
  const log = at('logs', `pinned-${name}.log`);
  const lines = (kind) => (fs.existsSync(log) ? read(log).split('\n').filter((line) => line.startsWith(`${kind}: `)) : []);
  /** What each launch was given, without what the launcher adds; in an order of its own, for several at once arrive in any. */
  const given = (from) => lines('GIVEN').slice(from).map((line) => JSON.parse(line.slice(7))).map(({ arguments: all, folder }) => {
    const flag = all.indexOf('--app-root');
    return JSON.stringify([folder, ...(flag < 0 ? all : all.toSpliced(flag, 2))]);
  }).sort();
  const until = async (ok, seconds) => { for (const begun = Date.now(); !ok() && Date.now() - begun < seconds * 1000;) await new Promise((r) => setTimeout(r, 100)); return ok(); };
  const { DOTNET_ROOT, ...bare } = appEnv;
  /** Open the app with a file, from the folder the file is in. The app closes once `go` is there. */
  const open = (go, folder, ...files) => {
    const one = { code: undefined };
    fs.mkdirSync(folder, { recursive: true });
    one.ended = new Promise((resolve) => {
      spawn(path.join(root, 'app', `MyApp${exe}`), files, { cwd: folder, env: { ...bare, EYES_LOG: log, EYES_AWAIT: go }, stdio: 'ignore' })
        .on('exit', (code, signal) => { one.code = signal ?? code; resolve(); }).on('error', (error) => { one.code = error.message; resolve(); });
    });
    return one;
  };
  const waits = () => fs.existsSync(path.join(root, '.update', 'ready.json'));
  const launcherLog = () => (fs.existsSync(path.join(root, 'launcher.log')) ? read(path.join(root, 'launcher.log')) : '');
  const state = () => [`installed: ${manifestOf(root).version}, a stage waits: ${waits()}`, ...lines('GIVEN'), ...lines('SEEN'), ...launcherLog().trim().split('\n').slice(-8)];
  const gone = async () => {
    const run = { folder: root, name: images, ended: Date.now(), stuck: [] };
    const left = await leftBy(run, 30_000);
    if (left.length) endAll(run);
    return left;
  };

  // In use, with an update waiting, and opened once more.
  const [here, there] = [at('documents', name), at('documents', `${name}, 中文`)];
  // On Windows CEF's own launcher, which the app starts as, goes to the app's folder before anything of the kit's runs, update or none.
  const seenIn = (folder) => (windows && name === 'chromium' ? path.join(root, 'app') : folder);
  const [closeFirst, closeSecond] = [at('data', `${name}-close-1`), at('data', `${name}-close-2`)];
  const inUse = open(closeFirst, here, 'first.txt');
  await until(() => lines('SEEN').length === 1 && waits(), 60);
  const odd = ['--open', 'a "quoted" name.txt', '', 'ends\\', 'é 中文.txt'];
  const again = open(closeFirst, there, ...odd);
  await again.ended;
  await until(() => lines('GIVEN').length === 2, 15);
  check(isDeepStrictEqual(given(0), [JSON.stringify([seenIn(here), 'first.txt']), JSON.stringify([seenIn(there), ...odd])].sort()) && again.code === 0
    && inUse.code === undefined && waits() && manifestOf(root).version === '1.0.0' && launcherLog() === '',
  `${name}, pinned: in use with an update waiting, it is not closed, and is given what is opened next`, [`the first: ${inUse.code}, the next: ${again.code}`, ...state()]);
  write(closeFirst, '');
  await inUse.ended;
  const before = await gone();
  check(inUse.code === 0 && before.length === 0 && waits(), `${name}, pinned: a person closes it, and the update still waits`, [`exit: ${inUse.code}`, ...before.map(describe), ...state()]);

  // Three files opened together: three processes, and one update.
  const opened = ['one.txt', 'two and more.txt', 'three.txt'];
  const three = opened.map((file) => open(closeSecond, there, file));
  await until(() => lines('GIVEN').length >= 5 && lines('SEEN').length >= 2, 90);
  const shown = read1(lines('SEEN')[1]);
  check(isDeepStrictEqual(shown, expected(name, 2, runtime)), `${name}, pinned: the next start is release 1.1.0, by the launcher`, [JSON.stringify(shown), ...state()]);
  check(isDeepStrictEqual(given(2), opened.map((file) => JSON.stringify([seenIn(there), file])).sort()), `${name}, pinned: it has each of the 3 files opened together, and the folder it was opened from`, state());
  write(closeSecond, '');
  await Promise.all(three.map((one) => one.ended));
  const left = await gone();
  const off = offIn(root, next);
  check(off.length === 0 && !fs.existsSync(path.join(root, '.update')) && launcherLog().split('applied version').length === 2 && three.every((one) => one.code === 0) && left.length === 0,
    `${name}, pinned: the update was applied once, whole, and nothing is left running`, [...off, `exits: ${three.map((one) => one.code).join(', ')}`, ...left.map(describe), ...state()]);
}

function copyFolder(from, to) {
  for (const entry of fs.readdirSync(from, { recursive: true, withFileTypes: true }).filter((one) => one.isFile())) {
    const file = path.join(entry.parentPath, entry.name);
    const target = path.join(to, path.relative(from, file));
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.copyFileSync(file, target);
  }
}

try {
  if (files.length === 0 || commands.length === 0) throw new Error(`${guide}: no file or no command was found in it.`);
  // The guide's files, in as many folders as are built at once.
  let shown = 0;
  const put = (folder) => {
    shown = 0;
    for (const { file, body } of files) {
      write(folder(...file.split('/')), body.replace(/(<PackageReference Include="Shenora[^"]*" Version=")[^"]+"/g, (_, reference) => { shown++; return `${reference}${version}"`; }));
    }
  };
  const copies = [app, ios, ...[1, 2].map((release) => (...parts) => page(release, ...parts)), ...desktops.map(({ name }) => (...parts) => used(name, ...parts))];
  for (const folder of copies) put(folder);
  const loose = files.filter(({ file, body }) => file.endsWith('.csproj') && (body.match(/Include="Shenora/g) ?? []).length !== (body.match(/<PackageReference Include="Shenora[^"]*" Version="/g) ?? []).length);
  check(shown > 0 && loose.length === 0, `the guide has ${files.length} files, with ${shown} references to the kit`, loose.map(({ file }) => file));

  // The launcher's compiler has nothing in common with the other builds.
  const packed = made ? undefined : Promise.all([packNuGet([windows ? 'Shenora.Windows' : 'Shenora.Chromium', ...(phone ? ['Shenora.Android', 'Shenora.iOS'] : [])], true), packLauncher()]);
  packed?.catch(() => {});   // awaited below, once the page is ready too
  if (made) {
    // What keeps a set from being published is `pack --inspect`'s to say; what an app cannot do without is a whole one, of one version.
    const { wrong } = inspect(inspected([made]).files, { whole: true });
    const short = wrong.filter((line) => / is not there, and a release has it$|: lacks |versions are together|is there \d+ times/.test(line));
    check(short.length === 0, `the ${everyId().length} packages of a release are there, each of ${version} and with the files it names`, short);
  }
  const [client, cli] = made ? ['@shenora/react', '@shenora/cli'].map(tarballOf) : await Promise.all([packNpm('src/Shenora.React'), packNpm('src/Shenora.Cli')]);
  await follow('npm-client', 'npm install @shenora/react', 'page', `npm install --no-audit --no-fund "${client}"`);
  await follow('npm-cli', 'npm install -D @shenora/cli', 'page', `npm install --no-audit --no-fund -D "${cli}"`);
  await follow('page', 'npm run build', 'page');
  check(true, 'the page builds on the npm packages');
  await follow('copy', 'npx shenora copy', 'page');
  const bundle = 'phone/Resources/Raw/wwwroot';
  const stamp = JSON.parse(read(app(bundle, 'shenora-pack.json')));
  check(stamp.version === '1.0.0', 'the CLI, from its tarball, puts the page into the phone\'s app with its version', [JSON.stringify(stamp)]);
  write(ios(bundle, 'index.html'), read(app(bundle, 'index.html')));

  const served = await serve();
  const change = (file, find, put) => {
    const parts = read(file).split(find);
    if (parts.length !== 2) throw new Error(`${guide}: ${path.basename(file)} has ${JSON.stringify(find)} ${parts.length - 1} times, and this needs it once.`);
    write(file, parts.join(put));
  };
  const [inPage, inHost] = [eyesIn.filter(({ file }) => file.startsWith('page/')), eyesIn.filter(({ file }) => !file.startsWith('page/'))];
  for (const release of [1, 2]) {
    write(page(release, 'page/src/eyes.ts'), eyes['page/src/eyes.ts']);
    for (const { file, find, add } of inPage) change(page(release, file), find, find + add);
    fs.symlinkSync(app('page', 'node_modules'), page(release, 'page', 'node_modules'), 'junction');
  }
  change(page(2, 'page/src/main.tsx'), `<h1>${headings[1]}</h1>`, `<h1>${headings[2]}</h1>`);
  for (const { name } of desktops) {
    write(used(name, 'logic/Eyes.cs'), eyes['logic/Eyes.cs']);
    for (const { file, find, add } of inHost.filter(({ file }) => file.startsWith(`${name}/`))) change(used(name, file), find, find + add);
    change(used(name, 'logic/Updates.cs'), feed, `${served.address}${name}/`);
  }
  await Promise.all([packed, ...[1, 2].map((release) => must(run(`page-with-eyes-${release}`, 'npm run build', [], { cwd: page(release, 'page'), shell: true })))]);
  for (const { name } of desktops) copyFolder(page(1, 'page', 'dist'), used(name, 'page', 'dist'));

  await Promise.all([
    phone && buildPhone(),
    phone && compileIos(),
    ...desktops.map(async (desktop) => {
      if (await useDesktop(desktop) && launchers.includes(rid)) await updateInstalled(desktop, served);
    }),
  ]);
  served.close();
  const leftOut = [...(phone ? [] : ['npx shenora android build --configuration Debug']), ...(windows ? [] : commands.filter((command) => /^dotnet \w+ (--project )?windows\b/.test(command))),
    ...(launchers.includes(rid) ? [] : desktops.map((desktop) => desktop.release))].map(said);
  check(untried.size === 0, `each of the guide's ${commands.length} commands was run${leftOut.length ? `, but for: ${leftOut.join('; ')}` : ''}`, [...untried]);
} catch (error) {
  check(false, error.message);
}

if (!phone) console.log('NOTE  Android and iOS were left out.');
console.log(`\nlogs: ${at('logs')} (${Math.round((Date.now() - started) / 1000)} s)`);
console.log(failures.length === 0 ? 'CONSUMER NEW: RESULT PASS' : `CONSUMER NEW: RESULT FAIL (${failures.length})`);
process.exitCode = failures.length === 0 ? 0 : 1;
