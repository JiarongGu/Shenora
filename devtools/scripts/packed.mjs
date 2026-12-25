// What a made package really holds, read from the .nupkg. Every build in this repository resolves the kit from the source tree, so a
// package that lost a file, or took an old one, is green everywhere here and fails at its consumer. `dev.mjs pack` asks these of what
// it packed, and consumer.mjs of what it hands its app. Whether a set of packages, wherever it was made, is one release's whole and
// each part of it that release's own is package-origin.mjs.
//
// Each check answers `{ said, wrong }`: a line for what it looked at, and one for each thing that is not right. A check that finds
// nothing to look at says that too, or its clean answer could not be told from one that never ran.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { inflateRawSync } from 'node:zlib';
import { repo } from './cef-cache.mjs';
import { machineOf, required, targets } from './chromium-natives.mjs';

/**
 * The entries of a zip, read from its central directory: each one's name, and where its bytes are.
 *
 * Hand-rolled because devtools has no dependencies. ⚠ Zip64 is not handled; it announces itself with
 * 0xffff entries and we say so rather than silently reporting a short list, because a check that quietly
 * inspects less than it claims is the failure mode these gates exist to prevent.
 */
export function zipEntries(file) {
  const buf = fs.readFileSync(file);
  let eocd = -1;
  for (let i = buf.length - 22; i >= 0 && i > buf.length - 66_000; i--) {
    if (buf.readUInt32LE(i) === 0x06054b50) { eocd = i; break; }
  }
  if (eocd < 0) throw new Error(`${path.basename(file)}: no zip end-of-central-directory record`);
  const count = buf.readUInt16LE(eocd + 10);
  if (count === 0xffff) throw new Error(`${path.basename(file)}: Zip64, which this reader does not handle`);

  const entries = [];
  let at = buf.readUInt32LE(eocd + 16);
  for (let i = 0; i < count; i++) {
    if (buf.readUInt32LE(at) !== 0x02014b50) throw new Error(`${path.basename(file)}: bad central header at ${at}`);
    const nameLen = buf.readUInt16LE(at + 28);
    const extraLen = buf.readUInt16LE(at + 30);
    const commentLen = buf.readUInt16LE(at + 32);
    entries.push({
      // Packed on Linux or a Mac, as consumer.mjs does there, NuGet writes `tools//linux-x64/…` for a folder it searched, and unpacks it
      // as one slash. The release packs on Windows, where there is one.
      name: buf.toString('utf8', at + 46, at + 46 + nameLen).replace(/[\\/]+/g, '/'),
      method: buf.readUInt16LE(at + 10),
      size: buf.readUInt32LE(at + 20),
      local: buf.readUInt32LE(at + 42),
    });
    at += 46 + nameLen + extraLen + commentLen;
  }
  return { buf, entries };
}

/** The bytes of one entry, inflated. Stored and deflated only. */
export function bytesOf(file, buf, entry) {
  if (buf.readUInt32LE(entry.local) !== 0x04034b50) throw new Error(`${path.basename(file)}: bad local header for ${entry.name}`);
  const start = entry.local + 30 + buf.readUInt16LE(entry.local + 26) + buf.readUInt16LE(entry.local + 28);
  const bytes = buf.subarray(start, start + entry.size);
  if (entry.method === 0) return bytes;
  if (entry.method === 8) return inflateRawSync(bytes);
  throw new Error(`${path.basename(file)}: ${entry.name} uses compression method ${entry.method}`);
}

/**
 * The packages of a folder, or the one file of it named, each known by its own .nuspec, whatever its file is called.
 * @returns {{file: string, id: string, version: string, nuspec: string, names: string[], read: (name: string) => Buffer | undefined}[]}
 */
export function packagesIn(folder, only = undefined) {
  return (only ? [only] : fs.readdirSync(folder).filter((name) => name.endsWith('.nupkg')).sort()).map((name) => {
    const file = path.join(folder, name);
    const { buf, entries } = zipEntries(file);
    const read = (wanted) => {
      const entry = entries.find((one) => one.name === wanted);
      return entry && bytesOf(file, buf, entry);
    };
    const names = entries.map((entry) => entry.name);
    const nuspec = read(names.find((one) => one.endsWith('.nuspec') && !one.includes('/')))?.toString('utf8');
    if (!nuspec) throw new Error(`${name} has no .nuspec at its root`);
    const [id, version] = ['id', 'version'].map((tag) => new RegExp(`<${tag}>([^<]+)</${tag}>`).exec(nuspec)?.[1]);
    return { file: name, id, version, nuspec, names, read };
  });
}

/** The files beside it that a targets file names. */
export function namedBy(text) {
  return [...text.matchAll(/\$\(MSBuildThisFileDirectory\)([A-Za-z0-9_./\\-]+)/g)].map(([, name]) => name.replace(/\\/g, '/'))
    .filter((name) => !name.startsWith('..'));   // out of the folder, as Shenora.Chromium's go to tools/ by a RID only the app knows: chromiumNatives looks at those
}

/**
 * 🔴 EVERY FILE A SHIPPED `.targets` NAMES MUST BE INSIDE THE SHIPPED PACKAGE.
 *
 * This exists because that invariant broke and nothing noticed: `Shenora.iOS.csproj` packed
 * `ShenoraLiveActivity.swift` by NAME — correct when it was the only Swift file — and was never extended
 * when two more landed. `ShenoraBuildLiveActivityShim` compiles them for EVERY consuming iOS app, so the
 * next release would have failed every adopter's build at `swiftc: no such file or directory`, naming a
 * path inside the nupkg.
 *
 * ⚠ **NO PROJECT-REFERENCE CHECK CAN SEE THIS**, which is the whole point of putting it here rather than in
 * a unit test: this repo's own builds resolve these folders from the SOURCE tree, so the sample and
 * every gate stayed green. It is the same layer as the 0.9.0 defect (five undefined symbols in a published
 * package), and the same lesson — read the artifact, do not trust "Build succeeded".
 *
 * The referenced paths come from the SOURCE targets rather than the packed copy; what is asserted is that the
 * package CARRIES them.
 */
export function buildAssets(packages) {
  const said = [];
  const wrong = [];
  for (const { file, id, names } of packages) {
    for (const folder of ['build', 'buildTransitive']) {
      const source = path.join(repo, 'src', id, folder);
      if (!fs.existsSync(source)) continue;
      const referenced = new Set();
      for (const entry of fs.readdirSync(source)) {
        if (!entry.endsWith('.targets') && !entry.endsWith('.props')) continue;
        for (const name of namedBy(fs.readFileSync(path.join(source, entry), 'utf8'))) referenced.add(name);
        referenced.add(entry);
      }
      const missing = [...referenced].filter((name) => !names.includes(`${folder}/${name}`)).sort();
      for (const name of missing) wrong.push(`${file} is missing ${folder}/${name}, which its own targets name: a consumer resolves it from the PACKAGE, so their build fails where ours cannot`);
      if (missing.length === 0) said.push(`${file} carries all ${referenced.size} file(s) its ${folder}/ targets name`);
    }
  }
  if (said.length === 0 && wrong.length === 0) said.push('no package ships a build targets file — nothing to check');
  return { said, wrong };
}

/** The version a managed assembly was built as, and the commit it says it was built from, from its version resource. */
export function builtAs(assembly) {
  const key = Buffer.from('ProductVersion\0', 'utf16le');
  const at = assembly.indexOf(key);
  if (at < 0) return {};
  const [, version, commit] = /^\0*([^\0+]+)(?:\+([^\0]+))?/.exec(assembly.toString('utf16le', at + key.length, at + key.length + 256)) ?? [];
  return { version, commit };
}

/**
 * What Shenora.Chromium carries beside its Windows build is what its csproj requires, whole and in its place: each native half a
 * binary of its RID's machine and the very file that was staged (so what was judged is what ships), and each binding this version's.
 * Nothing in a build notices any of it: an app meets a wrong one on another OS, or as a feature that never shows.
 * @param {string} artifacts the staging folder the package was made from.
 * @param {{standIns?: string[]}} options files a caller put there knowing they are none, by their name in the staging folder.
 */
export function chromiumNatives(packages, artifacts, { standIns = [] } = {}) {
  const said = [];
  const wrong = [];
  for (const { file, id, version, names, read } of packages) {
    if (id !== 'Shenora.Chromium') continue;
    const needed = required();
    const off = [];
    for (const { file: staged, packed, rid, native } of needed) {
      const bytes = read(packed);
      if (!bytes) { off.push(`does not carry ${packed}`); continue; }
      if (native && !standIns.includes(staged) && machineOf(bytes) !== targets[rid].machine) off.push(`carries ${packed}, which is no ${rid} binary`);
      if (!native && builtAs(bytes).version !== version) off.push(`carries ${packed} as ${builtAs(bytes).version ?? 'an unknown version'} built it, not ${version}`);
      const source = path.join(artifacts, staged);
      if (!fs.existsSync(source) || !fs.readFileSync(source).equals(bytes)) off.push(`carries ${packed}, which is not the staged one`);
    }
    for (const name of names) {
      if (name.startsWith('tools/') && !needed.some((one) => one.packed === name)) off.push(`carries ${name}, which its csproj does not ask for`);
    }
    for (const line of off) wrong.push(`${file} ${line}`);
    if (off.length === 0) said.push(`${file} carries the ${needed.length} native halves and bindings it needs, as they were staged${standIns.length ? `, ${standIns.length} of them stood in for` : ''}`);
  }
  return { said, wrong };
}

/**
 * Every dependency floor a package ships is the one the tree DECLARES: a literal in src/Directory.Packages.props,
 * or `version`, the packages' own, for a Shenora.* package.
 *
 * A floor declared through a property is the PACKING machine's, not the kit's. `$(MauiVersion)` is the installed
 * workload's, so Shenora.Android and Shenora.iOS 0.17.0 required MAUI 10.0.110 because the release runner had just
 * installed it, where 0.16.0 required 10.0.20 — and an app on a 10.0.20 workload stopped restoring (NU1605).
 */
export function dependencyFloors(packages, version) {
  const declared = new Map();
  const props = fs.readFileSync(path.join(repo, 'src', 'Directory.Packages.props'), 'utf8');
  for (const m of props.matchAll(/<PackageVersion\s+Include="([^"]+)"\s+Version="([^"]+)"/g)) declared.set(m[1], m[2]);

  const said = [];
  const wrong = [];
  for (const { file, nuspec } of packages) {
    const off = [];
    let count = 0;
    for (const [, id, floor] of nuspec.matchAll(/<dependency\s+id="([^"]+)"\s+version="([^"]+)"/g)) {
      count++;
      const want = id === 'Shenora' || id.startsWith('Shenora.') ? version : declared.get(id);
      if (want === undefined) off.push(`${id} ${floor}: not declared in src/Directory.Packages.props`);
      else if (want.includes('$(')) off.push(`${id} ${floor}: declared as ${want}, which is the packing machine's value, not the kit's — declare a literal`);
      else if (floor !== want) off.push(`${id} ${floor}: the tree declares ${want}`);
    }
    for (const line of off) wrong.push(`${file} ships a dependency floor the tree does not declare: ${line}`);
    if (off.length === 0) said.push(`${file}: ${count} dependency floor(s), each the declared one`);
  }
  return { said, wrong };
}
