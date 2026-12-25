// Is a set of made packages one release's, whole, and every part of it that release's own? Asked of the files alone, so of packages
// made anywhere: what a run of release.yml left as its `packages` artifact, what nuget.org serves, what `consumer` or a dev box made.
//
//   node devtools/dev.mjs pack --inspect [<folder> | <file>…]      publish/packages unless named; reads, and changes nothing
//
// `pack` asks the same of what it packed when it packs for a release, and then refuses. A folder must be a whole set: every package of
// project.config.mjs once, all of one version and one commit. Files named one by one are held to each other, and not to being all.
//
// Each native is compared with the sources of the commit its package names, out of git, through the record the package carries
// (native-record.mjs). A package that is of no commit, by its version or by its own word, has only the working tree to be compared with.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { gunzipSync } from 'node:zlib';
import config from '../project.config.mjs';
import { repo } from './cef-cache.mjs';
import * as chromium from './chromium-natives.mjs';
import * as launcher from './launcher-natives.mjs';
import { judge, packedRecord, parseRecord, sha256, treeAt } from './native-record.mjs';
import { builtAs, namedBy, packagesIn } from './packed.mjs';

const kinds = { 'Shenora.Chromium': chromium, 'Shenora.Launcher': launcher };
/** Where a package keeps its natives. Launcher's sources ship too, and are no binaries. */
const nativeFolder = /^(tools|runtimes)\/[^/]+\/native\/|^tools\//;

const git = (...args) => {
  const asked = spawnSync('git', args, { cwd: repo, encoding: 'utf8', windowsHide: true });
  if (asked.status !== 0) throw new Error(`git ${args[0]} failed: ${asked.stderr ?? asked.error}`);
  return asked.stdout;
};

/** The files under src/ that are not as the commit checked out has them, but for `expected`. */
export const uncommitted = (expected = []) => git('status', '--porcelain', '--untracked-files=all', '--', 'src')
  .split('\n').filter(Boolean).map((line) => line.slice(3)).filter((file) => !expected.includes(file));

/** What has packages of edited sources say so where they name their commit, in the .nuspec and in each assembly's version: they are of no commit. */
export const dirtyRevision = () => [`-p:SourceRevisionId=${git('rev-parse', 'HEAD').trim()}-dirty`];

/** What an npm tarball holds: its package.json and its files. */
function tarball(file) {
  const tar = gunzipSync(fs.readFileSync(file));
  const names = [];
  let manifest;
  let long;   // a name over the header's length, which a pax record ahead of it holds
  for (let at = 0; at + 512 <= tar.length && tar[at] !== 0;) {
    const field = (from, length) => tar.toString('utf8', at + from, at + from + length).replace(/\0.*$/s, '');
    const size = parseInt(field(124, 12), 8) || 0;
    const body = tar.subarray(at + 512, at + 512 + size);
    const type = field(156, 1);
    if (type === 'x') long = /\d+ path=([^\n]+)\n/.exec(body.toString('utf8'))?.[1];
    else if (type !== 'g') {
      const name = long ?? [field(345, 155), field(0, 100)].filter(Boolean).join('/');
      long = undefined;
      names.push(name);
      if (name === 'package/package.json') manifest = JSON.parse(body.toString('utf8'));
    }
    at += 512 + Math.ceil(size / 512) * 512;
  }
  if (!manifest) throw new Error(`${path.basename(file)} has no package.json`);
  return { file: path.basename(file), id: manifest.name, version: manifest.version, manifest, names };
}

/** Every file a package.json sends its reader to. */
function entryPoints({ main, types, bin, exports }) {
  const all = [];
  const walk = (value) => { if (typeof value === 'string') all.push(value); else if (value) Object.values(value).forEach(walk); };
  [main, types, bin, exports].forEach(walk);
  return [...new Set(all.filter((one) => !one.includes('*')).map((one) => path.posix.normalize(one)))];
}

/** The ids of a whole release. */
export const everyId = () => [...config.packableProjects.map((one) => path.basename(one)),
  ...config.npmPackages.map((one) => JSON.parse(fs.readFileSync(path.join(repo, one, 'package.json'), 'utf8')).name)];

/**
 * @param {string[]} files the packages, `.nupkg` and `.tgz`; a `.snupkg` is held only to the package it goes with.
 * @param {{whole?: boolean, treeOfCommit?: typeof treeAt}} options `whole`: these are to be a complete release.
 * @returns {{told: string[], wrong: string[]}} what each package is and where its parts come from, and everything that keeps the set
 *   from being published.
 */
export function inspect(files, { whole = false, treeOfCommit = treeAt } = {}) {
  const told = [];
  const wrong = [];
  const some = (suffix) => files.filter((file) => file.endsWith(suffix));
  const nupkgs = some('.nupkg').flatMap((file) => packagesIn(path.dirname(file), path.basename(file)).map((one) => ({ ...one, at: file })));
  const tarballs = some('.tgz').map((file) => ({ ...tarball(file), at: file }));
  const all = [...nupkgs, ...tarballs];
  const trees = new Map();
  const treeFor = (commit) => { if (!trees.has(commit)) trees.set(commit, treeOfCommit(commit)); return trees.get(commit); };

  for (const one of nupkgs) {
    const { id, version, nuspec, names, read, at } = one;
    const off = (line) => wrong.push(`${one.file}: ${line}`);
    one.commit = /<repository\b[^>]*\bcommit="([^"]*)"/.exec(nuspec)?.[1];
    const formal = /^\d+\.\d+\.\d+$/.test(version);
    const clean = /^[0-9a-f]{40}$/.test(one.commit ?? '');
    told.push(`${id} ${version}, commit ${one.commit ?? 'not said'}, sha256=${sha256(fs.readFileSync(at))}`);
    if (!formal) off(`${version} is a version for trying things out, not a release's`);
    if (!clean) off(one.commit ? `made from sources that are in no commit (${one.commit})` : 'does not say which commit it was made from');

    for (const name of names.filter((some) => /^(lib|runtimes)\/.*\/Shenora[^/]*\.dll$/.test(some))) {
      const built = builtAs(read(name));
      told.push(`    ${name}  ${built.version ?? 'no version'}${built.commit ? ` of ${built.commit.slice(0, 8)}${built.commit.slice(40)}` : ''}`);
      if (built.version !== version || built.commit !== one.commit) off(`${name} was built as ${built.version ?? 'nothing it says'} of ${built.commit ?? 'no commit'}, which its package is not`);
    }
    for (const name of names.filter((some) => /^build(Transitive)?\/[^/]+\.(targets|props)$/.test(some))) {
      const folder = path.posix.dirname(name);
      for (const named of namedBy(read(name).toString('utf8'))) if (!names.includes(`${folder}/${named}`)) off(`lacks ${folder}/${named}, which its ${name} names`);
    }

    const kind = kinds[id];
    if (!kind) continue;
    const tree = formal && clean ? treeFor(one.commit) : repo;
    if (!tree) { off(`its commit ${one.commit.slice(0, 8)} is not in this clone, so nothing here says what its natives should be: git fetch, then ask again`); continue; }
    told.push(`    natives, against ${tree === repo ? 'the working tree' : `the sources of ${one.commit.slice(0, 8)}`}:`);
    let needed = [];
    try { needed = kind.required(tree); } catch { /* its csproj had no such list yet */ }
    if (needed.length === 0) needed = kind.required();   // today's, so that the natives of a release older than the list are looked at all the same
    for (const { packed, rid } of needed.filter((some) => some.native)) {
      const record = read(packedRecord(rid));
      let found;
      try { found = judge({ rid, name: path.posix.basename(packed), bytes: read(packed), record: record && parseRecord(record) }, () => kind.inputsOf(rid, tree)); }
      catch (error) { found = { why: `cannot be compared by this checkout's tools, which are another release's: ${error.message}` }; }
      const { state, why } = found;
      told.push(`    ${packed}  ${state === 'current' ? 'built from them' : `✖ ${why}`}`);
      if (state !== 'current') off(`${packed}: ${why}`);
    }
    for (const { packed } of needed) if (!names.includes(packed) && !packed.includes('/native/')) off(`lacks ${packed}`);
    for (const name of names) if (nativeFolder.test(name) && !needed.some((some) => some.packed === name)) off(`carries ${name}, which its csproj does not ask for`);
  }

  for (const { file, id, version, manifest, names, at } of tarballs) {
    told.push(`${id} ${version}, names no commit, sha256=${sha256(fs.readFileSync(at))}`);
    if (!/^\d+\.\d+\.\d+$/.test(version)) wrong.push(`${file}: ${version} is a version for trying things out, not a release's`);
    for (const entry of entryPoints(manifest)) if (!names.includes(`package/${entry}`)) wrong.push(`${file}: lacks ${entry}, which its package.json names`);
  }

  // ── The set.
  if (all.length === 0) wrong.push('there is no package here');
  for (const [what, values] of [['versions', all.map((one) => one.version)], ['commits', nupkgs.map((one) => one.commit ?? 'none')]]) {
    const distinct = [...new Set(values)];
    if (distinct.length > 1) wrong.push(`packages of ${distinct.length} ${what} are together: ${distinct.join(', ')}`);
  }
  const expected = everyId();
  for (const id of new Set(all.map((one) => one.id))) {
    const those = all.filter((one) => one.id === id);
    if (those.length > 1) wrong.push(`${id} is there ${those.length} times: ${those.map((one) => one.file).join(', ')}`);
    if (!expected.includes(id)) wrong.push(`${id} is no package of a release`);
  }
  if (whole) for (const id of expected) if (!all.some((one) => one.id === id)) wrong.push(`${id} is not there, and a release has it`);
  for (const file of some('.snupkg')) if (!files.includes(file.replace(/\.snupkg$/, '.nupkg'))) wrong.push(`${path.basename(file)} has no package beside it`);
  return { told, wrong };
}

/** The packages a command line names: a folder's, as a whole release, or the files themselves. */
export function inspected(names) {
  const [first = path.join(repo, ...config.packagesDir.split('/'))] = names;
  if (names.length <= 1 && fs.existsSync(first) && fs.statSync(first).isDirectory()) {
    return { files: fs.readdirSync(first).filter((name) => /\.(nupkg|snupkg|tgz)$/.test(name)).sort().map((name) => path.resolve(first, name)), whole: true };
  }
  const gone = [first, ...names.slice(1)].filter((name) => !fs.existsSync(name) || !/\.(nupkg|snupkg|tgz)$/.test(name));
  if (gone.length) throw new Error(`no package, and no folder of them: ${gone.join(', ')}`);
  return { files: names.map((name) => path.resolve(name)), whole: false };
}
