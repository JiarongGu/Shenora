// A whole set of the kit's packages of the working tree, kept, for an app that has nothing else of this repository: to be started, handed
// out, updated and mended from.
//
//   node devtools/dev.mjs candidate               pack all of it, then follow the guide on the very packages
//   node devtools/dev.mjs candidate --no-phone    the same, with the phones' packages made and no phone's app built
//   node devtools/dev.mjs candidate --pack-only   pack all of it, and leave the trying to `consumer new --packages <folder>`
//
// It leaves devtools/_candidate/<version>/ : packages/ (every NuGet package and both npm tarballs), new-app.md (the guide, at this version),
// nuget.config, README.md (what it is good for, and how it is used) and logs/. Nothing of the tree changes, and nothing enters the machine's
// NuGet cache.
//
// ⚠ Not a release and never published, which its version says and `pack --inspect` too. It is packed as consumer.mjs packs, and not by
// `pack`: a machine cannot build every OS's natives, and those it has no build of are stood in for here and named in README.md. The
// workflow's own set is release.yml's `packages` artifact, and `consumer new --packages` takes that one as well.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { repo } from './cef-cache.mjs';
import { buildable } from './chromium-natives.mjs';
import { read, workFolder, workshop, write } from './consumer-packages.mjs';
import { sha256 } from './native-record.mjs';
import { inspect, inspected } from './package-origin.mjs';

const args = process.argv.slice(2);
if (process.platform !== 'win32' || args.some((arg) => !['--no-phone', '--pack-only'].includes(arg))) {
  console.error('candidate: it is made on Windows, where Shenora.Windows is built; the options are --no-phone and --pack-only.');
  process.exit(2);
}

const { version, at, failures, check, packNuGet, packLauncher, packNpm } = workshop(workFolder('candidate'), `win-${process.arch}`, { label: 'candidate' });
const kept = path.join(repo, 'devtools', '_candidate', version);
const keep = (...parts) => path.join(kept, ...parts);
const started = Date.now();
console.log(`candidate ${version}`);

/** What a set lacks for being a release, by what it comes down to, for a person to read. */
function notes(wrong) {
  const natives = wrong.map((line) => /: ((?:tools|runtimes)\/([^/]+)\/native\/\S+): (.*)$/.exec(line)).filter(Boolean);
  return natives.map(([, file, rid, why]) => `- \`${file}\` (${rid}): ${why}`);
}

/** The packages, moved out of the working folder, with what somebody who gets only this folder needs beside them. */
function put() {
  fs.mkdirSync(keep('packages'), { recursive: true });
  for (const name of fs.readdirSync(at('feed'))) fs.copyFileSync(at('feed', name), keep('packages', name));
  const { files } = inspected([keep('packages')]);
  const { told, wrong } = inspect(files, { whole: true });
  write(keep('logs', 'inspect.log'), [...told, '', 'What keeps it from being published:', ...wrong, ''].join('\n'));
  // Of edited sources, on this machine and under a label: that is what a candidate is. Anything else is a package that is not whole.
  const expected = /is a version for trying things out|made from sources that are in no commit|was built as .* which its package is not|: (tools|runtimes)\/[^/]+\/native\//;
  const short = wrong.filter((line) => !expected.test(line));
  check(short.length === 0, `the set is whole: ${files.filter((file) => !file.endsWith('.snupkg')).length} packages of one version`, short);

  write(keep('nuget.config'), `<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="shenora-candidate" value="packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="shenora-candidate"><package pattern="Shenora" /><package pattern="Shenora.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
`);
  write(keep('new-app.md'), read(path.join(repo, 'docs', 'guides', 'new-app.md'))
    .replace(/(<PackageReference Include="Shenora[^"]*" Version=")[^"]+"/g, `$1${version}"`)
    // Its neighbours are not here.
    .replace(/\]\((\.\.\/)?([\w./-]+\.md)/g, (_, up, file) => `](https://github.com/JiarongGu/Shenora/blob/main/docs/${up ? '' : 'guides/'}${file}`));

  const other = notes(wrong);
  write(keep('README.md'), `# Shenora ${version}, a candidate

Every package of the kit, made from one working tree on one machine. It is for trying the next release in an app before there is one. It is
not a release: do not push it anywhere, and do not ship an app built on it.

## Use it

1. Follow \`new-app.md\`: every file of a small app, which already asks for this version. An app you have takes the version the same way.
2. Put \`nuget.config\` above the app's projects, with \`packages\` in it made the path of this \`packages\` folder. The kit then comes from there alone.
3. Where the guide installs an npm package, install the file:
   \`npm install <this folder>/packages/shenora-react-${version}.tgz\`, and \`npm install -D <this folder>/packages/shenora-cli-${version}.tgz\`.

Step 6 of the guide is the rest: one command makes the app's release, which is installed by unpacking it, updates itself, and is mended from a
damaged file by its next start, or by unpacking the release again.

To undo all of it, set the version back; NuGet keeps the packages below \`~/.nuget/packages/shenora*/${version}\`.

## What it is good for

An app on an OS whose log is in \`logs/\` and ends in \`RESULT PASS\`. ${other.length ? `Not for these, which this machine has no build of this tree for:

${other.join('\n')}` : 'Every native half in it is of this tree.'}

## The packages

| File | sha256 |
|---|---|
${files.map((file) => `| \`${path.basename(file)}\` | \`${sha256(fs.readFileSync(file))}\` |`).join('\n')}
`);
}

/** Follow the guide on what was kept, as somebody who has only that. */
function tryIt() {
  return new Promise((resolve) => {
    const log = fs.createWriteStream(keep('logs', `consumer-new-win-${process.arch}.log`));
    const child = spawn(process.execPath, [path.join(repo, 'devtools', 'scripts', 'consumer-new.mjs'), ...args.filter((arg) => arg === '--no-phone'), '--packages', keep('packages')], { cwd: repo, stdio: ['ignore', 'pipe', 'pipe'] });
    for (const stream of [child.stdout, child.stderr]) stream.on('data', (text) => { process.stdout.write(text); log.write(text); });
    child.on('close', (code) => log.end(() => resolve(code === 0)));
  });
}

try {
  await Promise.all([packNuGet(['Shenora.Windows', 'Shenora.Android', 'Shenora.iOS'], true, buildable()), packLauncher(), packNpm('src/Shenora.React'), packNpm('src/Shenora.Cli')]);
  put();
  if (!args.includes('--pack-only')) check(await tryIt(), 'an app was made, handed out, updated and mended from these packages alone');
} catch (error) {
  check(false, error.message);
}
console.log(`\n${kept} (${Math.round((Date.now() - started) / 1000)} s)`);
console.log(failures.length === 0 ? 'CANDIDATE: RESULT PASS' : `CANDIDATE: RESULT FAIL (${failures.length})`);
process.exitCode = failures.length === 0 ? 0 : 1;
