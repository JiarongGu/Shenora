// The binaries Shenora.Launcher's package holds: which, what each is built from, and whether a staged one is a given tree's. The
// launcher's twin of chromium-natives.mjs, over the same record (native-record.mjs). release.yml's launcher jobs stage with it, `pack`
// asks it before packing, and `pack --inspect` of a made package.
import fs from 'node:fs';
import path from 'node:path';
import { repo } from './cef-cache.mjs';
import { findCmake } from './cmake.mjs';
import { hashed, judgeStaged, machineOf, requiredBy, targets, treeOf, writeRecord } from './native-record.mjs';

const launcher = 'src/Shenora.Launcher';

/** Where the package's csproj takes them from: gitignored, filled by release.yml with what its launcher jobs built. */
export const staging = path.join(repo, launcher, 'artifacts');

/** Every file the package refuses to be made without; `packed` is where it is in the package. */
export const required = (tree = repo) => requiredBy(`${launcher}/Shenora.Launcher.csproj`, tree).map((one) => ({ ...one, packed: one.file }));

/** Everything in the tree the stock launcher is made of, each with what it is now: CMakeLists.txt names its library's sources, for every OS alike. */
export function inputsOf(rid, tree = repo) {
  const named = /add_library\(shenora_launcher STATIC([^)]*)\)/.exec(treeOf(tree).read(`${launcher}/CMakeLists.txt`))?.[1].match(/[^\s"]+\.cpp/g);
  if (!named) throw new Error(`${launcher}/CMakeLists.txt names the launcher's sources in a way this does not read.`);
  return hashed(['CMakeLists.txt', 'cmake/ShenoraStartupScreen.cmake', 'template/main.cpp', ...named].map((file) => `${launcher}/${file}`), tree, [`${launcher}/include`]);
}

/** Stage a launcher just built from this tree, with the record of it. */
export function stage(binary, rid, artifacts = staging) {
  const one = required().find((some) => some.rid === rid);
  if (!one) throw new Error(`the package has no launcher for ${rid ?? 'no RID'}; it has ${required().map((some) => some.rid).join(', ')}.`);
  if (machineOf(fs.readFileSync(binary)) !== targets[rid].machine) throw new Error(`${binary} is no ${rid} binary.`);
  const staged = path.join(artifacts, one.file);
  fs.mkdirSync(path.dirname(staged), { recursive: true });
  fs.copyFileSync(binary, staged);
  writeRecord(artifacts, rid, [path.basename(staged)], inputsOf(rid));
  return staged;
}

/**
 * Build the stock launcher of this machine's own RID, for a package that is tried here and never released: release.yml's jobs build
 * those, and run the conformance on them. Into a folder kept between runs. On Linux with the compiler alone, which a machine that runs
 * the consumer checks has, where CMake may be missing.
 * @param {(name: string, command: string, args: string[]) => Promise<unknown>} must runs a command, and throws when it fails.
 */
export async function build(rid, must) {
  const source = path.join(repo, launcher);
  const folder = path.join(repo, 'devtools', '_build', 'launcher', rid);
  fs.mkdirSync(folder, { recursive: true });
  if (process.platform === 'win32') {
    const cmake = findCmake();
    if (!cmake) throw new Error('the launcher needs CMake: on PATH, or the one Visual Studio ships.');
    await must('launcher-configure', cmake, ['-S', source, '-B', folder]);
    await must('launcher-build', cmake, ['--build', folder, '--config', 'Release', '--target', 'shenora-launcher']);
    return path.join(folder, 'Release', 'shenora-launcher.exe');
  }
  const [cxx, ...own] = (process.env.CXX?.trim() || process.env.CC?.trim().replace(/\bcc\b/, 'c++').replace(/gcc\b/, 'g++') || 'g++').split(/\s+/);
  const sources = Object.keys(inputsOf(rid)).filter((file) => file.endsWith('.cpp')).map((file) => path.join(repo, file));
  const binary = path.join(folder, 'shenora-launcher');
  await must('launcher-build', cxx, [...own, '-std=c++17', '-Os', '-w', '-s', `-I${path.join(source, 'include')}`, ...sources, '-ldl', '-lpthread', '-o', binary]);
  return binary;
}

/** What the package would lack (`missing`), and what it would carry that is not known to be the tree's (`doubtful`). Nothing here is built again: a launcher is staged by the job that tested it. */
export function look(artifacts = staging, tree = repo) {
  const off = required(tree).map((one) => ({ ...one, ...judgeStaged(artifacts, one, () => inputsOf(one.rid, tree)) })).filter((one) => one.state !== 'current');
  return { missing: off.filter((one) => one.state === 'missing'), doubtful: off.filter((one) => one.state !== 'missing') };
}
