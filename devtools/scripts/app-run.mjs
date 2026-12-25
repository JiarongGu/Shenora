// One run of an app that a driver judges from outside, on Windows, macOS and Linux: started, read, ended when it does not end by
// itself, and the processes it left counted. `desktop-lifecycle.mjs` drives the samples with it, and
// `desktop-lifecycle-check.mjs` drives it with an app that misbehaves on purpose.
//
// Whose a process is, is told by what the run gave it, never by a name alone:
// - the run's data folder in its command line, which Chromium hands to nearly all of its processes, on every OS;
// - on macOS and Linux also the process group, which the app leads: Chromium's `--type=broker` on Linux has no folder in its
//   command line (measured), so by the folder alone it could outlive the app unseen.
import { execFile, spawn, spawnSync } from 'node:child_process';

const windows = process.platform === 'win32';
const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

const running = new Set();

/**
 * Start an app and wait for its end.
 * @param {string} command
 * @param {string[]} args
 * @param {{env: object, folder: string, name: string, seconds: number, onLine: (line: string) => void}} options `folder`: the run's
 *   data folder, as it is in `args`. `name`: the image name its processes have on Windows, or several. `seconds`: how long it may take.
 * @returns the run: `code` is 0, another exit code, a signal's name, or what kept it from ending by itself; `ended` is when, in Unix
 *   ms; `stuck` is what its processes were at the limit, where it reached it.
 */
export async function runApp(command, args, { env, folder, name, seconds, onLine }) {
  if (running.size === 0) endWithDriver();
  // Off Windows it leads a process group of its own, which is how all of it is found and ended. It is then not in the terminal's,
  // so a Ctrl+C there reaches the driver alone (endWithDriver).
  const run = { pid: undefined, folder, name, code: undefined, ended: 0, stuck: [] };
  let app;
  try {
    app = spawn(command, args, { env, detached: !windows, stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (error) {   // Windows, for a file that is no program; every other refusal comes as an event
    return { ...run, code: `it could not be started: ${error.message}`, ended: Date.now() };
  }
  run.pid = app.pid;
  running.add(run);
  for (const stream of [app.stdout, app.stderr]) {
    let buffer = '';
    stream.setEncoding('utf8');
    stream.on('data', (chunk) => {
      buffer += chunk;
      for (let i; (i = buffer.indexOf('\n')) >= 0;) {
        onLine(buffer.slice(0, i).trimEnd());
        buffer = buffer.slice(i + 1);
      }
    });
    stream.on('end', () => { if (buffer) onLine(buffer.trimEnd()); });
  }
  const closed = new Promise((resolve) => { app.on('close', resolve); });
  run.code = await new Promise((resolve) => {
    let late;
    const timer = setTimeout(() => {
      late = `it had to be killed after ${seconds} s`;
      // Looked at before it is ended: what it was stuck on is the only account there will be.
      try { run.stuck = processesOf(run); } catch (error) { run.stuck = [{ pid: app.pid, state: '?', command: error.message }]; }
      endAll(run);
    }, seconds * 1000);
    app.on('error', (error) => { clearTimeout(timer); resolve(`it could not be started: ${error.message}`); });
    app.on('exit', (code, signal) => { clearTimeout(timer); resolve(late ?? signal ?? code); });
  });
  run.ended = Date.now();
  // Its last lines can still be on their way. Not for longer: a process it left holds the pipe open.
  await Promise.race([closed, wait(1000)]);
  return run;
}

/**
 * The processes of a run that are alive now, the app's own among them on macOS and Linux.
 * @returns {{pid: number, state: string, command: string}[]}
 * @throws when they could not be listed, which must never read as there being none.
 */
export function processesOf(run) {
  const { command, args, env } = listing(run);
  return listed(run, spawnSync(command, args, { env, encoding: 'utf8', maxBuffer: 1 << 26 }));
}

/** The same, with nothing of the driver held up meanwhile: a listing takes a second and more on a busy Windows, and a driver of several
 * runs at once stood still for all of them each time one was looked at. */
function processesOfLater(run) {
  const { command, args, env } = listing(run);
  return new Promise((resolve, reject) => {
    execFile(command, args, { env, encoding: 'utf8', maxBuffer: 1 << 26, windowsHide: true }, (error, stdout, stderr) => {
      try { resolve(listed(run, { status: error ? error.code ?? 1 : 0, error: error ?? undefined, stdout, stderr })); } catch (failure) { reject(failure); }
    });
  });
}

/** The command that lists a run's processes, or every one of the system's. */
function listing(run) {
  if (windows) {
    const names = [run.name].flat().map((name) => `Name='${name}'`).join(' or ');
    const list = `Get-CimInstance Win32_Process -Filter "${names}" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($env:RUN_FOLDER) } | ForEach-Object { "$($_.ProcessId) $($_.CommandLine)" }`;
    return { command: 'powershell', args: ['-NoProfile', '-Command', list], env: { ...process.env, RUN_FOLDER: run.folder } };
  }
  // One `-o` each: in `-o pid=,pgid=` everything after the first `=` is that column's title on a Mac.
  return { command: 'ps', args: ['-axww', '-o', 'pid=', '-o', 'pgid=', '-o', 'stat=', '-o', 'command='], env: process.env };
}

/** What a listing says of a run. */
function listed(run, r) {
  if (windows) {
    if (r.status !== 0) throw new Error(`the processes could not be listed: ${r.error?.message ?? r.stderr}`);
    return r.stdout.split(/\r?\n/).map((line) => /^(\d+) (.*)$/.exec(line)).filter(Boolean)
      .map(([, pid, command]) => ({ pid: Number(pid), state: '', command }));
  }
  const all = (r.stdout ?? '').split('\n').map((line) => /^\s*(\d+)\s+(\d+)\s+(\S+)\s*(.*)$/.exec(line)).filter(Boolean)
    .map(([, pid, group, state, command]) => ({ pid: Number(pid), group: Number(group), state, command }));
  // This process is always among them: a `ps` that does not list it (a small one with other options, a hidden /proc) cannot say none.
  if (r.status !== 0 || !all.some((p) => p.pid === process.pid)) throw new Error(`the processes could not be listed: ${r.error?.message ?? (r.stderr.trim() || 'ps does not list this one')}`);
  // Z is one that has ended and whose parent has not asked yet.
  return all.filter((p) => !p.state.startsWith('Z') && (p.group === run.pid || p.command.includes(run.folder)));
}

/** The processes an ended run still has, waited for as long as `ms`: the empty list as soon as there are none. */
export async function leftBy(run, ms) {
  let left = await processesOfLater(run);
  while (left.length > 0 && Date.now() - run.ended < ms) {
    await wait(200);
    left = await processesOfLater(run);
  }
  return left;
}

/** End everything of a run that is alive, and nothing else. */
export function endAll(run) {
  if (windows) {
    // The app's tree first, by its process: once that is gone, what it left can only be found by the folder.
    if (run.pid && !run.ended) spawnSync('taskkill', ['/PID', String(run.pid), '/T', '/F'], { stdio: 'ignore' });
    for (const { pid } of processesOf(run)) spawnSync('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore' });
    return;
  }
  if (run.pid && !run.ended) kill(-run.pid);
  for (const { pid } of processesOf(run)) kill(pid);
}

/** The run is judged: nothing of it is left to end. */
export function finished(run) {
  running.delete(run);
}

/** A process in one line, for a report. */
export const describe = ({ pid, state, command }) => `${pid}${state && ` ${state}`} ${command.length > 200 ? `${command.slice(0, 200)}…` : command}`;

function kill(pid) {
  try { process.kill(pid, 'SIGKILL'); } catch { /* ended meanwhile; what is alive after all is counted again, and named */ }
}

let answering = false;

// A driver that is interrupted takes its apps with it, or they go on with nobody to judge or end them.
function endWithDriver() {
  if (answering) return;
  answering = true;
  for (const [signal, code] of [['SIGINT', 130], ['SIGTERM', 143], ['SIGHUP', 129]]) {
    process.on(signal, () => {
      for (const run of running) {
        try { endAll(run); } catch (error) { console.error(error.message); }
      }
      process.exit(code);
    });
  }
}
