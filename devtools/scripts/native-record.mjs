// Where a package's native file comes from: the record kept beside it as it is built, and what that says against a source tree. Shared
// by the two packages that carry natives (chromium-natives.mjs, launcher-natives.mjs) and by whoever looks into a made package
// (package-origin.mjs), so a file is judged the same before it is packed and after.
//
// A native is as old as its last build, and nothing in the file says so. The record (`built-from.json`) is a hash of each source the
// natives of a RID were built from, and of each file made of them. It travels with the files: through release.yml's artifacts to the
// machine that packs, and into the package, as `built-from/<rid>/built-from.json`. Never judged by file times, which a checkout and a
// download set.
import { spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { repo } from './cef-cache.mjs';

/** Beside a RID's `native/`, not in it: the csprojs pack that folder's files to where a build finds them. No leading dot, which actions/upload-artifact leaves out. */
export const RECORD = 'built-from.json';

/** Where the record of a RID is in a package. */
export const packedRecord = (rid) => `built-from/${rid}/${RECORD}`;

/** What `consumer` packs in the place of a native this machine cannot build: the package refuses to be made without a file there. */
export const STAND_IN = 'not built on this machine';

/**
 * The RIDs natives are built for: the OS that builds it, CEF's platform name, the compiler's architecture, and the machine the
 * binary must turn out to be: a PE Machine on Windows, a Mach-O CPU type on macOS, an ELF e_machine on Linux.
 */
export const targets = {
  'win-x64': { os: 'win32', platform: 'windows64', arch: 'x64', machine: 0x8664 },
  'win-arm64': { os: 'win32', platform: 'windowsarm64', arch: 'ARM64', machine: 0xaa64 },
  'osx-x64': { os: 'darwin', platform: 'macosx64', arch: 'x86_64', machine: 0x01000007 },
  'osx-arm64': { os: 'darwin', platform: 'macosarm64', arch: 'arm64', machine: 0x0100000c },
  'linux-x64': { os: 'linux', platform: 'linux64', arch: 'x64', machine: 0x3e },
  'linux-arm64': { os: 'linux', platform: 'linuxarm64', arch: 'arm64', machine: 0xb7 },
};

/** What a binary was really compiled for, whatever its name says; undefined for a file that is no binary of the three OSes. */
export function machineOf(bytes) {
  if (bytes.length < 64) return undefined;
  if (bytes.readUInt32BE(0) === 0x7f454c46) return bytes.readUInt16LE(18);
  if (bytes.readUInt32LE(0) === 0xfeedfacf) return bytes.readUInt32LE(4);
  const pe = bytes.readUInt32LE(0x3c);
  return bytes.readUInt16LE(0) === 0x5a4d && pe + 6 <= bytes.length ? bytes.readUInt16LE(pe + 4) : undefined;
}

export const sha256 = (bytes) => crypto.createHash('sha256').update(bytes).digest('hex');

/** The sources as a folder has them. A tree given as a path is one of these. */
const checkout = (root) => ({
  read: (file) => fs.readFileSync(path.join(root, file), 'utf8').replace(/\r\n/g, '\n'),
  has: (file) => fs.existsSync(path.join(root, file)),
});
export const treeOf = (tree) => (typeof tree === 'string' ? checkout(tree) : tree);

/** The sources as a commit has them, whatever is checked out; undefined when this clone has no such commit. */
export function treeAt(commit) {
  if (!/^[0-9a-f]{40}$/.test(commit)) return undefined;   // it is read out of a package, and goes on git's command line
  const git = (...args) => spawnSync('git', args, { cwd: repo, encoding: 'utf8', maxBuffer: 1 << 26, windowsHide: true });
  const listed = git('ls-tree', '-r', '--name-only', commit, '--', 'src/Shenora.Chromium', 'src/Shenora.Launcher', 'devtools/scripts');
  if (listed.status !== 0) return undefined;
  const files = new Set(listed.stdout.split('\n'));
  const kept = new Map();
  return {
    has: (file) => files.has(file),
    read: (file) => {
      if (!kept.has(file)) {
        const shown = git('show', `${commit}:${file}`);
        if (shown.status !== 0) throw new Error(`${file} is not in ${commit.slice(0, 8)}`);
        kept.set(file, shown.stdout.replace(/\r\n/g, '\n'));
      }
      return kept.get(file);
    },
  };
}

/** The native files a csproj refuses to be packed without, read from the csproj, which refuses: `_ShenoraRequiredArtifact`. */
export function requiredBy(csproj, tree) {
  return [...treeOf(tree).read(csproj).matchAll(/_ShenoraRequiredArtifact Include="\$\(\w+\)[\\/]?([^"]+)" Hint="([^"]+)"/g)]
    .map(([, file, hint]) => ({ file: file.replace(/\\/g, '/'), hint }))
    .map((one) => ({ ...one, rid: one.file.split('/')[1], native: one.file.includes('/native/') }));
}

/** Each file, with a hash of what it is in the tree, and the same of each file of the kit's it includes. Line endings do not count, since a Windows checkout and a Mac's differ in them. */
export function hashed(files, tree, includeFolders) {
  const { read, has } = treeOf(tree);
  const inputs = {};
  const all = [...files];
  for (const file of all) {   // grows as it goes, by what each file includes
    if (inputs[file]) continue;
    const text = read(file);
    inputs[file] = sha256(text);
    for (const [, name] of text.matchAll(/^\s*#\s*include\s+"([^"]+)"/gm)) {
      const found = [path.posix.dirname(file), ...includeFolders].map((folder) => path.posix.join(folder, name)).find(has);
      if (found) all.push(found);
    }
  }
  return inputs;
}

/** Record what the named natives of a RID, just staged, were built from: `inputs` as they were when that build began. */
export function writeRecord(artifacts, rid, names, inputs) {
  const folder = path.join(artifacts, 'runtimes', rid);
  const files = Object.fromEntries(names.map((name) => [name, sha256(fs.readFileSync(path.join(folder, 'native', name)))]));
  fs.writeFileSync(path.join(folder, RECORD), `${JSON.stringify({ files, inputs }, null, 2)}\n`);
}

/** A record, or undefined for none and for one that is no record. */
export function parseRecord(text) {
  try { return JSON.parse(text.toString('utf8')); } catch { return undefined; }
}

/**
 * What a native file is to a source tree: `current`, `other` (built from other sources, which `why` names), `unrecorded` (nothing says
 * what this very file was built from) or `missing` (not there, or no binary of its RID in its place).
 * @param {() => Record<string, string>} inputsNow what the tree's sources are, asked only of a file whose record is about it.
 */
export function judge({ rid, name, bytes, record }, inputsNow) {
  if (!bytes) return { state: 'missing', why: 'it is not there' };
  if (bytes.equals(Buffer.from(STAND_IN))) return { state: 'missing', why: 'a stand-in is in its place' };
  if (machineOf(bytes) !== targets[rid].machine) return { state: 'missing', why: `what is there is no ${rid} binary` };
  if (record?.files?.[name] !== sha256(bytes)) return { state: 'unrecorded', why: record ? 'the record beside it is of another file' : 'nothing says what it was built from' };
  const now = inputsNow();
  const differs = Object.keys({ ...record.inputs, ...now }).filter((one) => record.inputs?.[one] !== now[one]);
  return differs.length === 0 ? { state: 'current' } : { state: 'other', why: `built before (or after) a change to ${differs.map((one) => path.posix.basename(one)).join(', ')}` };
}

/** The same, of a file in a staging folder. */
export function judgeStaged(artifacts, { file, rid }, inputsNow) {
  const read = (one) => { const at = path.join(artifacts, one); return fs.existsSync(at) ? fs.readFileSync(at) : undefined; };
  const record = read(`runtimes/${rid}/${RECORD}`);
  return judge({ rid, name: path.basename(file), bytes: read(file), record: record && parseRecord(record) }, inputsNow);
}
