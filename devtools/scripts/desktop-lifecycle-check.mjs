// Does `desktop-lifecycle.mjs` itself see, judge and end what it should on this machine? It is run on a stand-in for the app: a Node
// script that prints the probe's lines and starts processes, and misbehaves on purpose. No sample, no engine and no window, so this
// runs on any OS the driver does, and is the first thing to run on one it has not run on.
//
//   node devtools/dev.mjs desktop-lifecycle --check      about 15 s
//
// What is alive afterwards is asked of the system by process id, never of the code under test.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { repo } from './cef-cache.mjs';

const self = fileURLToPath(import.meta.url);
const windows = process.platform === 'win32';
const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });
const { SHENORA_LIFECYCLE_CHECK: how, SHENORA_LIFECYCLE_CHECK_PIDS: pids } = process.env;

if (process.argv[2] === '--idle') setTimeout(() => {}, 60_000);   // a process of the app's; never for longer, whatever happens here
else if (process.argv[2] === '--app-root') await standIn(process.argv[3], process.env.SHENORA_SAMPLE_LIFECYCLE_PROBE);
else await checkDriver();

/** The app: `how` it behaves, and in the run for `mode`. */
async function standIn(folder, mode) {
  const say = (line) => console.log(`LIFECYCLE: ${Date.now()} ${line}`);
  const start = (args, detached = false) => {
    const child = spawn(process.execPath, [self, '--idle', ...args], { detached, stdio: 'ignore' });
    fs.appendFileSync(pids, `${child.pid}\n`);
    return child;
  };
  fs.appendFileSync(pids, `${process.pid}\n`);
  const own = [start([`--user-data-dir=${folder}`]), start([])];
  const stay = () => new Promise((resolve) => { setTimeout(resolve, 60_000); });
  say('BEGIN reloaded while it starts');
  if (how === 'hangs' || (how === 'badly' && mode === 'documents')) await stay();
  console.log('Cancelled STREAM handling STREAM/START');
  say('PASS reloaded while it starts');
  if (mode === 'stops' && how === 'well') say('PASS a stream starts as the window closes: starting a browser...');
  if (mode === 'documents' || how === 'badly') say('FAIL a stream starts as the window closes: not starting 100 ms in: waiting for the first frame... [open session browsers: 1]');
  if (how === 'badly' && mode === 'again') {
    say('BEGIN the step it dies in');
    console.error('the engine could not be loaded');
    if (windows) process.exit(7);
    process.kill(process.pid, 'SIGTERM');
    await stay();
  }
  say('CLOSE');
  for (const child of own) child.kill();
  if (how === 'badly' && mode === 'stops') {
    // One left the app's group and has the folder in its command line; one is in the group and says nothing of the folder.
    start([`--user-data-dir=${folder}`], true).unref();
    if (!windows) start([]).unref();
  }
  process.stdout.write(`LIFECYCLE: ${Date.now()} INFO the app has stopped`);   // the last line, which nothing ends
}

async function checkDriver() {
  const scratch = path.join(repo, 'devtools', '_build', 'desktop-lifecycle', `check-${process.platform}-${process.pid}`);
  fs.mkdirSync(scratch, { recursive: true });
  const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
  let failed = 0;
  const check = (ok, what, otherwise) => {
    console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`);
    if (ok) return;
    failed++;
    if (otherwise) console.log(otherwise.replace(/^/gm, '      | '));
  };

  /** The driver on an app that behaves so, to its end or to the signal it is sent once the app runs. */
  async function drive(how, { exe = self, signal } = {}) {
    const list = path.join(scratch, `${how}.pids`);
    fs.writeFileSync(list, '');
    const started = () => fs.readFileSync(list, 'utf8').split('\n').filter(Boolean).map(Number);
    const driver = spawn(process.execPath, [path.join(path.dirname(self), 'desktop-lifecycle.mjs'), 'chromium', '--on-desktop', '--limit', '8', '--exe', exe], {
      env: { ...process.env, SHENORA_LIFECYCLE_CHECK: how, SHENORA_LIFECYCLE_CHECK_PIDS: list }, stdio: ['ignore', 'pipe', 'pipe'],
    });
    let output = '';
    for (const stream of [driver.stdout, driver.stderr]) stream.setEncoding('utf8').on('data', (chunk) => { output += chunk; });
    const ended = new Promise((resolve) => { driver.on('close', (code, by) => resolve(by ?? code)); });
    if (signal) {
      for (let i = 0; i < 100 && started().length < 6; i++) await wait(50);   // two apps and their two processes each
      driver.kill(signal);
    }
    const code = await ended;
    for (let i = 0; i < 20 && started().some(alive); i++) await wait(100);   // one that was killed is gone a moment later
    const kept = /^the data folders are kept: (.*)$/m.exec(output)?.[1];
    return { code, output, kept, started: started(), left: started().filter(alive), has: (what) => output.includes(what) };
  }

  const bystander = spawn(process.execPath, [self, '--idle', '--user-data-dir=/another/run'], { stdio: 'ignore' });
  const [well, badly, absent, hangs] = await Promise.all([
    drive('well'), drive('badly'), drive('absent', { exe: path.join(scratch, 'no-such-app') }),
    windows ? undefined : drive('hangs', { signal: 'SIGTERM' }),   // Windows has no such signal: there the driver is just ended
  ]);

  check(well.code === 0 && well.has('RESULT PASS'), 'an app that behaves passes', well.output);
  check(well.started.length === 9 && well.left.length === 0, 'and nothing of it is alive', `started ${well.started}, alive ${well.left}`);
  check((well.output.match(/within 5 s of the close/g) ?? []).length === 3 && !well.has('it ended within'), "and its last line was read, though nothing ended it", well.output);
  check(well.has('NOTE  chromium documents: "a stream starts as the window closes" came too late'), 'a step that came too late in one run and not in the other is told, and is no failure', well.output);

  check(badly.code === 1 && badly.has('RESULT FAIL'), 'an app that misbehaves fails', badly.output);
  check(badly.has('FAIL  chromium stops: "a stream starts as the window closes" came too late'), 'a step that came too late in every run is one', badly.output);
  check(badly.has(`FAIL  ${windows ? 1 : 2} processes are left 10 s after the app`) && badly.has('left: '),
    `what it left is counted and named${windows ? '' : ', the one outside its group and the one that does not name the folder alike'}`, badly.output);
  check(badly.has('FAIL  the app ended by itself (exit: it had to be killed after 8 s)') && badly.has('at the limit: '), 'one that hangs is ended at the limit, with what was running', badly.output);
  check(badly.has('(it was at: reloaded while it starts)'), 'and with the step it was at', badly.output);
  check(badly.has(`exit: ${windows ? 7 : 'SIGTERM'})`) && badly.has('it said: the engine could not be loaded') && badly.has('(it was at: the step it dies in)'),
    'one that dies is told by how, at which step, and what it said last', badly.output);
  check(badly.left.length === 0, 'and nothing of it is alive', `started ${badly.started}, alive ${badly.left}`);

  check(absent.code === 1 && absent.has('it could not be started: '), 'an app that is not there is said to be so', absent.output);
  if (hangs) check(hangs.code === 143 && hangs.started.length === 6 && hangs.left.length === 0, 'a driver that is told to end takes its apps with it', `exit ${hangs.code}, started ${hangs.started}, alive ${hangs.left}\n${hangs.output}`);
  else console.log('SKIP  a driver that is told to end takes its apps with it: Windows has no signal to tell it by');
  check(alive(bystander.pid), "another run's process was left alone");

  bystander.kill();
  for (const pid of [well, badly, absent, hangs].flatMap((run) => run?.left ?? [])) { try { process.kill(pid, 'SIGKILL'); } catch { /* ended by now */ } }
  for (const kept of [badly.kept, absent.kept, hangs?.kept]) if (kept) fs.rmSync(kept, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
  fs.rmSync(scratch, { recursive: true, force: true });
  console.log(failed === 0 ? 'DESKTOP LIFECYCLE CHECK: RESULT PASS' : `DESKTOP LIFECYCLE CHECK: RESULT FAIL (${failed})`);
  process.exitCode = failed === 0 ? 0 : 1;
}
