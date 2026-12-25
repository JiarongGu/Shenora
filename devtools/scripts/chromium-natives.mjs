// What Shenora.Chromium's package holds beside its Windows build: a native half for each RID, and the macOS and Linux bindings. The ONE
// owner of which files those are, what each is built from, and whether a staged one is this tree's. cef-native.mjs builds with it;
// `dev.mjs pack` and consumer.mjs both make packages with it, so they cannot choose differently.
//
// A staged native is as old as its last build, and nothing in the file says so: a shim a month older than its source went into packages
// whose targets then asked it for a startup screen it does not know, with no error anywhere. So `cef-native` leaves a record beside
// what it builds, and whoever packs compares it with the tree (native-record.mjs, which the update launcher's package shares).
import fs from 'node:fs';
import path from 'node:path';
import { project, repo } from './cef-cache.mjs';
import { RECORD, hashed, judgeStaged, requiredBy, targets, treeOf, writeRecord } from './native-record.mjs';

export { RECORD, machineOf, targets } from './native-record.mjs';

/** Where the package's csproj takes them from: gitignored, filled by `cef-native`, by `pack` (the bindings) or by release.yml. */
export const staging = path.join(project, 'artifacts');

/** The RIDs this machine's OS builds. */
export const buildable = () => Object.keys(targets).filter((rid) => targets[rid].os === process.platform);

/**
 * Every file the package refuses to be made without, read from the csproj, which refuses.
 * @returns {{file: string, packed: string, rid: string, native: boolean, hint: string}[]} `file` is below the staging folder and
 *   `packed` in the package; `rid` is `osx` or `linux` for a binding.
 */
export function required(tree = repo) {
  const found = requiredBy('src/Shenora.Chromium/Shenora.Chromium.csproj', tree);
  if (found.length === 0) throw new Error('Shenora.Chromium.csproj names no required artifact any more.');
  return found.map((one) => ({ ...one, packed: one.native ? one.file.replace(/^runtimes\//, 'tools/') : one.file }));
}

const chromium = 'src/Shenora.Chromium/native';
const launcher = 'src/Shenora.Launcher';
const screen = [`${launcher}/src/startup_screen_compose.cpp`];

/** The sources of each native half an OS builds, by the file made of them. Windows' are the ones its CMakeLists.txt names. */
export function sourcesOf(os, tree = repo) {
  if (os === 'darwin') return { shenora_chromium_helper: [`${chromium}/helper_mac.c`],
    shenora_chromium_starter: [`${chromium}/starter_mac.mm`, `${chromium}/startup_screen_mac.mm`, ...screen, `${launcher}/src/png_stb.cpp`] };
  if (os === 'linux') return { shenora_chromium_helper: [`${chromium}/helper_linux.c`],
    shenora_chromium_starter: [`${chromium}/starter_linux.cpp`, ...screen, `${launcher}/src/startup_screen_x11.cpp`, `${launcher}/src/png_stb.cpp`] };
  const cmake = treeOf(tree).read(`${chromium}/CMakeLists.txt`);
  const named = /add_library\(shenora_chromium_shim SHARED([^)]*)\)/.exec(cmake)?.[1].match(/[^\s"]+\.cpp/g);
  if (!named) throw new Error(`${chromium}/CMakeLists.txt names the shim's sources in a way this does not read.`);
  return { 'shenora_chromium_shim.dll': named.map((file) => (file.startsWith('${LAUNCHER}/') ? file.replace('${LAUNCHER}', launcher) : `${chromium}/${file}`)) };
}

/**
 * Everything in the tree that a RID's natives are made of, each with what it is now: the sources, the headers of the kit's they include,
 * what builds them, and what they take from cef.json. CEF's own headers and library are the pin's. Line endings do not count, since a
 * Windows checkout and a Mac's differ in them.
 * @returns {Record<string, string>}
 */
export function inputsOf(rid, tree = repo) {
  const { os } = targets[rid];
  const inputs = hashed([...Object.values(sourcesOf(os, tree)).flat(), 'devtools/scripts/cef-native.mjs', ...(os === 'win32' ? [`${chromium}/CMakeLists.txt`] : [])],
    tree, [chromium, `${launcher}/include`]);
  const pin = JSON.parse(treeOf(tree).read('src/Shenora.Chromium/cef.json'));
  inputs['the CEF API version in cef.json'] = String(pin.apiVersion);
  if (os === 'win32') inputs['the CEF build in cef.json'] = pin.cef;
  return inputs;
}

/** Record what the natives of a RID, just staged, were built from: `inputs` as they were when that build began. */
export const record = (artifacts, rid, inputs) => writeRecord(artifacts, rid, Object.keys(sourcesOf(targets[rid].os)), inputs);

/** What a staged native is to this tree: a state, and why (`judge` in native-record.mjs). */
export const stateOf = (artifacts, one, tree = repo) => judgeStaged(artifacts, one, () => inputsOf(one.rid, tree));

/** Copy the natives of one staging folder that are there into another, with the records that are about them. */
export function copyStaged(from, to) {
  for (const { file, rid, native } of required()) {
    if (!native) continue;
    for (const one of [file, `runtimes/${rid}/${RECORD}`]) {
      if (!fs.existsSync(path.join(from, one))) continue;
      fs.mkdirSync(path.dirname(path.join(to, one)), { recursive: true });
      fs.copyFileSync(path.join(from, one), path.join(to, one));
    }
  }
}

/** The macOS and Linux bindings, managed code any machine compiles: `CefOs`, and the folder both of that OS's RIDs fall back to. */
export const bindings = { MacOS: 'osx', Linux: 'linux' };

/** The `dotnet` arguments that compile a binding, into an artifacts folder of its own; `more` are the caller's. */
export const bindingBuild = (os, version, output, more = []) => ['build', path.join(project, 'Shenora.Chromium.csproj'), '-c', 'Release', `-p:CefOs=${os}`,
  `-p:Version=${version}`, '-v', 'minimal', '-clp:ErrorsOnly', '--artifacts-path', output, ...more];

/** Stage what bindingBuild made, where the csproj packs it: NuGet gives an app built for a RID that over `lib/`, the Windows build. */
export function stageBinding(os, output, artifacts) {
  const built = path.join(output, 'bin', 'Shenora.Chromium', 'release', 'Shenora.Chromium.dll');
  if (!fs.existsSync(built)) throw new Error(`the ${os} build reported success but ${built} is missing`);
  const staged = path.join(artifacts, 'runtimes', bindings[os], 'lib', 'net10.0', 'Shenora.Chromium.dll');
  fs.mkdirSync(path.dirname(staged), { recursive: true });
  fs.copyFileSync(built, staged);
  return staged;
}

/**
 * Make the staged natives this tree's where this machine can, and say what is left.
 * @param {string} artifacts a staging folder.
 * @param {{rids: string[], build: (rid: string, why: string) => unknown, root?: string}} options `build` makes one RID's natives in
 *   that folder; it is asked only for a RID in `rids` whose staged ones are not this tree's. One that fails is not fatal here: what it
 *   leaves is reported like any other.
 * @returns what the package would lack (`missing`), and what it would carry that is not known to be this tree's (`doubtful`).
 */
export async function ready(artifacts, { rids, build, root = repo }) {
  const look = () => required(root).filter((one) => one.native).map((one) => ({ ...one, ...stateOf(artifacts, one, root) }));
  const off = look().filter((one) => one.state !== 'current');
  for (const rid of rids) {
    const why = off.filter((one) => one.rid === rid).map((one) => `${path.basename(one.file)}: ${one.why}`);
    if (why.length) await build(rid, why.join('; '));
  }
  const left = look().filter((one) => one.state !== 'current');
  return { missing: left.filter((one) => one.state === 'missing'), doubtful: left.filter((one) => one.state !== 'missing') };
}
