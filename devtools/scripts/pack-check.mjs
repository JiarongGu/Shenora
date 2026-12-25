// Does `dev.mjs pack` tell a native half of this tree from one of another, and see what a package really carries, and does `pack --inspect`
// tell a release's packages from others? Asked of copies of the
// sources and of packages made up here, so it packs nothing, builds nothing, and leaves the staging folder and publish/ alone.
//
//   node devtools/dev.mjs pack --check      a second or two, on any OS
//
// Both ways, for each: it must say what is wrong, and stay quiet where a release or an unrelated edit gives it nothing to say.
import fs from 'node:fs';
import path from 'node:path';
import { gzipSync } from 'node:zlib';
import config from '../project.config.mjs';
import { repo } from './cef-cache.mjs';
import * as natives from './chromium-natives.mjs';
import * as launcher from './launcher-natives.mjs';
import { STAND_IN, packedRecord, writeRecord } from './native-record.mjs';
import { inspect } from './package-origin.mjs';
import { buildAssets, chromiumNatives, packagesIn } from './packed.mjs';

const scratch = path.join(repo, 'devtools', '_build', 'pack-check');
fs.rmSync(scratch, { recursive: true, force: true });

let failed = 0;
const check = (ok, what, detail = '') => {
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}${ok || !detail ? '' : `\n      ${detail}`}`);
  if (!ok) failed++;
};
const write = (file, bytes) => { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, bytes); };

/** A copy of the kit's native sources as one checkout has them: another machine's line endings, and edits. */
function tree(name, { eol = '\n', edits = {} } = {}) {
  const root = path.join(scratch, name);
  for (const folder of ['src/Shenora.Chromium/native', 'src/Shenora.Launcher/include/shenora', 'src/Shenora.Launcher/src', 'src/Shenora.Launcher/third_party']) {
    for (const file of fs.readdirSync(path.join(repo, folder))) copy(`${folder}/${file}`);
  }
  for (const file of ['src/Shenora.Chromium/Shenora.Chromium.csproj', 'src/Shenora.Chromium/cef.json', 'devtools/scripts/cef-native.mjs', 'src/Shenora.Launcher/Shenora.Launcher.csproj',
    'src/Shenora.Launcher/CMakeLists.txt', 'src/Shenora.Launcher/cmake/ShenoraStartupScreen.cmake', 'src/Shenora.Launcher/template/main.cpp']) copy(file);
  function copy(file) {
    const text = fs.readFileSync(path.join(repo, file), 'utf8').replace(/\r\n/g, '\n');
    write(path.join(root, file), `${edits[file] ?? ''}${text}`.replace(/\n/g, eol));
  }
  return root;
}

/** A file that says it is a binary of a RID's machine, and is otherwise `seed`. */
function binary(rid, seed = '') {
  const { os, machine } = natives.targets[rid];
  const bytes = Buffer.alloc(256);
  bytes.write(`${rid} ${seed}`, 160);
  if (os === 'linux') { bytes.writeUInt32BE(0x7f454c46, 0); bytes.writeUInt16LE(machine, 18); }
  else if (os === 'darwin') { bytes.writeUInt32LE(0xfeedfacf, 0); bytes.writeUInt32LE(machine, 4); }
  else { bytes.writeUInt16LE(0x5a4d, 0); bytes.writeUInt32LE(0x80, 0x3c); bytes.writeUInt32BE(0x50450000, 0x80); bytes.writeUInt16LE(machine, 0x84); }
  return bytes;
}

/** A managed assembly's version resource, as far as anything here reads it. */
const assembly = (version) => Buffer.concat([Buffer.from('MZ'), Buffer.alloc(80), Buffer.from('ProductVersion\0\0', 'utf16le'), Buffer.from(`${version}\0`, 'utf16le'), Buffer.alloc(40)]);

const root = tree('tree');
const required = natives.required(root);

/** A staging folder with every required file, recorded by a build of `from` as cef-native records one. */
function staged(name, from, { version = '1.2.3', recorded = true } = {}) {
  const artifacts = path.join(scratch, name);
  for (const { file, rid, native } of required) write(path.join(artifacts, file), native ? binary(rid, path.basename(file)) : assembly(version));
  if (recorded) for (const rid of Object.keys(natives.targets)) natives.record?.(artifacts, rid, natives.inputsOf(rid, from));
  return artifacts;
}

/** What `pack` would do: which RIDs it has built, and what it says is left. */
async function judged(artifacts, { rids = Object.keys(natives.targets), build = () => {}, of = root } = {}) {
  const built = [];
  const left = await natives.ready(artifacts, { root: of, rids, build: (rid) => { built.push(rid); return build(rid); } });
  const list = (some) => [...new Set(some.map((one) => one.rid))].sort().join(' ');
  return { built: built.sort().join(' '), missing: list(left.missing), doubtful: list(left.doubtful), why: left.doubtful.map((one) => one.why).join(' | ') };
}
const all = Object.keys(natives.targets).sort().join(' ');
const told = (it) => JSON.stringify(it);

// ── What is staged, against the tree.
{
  const it = await judged(staged('delivered', tree('elsewhere', { eol: '\r\n' })), { rids: [] });
  check(it.missing === '' && it.doubtful === '', "a release: what its jobs built of the same commit, checked out with other line endings, is this tree's", told(it));
}
{
  const it = await judged(staged('same', root));
  check(it.built === '' && it.doubtful === '', 'staged from this tree: nothing is built again, and nothing is said', told(it));
}
{
  const older = staged('older', tree('before', { edits: { 'src/Shenora.Chromium/native/shim_win.cpp': '// as it was\n' } }));
  const it = await judged(older, { rids: ['win-x64'] });
  check(it.built === 'win-x64', "a shim of an older source is built again, and no other OS's native is touched", told(it));
  check(it.doubtful === 'win-arm64 win-x64' && it.why.includes('shim_win.cpp'), 'one that could not be built is packed and said, with the source that differs', told(it));
  const release = await judged(older, { rids: [] });
  check(release.built === '', 'a release builds none of its own', told(release));
  const again = await judged(older, { rids: ['win-x64', 'win-arm64'], build: (rid) => natives.record?.(older, rid, natives.inputsOf(rid, root)) });
  check(again.built === 'win-arm64 win-x64' && again.doubtful === '', 'built again, it is this tree\'s', told(again));
}
{
  const it = await judged(staged('header', tree('before-header', { edits: { 'src/Shenora.Launcher/include/shenora/startup_screen.hpp': '// as it was\n' } })), { rids: [] });
  check(it.doubtful === all, "a header the update launcher shares with every starter and the shim counts for each", told(it));
  const other = await judged(staged('unrelated', tree('before-unrelated', { edits: { 'src/Shenora.Launcher/src/updater.cpp': '// as it was\n', 'src/Shenora.Launcher/include/shenora/updater.hpp': '// as it was\n' } })), { rids: [] });
  check(other.doubtful === '', 'a launcher source no native half is built from does not', told(other));
  const mac = await judged(staged('mac', tree('before-mac', { edits: { 'src/Shenora.Chromium/native/starter_mac.mm': '// as it was\n' } })), { rids: [] });
  check(mac.doubtful === 'osx-arm64 osx-x64', "a macOS source counts for the macOS natives alone", told(mac));
}
{
  const it = await judged(staged('unrecorded', root, { recorded: false }), { rids: ['win-x64'] });
  check(it.built === 'win-x64' && it.doubtful === all, 'one nobody recorded is not taken for this tree\'s', told(it));
  const swapped = staged('swapped', root);
  write(path.join(swapped, 'runtimes/linux-x64/native/shenora_chromium_helper'), binary('linux-x64', 'from somewhere else'));
  const other = await judged(swapped, { rids: [] });
  check(other.doubtful === 'linux-x64', "a record is good for the file it was written for, not for one copied over it", told(other));
  fs.rmSync(path.join(swapped, 'runtimes/osx-x64/native/shenora_chromium_starter'));
  const gone = await judged(swapped, { rids: [] });
  check(gone.missing === 'osx-x64', 'one that is not there is missing, never made up', told(gone));
}

// ── What a package carries.
/** A .nupkg of these entries, stored. */
function nupkg(folder, entries, version = '1.2.3', { id = 'Shenora.Chromium', commit = '' } = {}) {
  const parts = [];
  const central = [];
  let at = 0;
  const all = { [`${id}.nuspec`]: `<package><metadata><id>${id}</id><version>${version}</version><repository type="git" commit="${commit}" /></metadata></package>`, ...entries };
  for (const [name, content] of Object.entries(all)) {
    const bytes = Buffer.from(content);
    const head = Buffer.alloc(30);
    head.writeUInt32LE(0x04034b50, 0); head.writeUInt32LE(bytes.length, 18); head.writeUInt32LE(bytes.length, 22); head.writeUInt16LE(Buffer.byteLength(name), 26);
    const entry = Buffer.alloc(46);
    entry.writeUInt32LE(0x02014b50, 0); entry.writeUInt32LE(bytes.length, 20); entry.writeUInt32LE(bytes.length, 24); entry.writeUInt16LE(Buffer.byteLength(name), 28); entry.writeUInt32LE(at, 42);
    parts.push(head, Buffer.from(name), bytes);
    central.push(entry, Buffer.from(name));
    at += 30 + Buffer.byteLength(name) + bytes.length;
  }
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(Object.keys(all).length, 10); end.writeUInt32LE(at, 16);
  write(path.join(scratch, folder, `${id}.${version}.nupkg`), Buffer.concat([...parts, ...central, end]));
  return packagesIn(path.join(scratch, folder));
}
const artifacts = staged('for-the-package', root);
const targetsOf = Object.fromEntries(fs.readdirSync(path.join(repo, 'src/Shenora.Chromium/build')).map((name) => [`build/${name}`, 'targets']));
const whole = { ...targetsOf, 'lib/net10.0/Shenora.Chromium.dll': assembly('1.2.3+abc'), ...Object.fromEntries(required.map(({ file, packed }) => [packed, fs.readFileSync(path.join(artifacts, file))])) };
const without = (name) => Object.fromEntries(Object.entries(whole).filter(([one]) => one !== name));
const carried = (name, entries, options) => chromiumNatives(nupkg(name, entries), artifacts, options);
const says = ({ wrong }, ...words) => wrong.length === 1 && words.every((word) => wrong[0].includes(word));
{
  const it = carried('whole', whole);
  check(it.wrong.length === 0 && it.said.length > 0, 'a whole package passes, and says what was looked at', told(it));
  const helper = 'tools/linux-x64/native/shenora_chromium_helper';
  const lost = carried('lost', without(helper));
  check(says(lost, helper), 'a native the package lost is named', told(lost));
  const standIn = 'tools/osx-x64/native/shenora_chromium_starter';
  const text = carried('stand-in', { ...whole, [standIn]: 'not built on this machine' });
  check(text.wrong.some((line) => line.includes(standIn) && line.includes('osx-x64')), 'text standing in for a binary is no binary', told(text));
  const swapped = carried('swapped-arch', { ...whole, [helper]: binary('linux-arm64') });
  check(swapped.wrong.some((line) => line.includes(helper) && line.includes('linux-x64')), "another machine's binary under a RID is found by what it is", told(swapped));
  const binding = 'runtimes/linux/lib/net10.0/Shenora.Chromium.dll';
  const old = carried('old-binding', { ...whole, [binding]: assembly('0.21.1+abc') });
  check(old.wrong.some((line) => line.includes(binding) && line.includes('0.21.1')), 'a binding of another release is found by its own version', told(old));
  const stray = carried('stray', { ...whole, 'tools/win-x64/native/shenora_chromium_shim.pdb': 'x' });
  check(says(stray, 'shenora_chromium_shim.pdb'), 'a file nobody asked for is named', told(stray));
}
{
  const it = buildAssets(nupkg('targets', whole));
  check(it.wrong.length === 0 && it.said.some((line) => line.includes('build/')), "build/ targets are looked at, not only buildTransitive/", told(it));
  const lost = buildAssets(nupkg('lost-targets', without('build/Shenora.Chromium.Cef.g.targets')));
  check(says(lost, 'build/Shenora.Chromium.Cef.g.targets'), 'and one that imports a file the package lost is found', told(lost));
}

// ── The launcher, by the same record.
/** A staging folder with both launchers, recorded by a build of `from`. */
function launchers(name, from) {
  const artifacts = path.join(scratch, name);
  for (const { file, rid } of launcher.required(root)) {
    write(path.join(artifacts, file), binary(rid, 'launcher'));
    writeRecord(artifacts, rid, [path.basename(file)], launcher.inputsOf(rid, from));
  }
  return artifacts;
}
{
  const same = launchers('launchers', tree('elsewhere-launcher', { eol: '\r\n' }));
  const it = launcher.look(same, root);
  check(it.missing.length === 0 && it.doubtful.length === 0, "the launchers a release's jobs built of the same commit are this tree's", told(it));
  const older = launcher.look(launchers('launchers-older', tree('before-launcher', { edits: { 'src/Shenora.Launcher/src/updater.cpp': '// as it was\n' } })), root);
  check(older.doubtful.length === 2 && older.doubtful[0].why.includes('updater.cpp'), 'those of an older source are not, by the source that differs', told(older));
  fs.rmSync(path.join(same, 'runtimes/linux-x64'), { recursive: true });
  const half = launcher.look(same, root);
  check(half.missing.map((one) => one.rid).join() === 'linux-x64', 'a package of one launcher of the two is never made', told(half));
}

// ── A made set, as a release's.
{
  const commit = 'c0ffee'.padEnd(40, '0');
  const other = 'decade'.padEnd(40, '0');
  const stagedLaunchers = launchers('launchers-for-the-set', root);
  const packed = (artifacts, needed) => ({
    ...Object.fromEntries(needed.map(({ file, packed: name }) => [name, fs.readFileSync(path.join(artifacts, file))])),
    ...Object.fromEntries(needed.filter((one) => one.native).map(({ rid }) => [packedRecord(rid), fs.readFileSync(path.join(artifacts, 'runtimes', rid, 'built-from.json'))])),
  });
  /** An npm tarball of these files. */
  const tgz = (folder, manifest, names) => {
    const parts = Object.entries({ 'package.json': JSON.stringify(manifest), ...Object.fromEntries(names.map((name) => [name, 'x'])) }).flatMap(([name, text]) => {
      const head = Buffer.alloc(512);
      head.write(`package/${name}`); head.write(text.length.toString(8).padStart(11, '0'), 124); head.write('0', 156);
      return [head, Buffer.concat([Buffer.from(text), Buffer.alloc((512 - (text.length % 512)) % 512)])];
    });
    write(path.join(scratch, folder, `${manifest.name.replace('@', '').replace('/', '-')}-${manifest.version}.tgz`), gzipSync(Buffer.concat([...parts, Buffer.alloc(1024)])));
  };
  /** A release's folder, with `change` made to what each package is made of; null leaves one out. */
  const set = (folder, change = (id, one) => one) => {
    for (const id of config.packableProjects.map((one) => path.basename(one))) {
      const one = change(id, { version: '1.2.3', commit, entries: id === 'Shenora.Launcher' ? packed(stagedLaunchers, launcher.required(root))
        : { [`lib/net10.0/${id}.dll`]: assembly(`1.2.3+${commit}`), ...(id === 'Shenora.Chromium' ? { ...targetsOf, ...packed(artifacts, required),
          'runtimes/osx/lib/net10.0/Shenora.Chromium.dll': assembly(`1.2.3+${commit}`), 'runtimes/linux/lib/net10.0/Shenora.Chromium.dll': assembly(`1.2.3+${commit}`) } : {}) } });
      if (one) nupkg(folder, one.entries, one.version, { id, commit: one.commit });
    }
    for (const name of ['@shenora/react', '@shenora/cli']) {
      const one = change(name, { names: ['dist/index.js'] });
      if (one) tgz(folder, { name, version: '1.2.3', main: './dist/index.js' }, one.names);
    }
    return fs.readdirSync(path.join(scratch, folder)).map((name) => path.join(scratch, folder, name));
  };
  const asked = (files, treeOfCommit = (one) => (one === commit ? root : undefined)) => inspect(files, { whole: true, treeOfCommit });
  const only = (id, edit) => (one, made) => (one === id ? edit(made) : made);
  const finds = (name, change, what, ...words) => {
    const { wrong } = asked(set(name, change));
    check(wrong.length > 0 && words.every((word) => wrong.some((line) => line.includes(word))), what, told(wrong));
  };

  const good = asked(set('release'));
  check(good.wrong.length === 0 && good.told.some((line) => line.includes('built from them')), "a whole release's packages pass, each native by the sources of the commit", told(good.wrong));
  const standIn = 'tools/osx-arm64/native/shenora_chromium_starter';
  finds('with-stand-in', only('Shenora.Chromium', (made) => ({ ...made, entries: { ...made.entries, [standIn]: STAND_IN } })), 'a stand-in under a version of a release is named', standIn, 'stand-in');
  finds('no-record', only('Shenora.Chromium', (made) => { const { [packedRecord('osx-x64')]: _, ...entries } = made.entries; return { ...made, entries }; }),
    'a native whose record the package lost is not taken on trust', 'tools/osx-x64/native/shenora_chromium_helper: nothing says');
  finds('older-launcher', only('Shenora.Launcher', (made) => ({ ...made, entries: packed(path.join(scratch, 'launchers-older'), launcher.required(root)) })),
    'a launcher of older sources than the commit is found, by the source', 'shenora-launcher.exe', 'updater.cpp');
  finds('one-out', only('Shenora.Launcher', () => null), 'a package left out is named', 'Shenora.Launcher is not there');
  finds('mixed', only('Shenora.Windows', (made) => ({ version: '1.2.2', commit: other, entries: { 'lib/net10.0/Shenora.Windows.dll': assembly(`1.2.2+${other}`) } })), "another release's package among them is found", '2 versions', '2 commits');
  finds('old-assembly', only('Shenora', (made) => ({ ...made, entries: { 'lib/net10.0/Shenora.dll': assembly(`1.2.3+${other}`) } })), 'an assembly of another commit under the right version is found', 'lib/net10.0/Shenora.dll was built as 1.2.3 of decade');
  finds('edited', only('Shenora', (made) => ({ ...made, commit: `${commit}-dirty`, entries: { 'lib/net10.0/Shenora.dll': assembly(`1.2.3+${commit}-dirty`) } })), 'a package of edited sources is known by its own word', 'in no commit');
  finds('empty-npm', only('@shenora/cli', () => ({ names: [] })), 'an npm package without its build is found', 'shenora-cli', 'lacks dist/index.js');
  const unknown = asked(set('unknown-commit'), () => undefined);
  check(unknown.wrong.length === 2 && unknown.wrong.every((line) => line.includes('not in this clone')), 'a commit this clone has not is said, never passed over', told(unknown.wrong));
}

fs.rmSync(scratch, { recursive: true, force: true });
console.log(failed === 0 ? '\nPACK CHECK: RESULT PASS' : `\nPACK CHECK: RESULT FAIL (${failed})`);
process.exitCode = failed === 0 ? 0 : 1;
