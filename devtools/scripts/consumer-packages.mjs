// The packages of the working tree, under a test version, in a feed of their own, and the place an app outside the repository is
// built from them. Shared by the two apps that take them: consumer.mjs, which moves one from the last release, and
// consumer-new.mjs, which starts one from the guide.
//
// NOT a release step, and not `pack`: no file of the tree changes, nothing enters the machine's NuGet cache, and the version sorts
// after the last release and before the next.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import config from '../project.config.mjs';
import { repo } from './cef-cache.mjs';
import { bindingBuild, bindings, copyStaged, ready, stageBinding, staging } from './chromium-natives.mjs';
import * as launcherNatives from './launcher-natives.mjs';
import { STAND_IN } from './native-record.mjs';
import { dirtyRevision, uncommitted } from './package-origin.mjs';
import { buildAssets, chromiumNatives, dependencyFloors, packagesIn } from './packed.mjs';

export const read = (file) => fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
/** Where an app outside the repository is built and run. A drive WSL mounts (9p) keeps no permissions, and Chromium cannot map its cache there (desktop-lifecycle.mjs). */
export const workFolder = (name) => (process.platform === 'linux' && fs.statfsSync(repo).type === 0x01021997
  ? path.join(homedir(), '.cache', 'shenora', name) : path.join(repo, 'devtools', '_build', name));
export const write = (file, text) => { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, text); };

// An <Error> of a package's own targets has no code: `error : The kit's native half is missing…`.
export const errorsOf = (...results) => [...new Set(results.flatMap(({ out }) => [...out.matchAll(/\berror ((?:(?:CS|TS|NU|MSB|NETSDK|XA|APT)\d+)?: .*?)(?: \[[^\]]*\])?\s*$/gm)].map(([, text]) => text.replace(/^: /, ''))))];

/**
 * An emptied place to work in, and what is done there.
 * @param {string} work the folder; all of it but `pack` goes, where the packages are built, for the next build to be a short one.
 * @param {string} rid the machine's own.
 * @param {{label?: string, made?: string}} options `label`: what the version of the packages packed here says they are for. `made`: a
 *   folder of packages that are there already, a release's or a candidate's, in the place of any packed here.
 */
export function workshop(work, rid, { label = 'consumer', made } = {}) {
  const windows = process.platform === 'win32';
  const [major, minor, patch] = config.version.split('.').map(Number);
  const version = made ? packagesIn(made).find(({ id }) => id === 'Shenora')?.version : `${major}.${minor}.${patch + 1}-${label}.${Math.floor(Date.now() / 1000)}`;
  if (!version) throw new Error(`${made} has no Shenora package.`);
  const at = (...parts) => path.join(work, ...parts);
  const feed = made ?? at('feed');

  const failures = [];
  const check = (ok, what, detail = []) => {
    console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`);
    if (!ok) for (const line of detail) console.log(`      ${line}`);
    if (!ok) failures.push(what);
    return ok;
  };

  fs.mkdirSync(work, { recursive: true });
  for (const entry of fs.readdirSync(work)) {
    if (entry !== 'pack') fs.rmSync(at(entry), { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
  }
  const machinePackages = process.env.NUGET_PACKAGES ?? path.join(homedir(), '.nuget', 'packages');
  // A packages folder of its own, so a test package never enters the machine's; what the machine has is read from there.
  const env = { ...process.env, NUGET_PACKAGES: at('nuget') };
  delete env.ASPNETCORE_ENVIRONMENT;   // in development the app would load its page from a dev server
  delete env.DOTNET_ENVIRONMENT;
  if (!windows) {
    // A .NET under the home folder goes first, and npm is the one beside this node.
    const own = path.join(homedir(), '.dotnet');
    if (fs.existsSync(path.join(own, 'dotnet'))) Object.assign(env, { PATH: `${own}:${env.PATH}`, DOTNET_ROOT: own });
    env.PATH = `${path.dirname(process.execPath)}:${env.PATH}`;
    process.env.PATH = env.PATH;
    Object.assign(process.env, { MSBUILDDISABLENODEREUSE: '1', UseSharedCompilation: 'false' });   // nothing of a build stays on somebody's machine
    Object.assign(env, { MSBUILDDISABLENODEREUSE: '1', UseSharedCompilation: 'false' });
  }
  fs.mkdirSync(feed, { recursive: true });
  // Packages that were made elsewhere can have a version that is on nuget.org too, or that this machine has kept from there: the ones
  // asked about are these files, so the kit comes from their folder alone.
  const kept = made && fs.existsSync(machinePackages) && fs.readdirSync(machinePackages).some((id) => /^shenora(\.|$)/.test(id) && fs.existsSync(path.join(machinePackages, id, version)));
  write(at('nuget.config'), `<configuration>
  <packageSources><clear/><add key="tree" value="${feed}"/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources>
${made ? `  <packageSourceMapping><clear/>
    <packageSource key="tree"><package pattern="Shenora"/><package pattern="Shenora.*"/></packageSource>
    <packageSource key="nuget.org"><package pattern="*"/></packageSource>
  </packageSourceMapping>
` : ''}  <fallbackPackageFolders><clear/>${fs.existsSync(machinePackages) && !kept ? `<add key="machine" value="${machinePackages}"/>` : ''}</fallbackPackageFolders>
</configuration>
`);
  // The repository's SDK (D108) for an app that is built outside it too, as on Linux: `dotnet` looks for this file from the folder it runs in.
  fs.copyFileSync(path.join(repo, 'global.json'), at('global.json'));
  // Of edited sources, and then the packages say so where they name their commit, as `pack` has it.
  const revision = made || uncommitted().length === 0 ? [] : dirtyRevision();

  /** Run a command to its end, its output kept in a log. */
  function run(name, command, args, options = {}) {
    return new Promise((resolve) => {
      const child = spawn(command, args, { cwd: repo, env, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true, ...options });
      let out = '';
      for (const stream of [child.stdout, child.stderr]) stream.setEncoding('utf8').on('data', (text) => { out += text; });
      child.on('error', (error) => { out += error.message; });
      child.on('close', (code) => {
        const log = at('logs', `${name}.log`);
        write(log, out);
        resolve({ name, ok: code === 0, out, log });
      });
    });
  }

  /** What a tool made possible, or the reason it is not: a step that needs it cannot go on. */
  async function must(started) {
    const result = await started;
    if (!result.ok) throw new Error(`${result.name} failed (${path.relative(repo, result.log)}):\n${result.out.trimEnd().split('\n').slice(-12).join('\n')}`);
    return result;
  }

  /**
   * Pack the kit, and read what was packed as `pack` does.
   * @param {string[]} kits the packages asked for; what each depends on is packed with it.
   * @param {boolean} runs whether an app will start through this machine's own native half, which must then be this tree's.
   * @param {string[]} rids whose native halves are built again where the staged ones are not this tree's.
   */
  async function packNuGet(kits, runs, rids = [rid]) {
    // The staged native halves, then this machine's own RID's of this tree where the staged one is not. A failure to build it is
    // fatal only where an app starts through it.
    copyStaged(staging, at('shim'));
    let built;
    const { missing, doubtful } = await ready(at('shim'), {
      rids,
      build: async (one) => { built = await run('native', process.execPath, [path.join(repo, 'devtools', 'scripts', 'cef-native.mjs'), '--rid', one, '--out', at('shim')], { env: process.env }); },
    });
    if (runs && [...missing, ...doubtful].some((one) => one.rid === rid)) await must(built);
    // The package refuses to be made without every OS's. What this machine has none of is stood in for, and said with what is
    // another tree's: such a package is good on this OS and nowhere else.
    for (const { file } of missing) write(at('shim', file), STAND_IN);
    const names = (some) => some.map(({ packed }) => packed).join(', ');
    if (missing.length) console.log(`NOTE  Shenora.Chromium is packed with stand-ins for ${missing.length} native file(s): ${names(missing)}`);
    if (doubtful.length) console.log(`NOTE  Shenora.Chromium is packed with ${doubtful.length} staged native file(s) not known to be this tree's: ${names(doubtful)}`);
    await Promise.all(Object.keys(bindings).map(async (os) => {
      const output = at('pack', `binding-${bindings[os]}`);
      await must(run(`binding-${bindings[os]}`, 'dotnet', bindingBuild(os, version, output, revision), { env: process.env }));
      stageBinding(os, output, at('shim'));
    }));
    // One build packs the project and the kit's packages under it (the property reaches the projects it references). One after
    // another: they build the same Shenora.
    for (const kit of kits) {
      await must(run(kits.length > 1 ? `pack-${kit}` : 'pack-nuget', 'dotnet', ['build', path.join(repo, 'src', kit), '-c', 'Release', '-p:GeneratePackageOnBuild=true',
        `-p:PackageOutputPath=${feed}`, `-p:Version=${version}`, ...revision, `-p:ShimArtifacts=${at('shim')}${path.sep}`, '--artifacts-path', at('pack'), '-v', 'minimal'],
      // The machine's own packages folder: this restores third-party packages only, 1.5 GB of runtimes among them.
      { env: process.env }));
    }
    const packages = packagesIn(feed);
    const wrong = [buildAssets(packages), chromiumNatives(packages, at('shim'), { standIns: missing.map(({ file }) => file) }), dependencyFloors(packages, version)].flatMap((looked) => looked.wrong);
    check(wrong.length === 0, `the ${packages.length} packages hold what \`dev.mjs pack\` asks of them`, wrong);
  }

  /**
   * Pack Shenora.Launcher with the launchers of this tree: the staged ones that are, and else this machine's own, built here. The other OS's
   * is then stood in for, and the package good on this OS alone.
   */
  async function packLauncher() {
    const staged = at('launcher');
    const { missing, doubtful } = launcherNatives.look();
    const stoodIn = [];
    for (const one of launcherNatives.required()) {
      const current = !missing.concat(doubtful).some((some) => some.rid === one.rid);
      if (!current && one.rid !== rid) { write(path.join(staged, one.file), STAND_IN); stoodIn.push(one.file); continue; }
      launcherNatives.stage(current ? path.join(launcherNatives.staging, one.file)
        : await launcherNatives.build(rid, (name, command, args) => must(run(name, command, args, { env: process.env }))), one.rid, staged);
    }
    if (stoodIn.length) console.log(`NOTE  Shenora.Launcher is packed with a stand-in for ${stoodIn.join(', ')}`);
    await must(run('pack-launcher', 'dotnet', ['build', path.join(repo, 'src', 'Shenora.Launcher'), '-c', 'Release', '-p:GeneratePackageOnBuild=true',
      `-p:PackageOutputPath=${feed}`, `-p:Version=${version}`, ...revision, `-p:LauncherArtifacts=${staged}`, '--artifacts-path', at('pack-launcher'), '-v', 'minimal'], { env: process.env }));
    const { wrong } = buildAssets(packagesIn(feed).filter(({ id }) => id === 'Shenora.Launcher'));
    check(wrong.length === 0, 'Shenora.Launcher is packed, with the build target it is taken for', wrong);
  }

  const tarballOf = (id) => path.join(feed, `${id.replace('@', '').replace('/', '-')}-${version}.tgz`);

  /** Pack one npm package (`folder`, below the repository). Built beside the tree, not in its dist/, which the samples and the tests are reading. */
  async function packNpm(folder) {
    const source = path.join(repo, folder);
    const name = path.basename(folder);
    await must(run(`build-${name}`, process.execPath, [path.join(source, 'node_modules', 'typescript', 'bin', 'tsc'), '-p', 'tsconfig.build.json', '--outDir', at('npm', name, 'dist')], { cwd: source }));
    const { scripts, ...manifest } = JSON.parse(read(path.join(source, 'package.json')));
    write(at('npm', name, 'package.json'), JSON.stringify({ ...manifest, version }, null, 2));
    for (const entry of manifest.files.filter((one) => one !== 'dist')) {
      const files = fs.statSync(path.join(source, entry)).isDirectory()
        ? fs.readdirSync(path.join(source, entry), { recursive: true, withFileTypes: true }).filter((one) => one.isFile()).map((one) => path.relative(source, path.join(one.parentPath, one.name)))
        : [entry];
      for (const file of files) {
        fs.mkdirSync(path.dirname(at('npm', name, file)), { recursive: true });
        fs.copyFileSync(path.join(source, file), at('npm', name, file));
      }
    }
    await must(run(`pack-${name}`, 'npm pack --silent --pack-destination ../../feed', [], { cwd: at('npm', name), shell: true }));
    return tarballOf(manifest.name);
  }

  return { version, at, env, failures, check, run, must, machinePackages, packNuGet, packLauncher, packNpm, tarballOf };
}
