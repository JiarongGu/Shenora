// Build the Chromium shell's native half (src/Shenora.Chromium/native) for one RID.
//
//   node devtools/dev.mjs cef-native                  → src/Shenora.Chromium/artifacts/runtimes/win-x64/native/shenora_chromium_shim.dll
//   node devtools/dev.mjs cef-native --rid win-arm64  → …/runtimes/win-arm64/native/…, cross-compiled from x64
//   node devtools/dev.mjs cef-native --rid osx-x64    → …/runtimes/osx-x64/native/shenora_chromium_helper, on a Mac
//   node devtools/dev.mjs cef-native --rid linux-x64  → …/runtimes/linux-x64/native/shenora_chromium_helper, on Linux
//   node devtools/dev.mjs cef-native --status         → what is staged, and whether it is this tree's; builds nothing
//
// That staging folder is what the package packs (gitignored, never committed, like the launcher's), and what
// the app-build targets fall back to for an app in this repo that references the project rather than the package.
// `built-from.json` beside each RID's natives records what they were built from, which is how `pack` and `consumer` tell them from
// another tree's (chromium-natives.mjs) and build again what this machine can; an app in this repo takes what is staged as it is.
// `--out <folder>` stages under another folder and leaves that one alone (consumer.mjs).
//
// Windows: the shim CEF's bootstrap.exe loads. It needs CMake (on PATH, or the copy Visual Studio ships), MSVC for
// the target (win-arm64 needs Visual Studio's "C++ ARM64 build tools" component), the pinned CEF build for the RID
// (downloaded and SHA-1-checked by cef-cache.mjs), and the .NET SDK's static nethost for the RID.
// macOS: the helper every CEF subprocess runs, built with clang against no headers, on a Mac, and the starter an app with a startup
// screen has as its bundle's executable (D103): Objective-C++ over AppKit and the launcher's pixel code, with Xcode's command line tools.
// Linux: the same helper's twin, built with gcc against no headers, on Linux (linux-arm64 cross-compiles with
// aarch64-linux-gnu-gcc from an x64 host), and the starter an app with a startup screen runs in front of its apphost (D103): C++ over
// the update launcher's own window and pixel code, so it needs a C++ compiler of the same family as CC and the X11 headers
// (libx11-dev, libxrandr-dev; SHENORA_X11_INCLUDE names another folder holding X11/Xlib.h).
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { distribution, fail, main, pin, project, repo, run } from './cef-cache.mjs';
import { inputsOf, machineOf, record, required, sourcesOf, staging, stateOf, targets } from './chromium-natives.mjs';

/** The macOS or Linux helper: one C file, no CEF headers; on macOS the oldest macOS CEF supports. */
function buildHelper(rid, os, arch) {
  const build = path.join(repo, 'devtools', '_build', 'cef-native', rid);
  fs.mkdirSync(build, { recursive: true });
  const binary = path.join(build, 'shenora_chromium_helper');
  const flags = ['-O2', '-Wall', '-Wextra', '-Werror', `-DCEF_API_VERSION=${pin.apiVersion}`, '-o', binary];
  const sources = sourcesOf(os).shenora_chromium_helper.map((file) => path.join(repo, file));
  const compile = os === 'darwin'
    ? run('clang', [...flags, '-arch', arch, '-mmacosx-version-min=12.0', ...sources])
    : run(...linuxCompiler(arch, [...flags, ...sources, '-ldl']));
  if (compile.status !== 0) fail(`build failed:\n${compile.stdout}${compile.stderr}`);
  return binary;
}

/**
 * The Linux C compiler and its arguments: `CC` when set, which may carry arguments of its own (`zig cc -target
 * x86_64-linux-gnu.2.28`, a compiler needing no root that also pins the oldest glibc the helper asks for), else gcc,
 * or the aarch64 cross gcc for linux-arm64 from an x64 host.
 */
function linuxCompiler(arch, args) {
  const cc = process.env.CC?.trim() || (arch === 'arm64' && process.arch !== 'arm64' ? 'aarch64-linux-gnu-gcc' : 'gcc');
  const [command, ...own] = cc.split(/\s+/);
  return [command, [...own, ...args]];
}

/** The C++ compiler that goes with the C one: zig's `c++` for `zig cc`, `g++` for gcc, `CXX` when set. */
function linuxCxx(arch) {
  const cc = linuxCompiler(arch, []).flat().join(' ');
  const [command, ...own] = (process.env.CXX?.trim() || cc.replace(/\bcc\b/, 'c++').replace(/gcc\b/, 'g++')).split(/\s+/);
  return [command, own];
}

/**
 * A folder with the X11 headers and nothing else, for the compiler to look in: SHENORA_X11_INCLUDE's, else the machine's. Never
 * /usr/include itself: `zig c++ -target …-gnu.2.28`, which the release builds with, leaves it out (it builds for a glibc of its own),
 * and given it whole would take the machine's glibc headers for that one's.
 */
function x11Include(build) {
  const headers = path.join(process.env.SHENORA_X11_INCLUDE ?? '/usr/include', 'X11');
  if (!fs.existsSync(path.join(headers, 'Xlib.h'))) return [];   // the compiler then says what is missing, and buildStarter where from
  const only = path.join(build, 'x11');
  fs.rmSync(only, { recursive: true, force: true });
  fs.mkdirSync(only, { recursive: true });
  fs.symlinkSync(headers, path.join(only, 'X11'));
  return [`-I${only}`];
}

/** A starter's sources, each with the warnings it is held to: stb_image is third-party code, and its warnings are not ours. */
const starterSources = (os) => sourcesOf(os).shenora_chromium_starter
  .map((file) => [path.join(repo, file), path.posix.basename(file) === 'png_stb.cpp' ? ['-w'] : ['-Wall', '-Wextra', '-Werror']]);

/** The Linux starter: starter_linux.cpp with the launcher's screen code, statically linked against the C++ runtime. */
function buildStarter(rid, arch) {
  const build = path.join(repo, 'devtools', '_build', 'cef-native', rid);
  const binary = path.join(build, 'shenora_chromium_starter');
  const launcher = path.join(project, '..', 'Shenora.Launcher');
  const [cxx, own] = linuxCxx(arch);
  const include = [`-I${path.join(launcher, 'include')}`, `-I${path.join(project, 'native')}`, ...x11Include(build)];
  const common = [...own, '-std=c++17', '-O2', '-DSHENORA_HAVE_X11=1', ...include];
  const objects = [];
  for (const [source, flags] of starterSources('linux')) {
    const object = path.join(build, `${path.basename(source)}.o`);
    const compile = run(cxx, [...common, ...flags, '-c', source, '-o', object]);
    if (compile.status !== 0)
      fail(`the starter's ${path.basename(source)} did not build (it needs the X11 headers: libx11-dev and libxrandr-dev, or SHENORA_X11_INCLUDE):
${compile.stdout}${compile.stderr}`);
    objects.push(object);
  }
  const link = run(cxx, [...own, '-s', '-o', binary, ...objects, '-ldl', '-lpthread']);   // no symbols: every app with a screen carries it
  if (link.status !== 0) fail(`the starter did not link:
${link.stdout}${link.stderr}`);
  return binary;
}

/** The macOS starter and its screen, one binary: starter_mac.mm and the AppKit panel over the launcher's pixel code. */
function buildMacStarter(rid, arch) {
  const build = path.join(repo, 'devtools', '_build', 'cef-native', rid);
  const binary = path.join(build, 'shenora_chromium_starter');
  const launcher = path.join(project, '..', 'Shenora.Launcher');
  const target = ['-arch', arch, '-mmacosx-version-min=12.0'];
  const common = [...target, '-std=c++17', '-O2', `-I${path.join(launcher, 'include')}`, `-I${path.join(project, 'native')}`];
  const objects = [];
  for (const [source, flags] of starterSources('darwin')) {
    const object = path.join(build, `${path.basename(source)}.o`);
    const compile = run('clang++', [...common, ...(source.endsWith('.mm') ? ['-fobjc-arc'] : []), ...flags, '-c', source, '-o', object]);
    if (compile.status !== 0) fail(`the starter's ${path.basename(source)} did not build:\n${compile.stdout}${compile.stderr}`);
    objects.push(object);
  }
  const frameworks = ['Foundation', 'AppKit', 'QuartzCore', 'CoreGraphics'].flatMap((name) => ['-framework', name]);
  const link = run('clang++', [...target, '-o', binary, ...objects, ...frameworks]);
  if (link.status !== 0) fail(`the starter did not link:\n${link.stdout}${link.stderr}`);
  return binary;
}

function cmake() {
  // A PROBE, so not `run()`: that throws when the command cannot start, which here just means "not on PATH".
  if (spawnSync('cmake', ['--version'], { stdio: 'ignore' }).status === 0) return 'cmake';
  for (const root of [process.env['ProgramFiles'], process.env['ProgramFiles(x86)']].filter(Boolean)) {
    const vs = path.join(root, 'Microsoft Visual Studio');
    if (!fs.existsSync(vs)) continue;
    for (const year of fs.readdirSync(vs))
      for (const edition of ['Community', 'Professional', 'Enterprise', 'BuildTools']) {
        const candidate = path.join(vs, year, edition, 'Common7', 'IDE', 'CommonExtensions', 'Microsoft', 'CMake', 'CMake', 'bin', 'cmake.exe');
        if (fs.existsSync(candidate)) return candidate;
      }
  }
  fail('CMake not found on PATH or in a Visual Studio install.');
}

/**
 * The static nethost for `rid`, at the newest runtime here of the .NET the kit targets, which is never the machine's newest: with
 * .NET 11 beside it that one went into the shim, and its host pack is one the repository's SDK (global.json, D108) cannot restore.
 * The SDK ships host packs for the Windows RIDs; one it lacks is restored into the NuGet cache.
 */
function nethostDir(rid) {
  const target = /<TargetFramework>net(\d+\.\d+)<\/TargetFramework>/.exec(fs.readFileSync(path.join(repo, 'src', 'Directory.Build.props'), 'utf8'))?.[1];
  if (!target) fail('src/Directory.Build.props names no <TargetFramework> this can read.');
  const version = run('dotnet', ['--list-runtimes']).stdout.split('\n')
    .map((l) => /^Microsoft\.NETCore\.App (\d+\.\d+\.\d+) /.exec(l)?.[1]).filter((one) => one?.startsWith(`${target}.`)).pop();
  if (!version) fail(`no Microsoft.NETCore.App ${target} runtime is installed.`);
  const inPacks = path.join(path.dirname(run('where', ['dotnet']).stdout.split(/\r?\n/)[0]), 'packs',
    `Microsoft.NETCore.App.Host.${rid}`, version, 'runtimes', rid, 'native');
  if (fs.existsSync(path.join(inPacks, 'libnethost.lib'))) return inPacks;

  const probe = path.join(repo, 'devtools', '_build', `nethost-${rid}`);
  fs.mkdirSync(probe, { recursive: true });
  fs.writeFileSync(path.join(probe, 'probe.csproj'), `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net${target}</TargetFramework>
    <RuntimeIdentifier>${rid}</RuntimeIdentifier>
    <RuntimeFrameworkVersion>${version}</RuntimeFrameworkVersion>
  </PropertyGroup>
</Project>
`);
  const restore = run('dotnet', ['restore', path.join(probe, 'probe.csproj')]);
  if (restore.status !== 0) fail(`restoring the ${rid} host pack failed:\n${restore.stdout}${restore.stderr}`);
  const packages = /global-packages:\s*(.+)/.exec(run('dotnet', ['nuget', 'locals', 'global-packages', '--list']).stdout)?.[1]?.trim();
  const inCache = packages && path.join(packages, `microsoft.netcore.app.host.${rid}`, version, 'runtimes', rid, 'native');
  if (!inCache || !fs.existsSync(path.join(inCache, 'libnethost.lib')))
    fail(`the .NET SDK has no static nethost for ${rid} ${version}, in its packs or the NuGet cache.`);
  return inCache;
}

function ridArgument() {
  const at = process.argv.indexOf('--rid');
  const rid = at < 0 ? 'win-x64' : process.argv[at + 1];
  if (!targets[rid]) fail(`--rid must be one of ${Object.keys(targets).join(', ')}; got ${rid ?? 'nothing'}.`);
  return rid;
}

/** Where the result goes: the package's staging folder, unless `--out` names another. */
function outArgument() {
  const at = process.argv.indexOf('--out');
  if (at < 0) return staging;
  if (!process.argv[at + 1]) fail('--out needs a folder.');
  return path.resolve(process.argv[at + 1]);
}

/** The Windows shim, through CMake and MSVC. */
async function buildShim(rid, platform, arch) {
  const cef = path.join(await distribution(platform), 'cef');
  const build = path.join(repo, 'devtools', '_build', 'cef-native', rid);
  const tool = cmake();
  // -A picks the Visual Studio generator's target: an x64 host cross-compiles ARM64 with the ARM64 tools.
  const configure = run(tool, ['-S', path.join(project, 'native'), '-B', build, '-A', arch,
    `-DCEF_ROOT=${cef}`, `-DNETHOST_DIR=${nethostDir(rid)}`, `-DCEF_API_VERSION=${pin.apiVersion}`]);
  if (configure.status !== 0) fail(`configure failed:\n${configure.stdout}${configure.stderr}`);
  const compile = run(tool, ['--build', build, '--config', 'Release']);
  if (compile.status !== 0) fail(`build failed:\n${compile.stdout}${compile.stderr}`);
  return path.join(build, 'Release', 'shenora_chromium_shim.dll');
}

/** What is staged for the package, against this tree. */
function status(out) {
  const words = { current: "this tree's", missing: 'not there' };
  for (const one of required().filter(({ native }) => native)) {
    const { state, why } = stateOf(out, one);
    console.log(`  ${one.file.padEnd(62)} ${words[state] ?? why}${state === 'current' ? '' : `  (${one.hint})`}`);
  }
}

await main('cef-native', async () => {
  const out = outArgument();
  if (process.argv.includes('--status')) return status(out);
  const rid = ridArgument();
  const { os, platform, arch, machine } = targets[rid];
  if (process.platform !== os) fail(`${rid} builds on ${{ darwin: 'a Mac', linux: 'Linux' }[os] ?? 'Windows'}; this is ${process.platform}.`);
  const inputs = inputsOf(rid);   // before the build: a source saved during it is then a difference, not a match
  const binary = os === 'win32' ? await buildShim(rid, platform, arch) : buildHelper(rid, os, arch);
  if (!fs.existsSync(binary)) fail(`the build reported success but ${binary} is missing.`);
  const starter = os === 'linux' ? buildStarter(rid, arch) : os === 'darwin' ? buildMacStarter(rid, arch) : null;
  // A stale build directory configured for another architecture builds that one and succeeds.
  for (const file of starter ? [binary, starter] : [binary]) {
    const found = machineOf(fs.readFileSync(file));
    if (found !== machine) fail(`${file} is machine 0x${found?.toString(16) ?? '?'}, not ${rid}'s 0x${machine.toString(16)}; delete its build folder and build again.`);
  }
  const staged = path.join(out, 'runtimes', rid, 'native');
  fs.mkdirSync(staged, { recursive: true });
  fs.copyFileSync(binary, path.join(staged, path.basename(binary)));
  if (starter) {
    fs.copyFileSync(starter, path.join(staged, path.basename(starter)));
    console.log(`cef-native: ${path.relative(repo, path.join(staged, path.basename(starter)))} (${(fs.statSync(starter).size / 1024).toFixed(0)} KB, ${rid})`);
  }
  record(out, rid, inputs);
  console.log(`cef-native: ${path.relative(repo, path.join(staged, path.basename(binary)))} (${(fs.statSync(binary).size / 1024).toFixed(0)} KB, ${rid}, CEF API ${pin.apiVersion})`);
});
