# @shenora/react

React client for [Shenora](https://github.com/JiarongGu/Shenora) hosts: the Windows shell (WebView2 or
Chromium), the Chromium shell, Android and iOS. The typed bridge between a React frontend and the Shenora host: correlated `invoke`
with timeouts and structured errors, the event hub host notifications stream into, typed module
services, React hooks, and a pluggable transport with a browser fallback so the UI can be
developed in a plain browser. Headless by design — no UI components, bring your own design
system. Versioned in lockstep with the `Shenora.*` NuGet packages.

```ts
import {
  getBridge, useShenoraEvent, useShenoraQuery, BaseModuleService, createShenoraStore,
} from '@shenora/react';

// Once at startup, after your listeners are attached: it starts notification delivery (anything the
// host buffered arrives in the first batch). Drop zones need no particular ordering against it — the
// host clears them when a new DOCUMENT loads, not on this handshake.
await getBridge().notifyReady();

// a typed service per backend module:
interface NoteRequests { GET_ALL: void; ADD: { title: string } }
class NoteService extends BaseModuleService<NoteRequests> {
  constructor() { super('NOTES'); }
  // Declare the return type; never `send<Note>(…)`, which switches the payload check off (see BaseModuleService).
  getAll(): Promise<Note[]> { return this.send('GET_ALL'); }
  add(title: string): Promise<Note> { return this.send('ADD', { payload: { title } }); }
}

// in components:
const { data, loading, refetch } = useShenoraQuery<Note[]>('NOTES', 'GET_ALL');
useShenoraEvent<Note>('NOTES', 'ADDED', (note) => refetch());
```

`useShenoraQuery` is for **reads**. It fetches again when its payload changes, and cancels a fetch nobody waits for any more, so a
command belongs in `invoke`. `data` is always the answer to the inputs of this render: other inputs start again at `undefined`, and a
`refetch` keeps what is shown until its answer comes.

Failed calls reject with `ShenoraError` — a structured `code` (an i18n key: translate
`errors.{code}`) plus interpolation `parameters`, never raw host exception text.

### A slow request, from the click to how it ended

`useShenoraInvoke` is one request with a stop button. It has no time limit unless you set `timeoutMs`:

```tsx
const scan = useShenoraInvoke<ScanResult, { path: string }>('LIBRARY', 'SCAN');

<button disabled={scan.state === 'running'} onClick={() => scan.run({ path })}>Scan</button>
<button disabled={scan.state !== 'running'} onClick={scan.cancel}>Stop</button>
{scan.progress && <progress value={scan.progress.value} max={scan.progress.total} />}
```

On the host it is an ordinary route. It can be stopped because it passes its `CancellationToken` on, and it shows progress because
it calls `context.Report(new IpcProgress(done, total, "files"))`.

**Asking for a stop does not make it one.** `cancel` moves to `stopping`, and the host's answer decides what follows:

| `state` | What happened |
|---|---|
| `cancelled` | The handler stopped. |
| `completed` | It finished before the stop reached it, or never looked at its token. `data` is the result. |
| `failed` | It broke. With code `DISCONNECTED` the channel closed first, and with `TIMEOUT` your `timeoutMs` ran out: **the work may have run**, so read the host's state before sending it again. |

Unmounting does not stop the work. Add `useEffect(() => scan.cancel, [scan.cancel])` where it should. A component mounted
later, or the page after a reload, starts `idle` while the work goes on: `useShenoraRequests` lists what is running.

Another `scope` (or `module`, or `type`) starts `idle` too, and shows nothing of the run before it. The payload is given to `run`,
so the hook cannot tell one record from the next: give a component that moves between records a `key`.

Outside a component, or for anything the hook does not cover, `invoke` has the same four parts:

```ts
const stop = new AbortController();
getBridge().invoke<ScanResult>('LIBRARY', 'SCAN', {
  payload: { path },
  timeoutMs: Infinity,                          // the bridge's default is 30 s
  signal: stop.signal,                          // rejects at once, and cancels the handler
  onProgress: (status) => show(status.progress),
  onLateResponse: (end) => {                    // how a request you gave up on really ended, once
    if (end.success) undo(end.data);
  },
}).then(use, (error: ShenoraError) => { /* the table below */ });
```

| `error.code` | What is known about the work |
|---|---|
| `OPERATION_CANCELLED` | You aborted it (then `onLateResponse` has the end), or it was cancelled elsewhere and has stopped. |
| `TIMEOUT` | You stopped waiting; **the handler is still running**. For a deadline that stops it, pass `signal: AbortSignal.timeout(ms)`. |
| `NO_TRANSPORT` | It was never sent: nothing ran. |
| `DISCONNECTED` | It was sent, and the channel closed before the answer: nobody knows. |
| any other | The handler's own failure. |

If the host had to drop notifications, `onProgress` asks for the request's current state by itself, so a progress bar does not
stay where the last delivered event left it.

⚠ A handler's code before its first `await` runs on the host's **UI thread**, and slow work there freezes the window. That is
true of every request, awaited or posted.

### Work many components watch: post, then read a store

Work that streams its results, or that has to be there for a component mounted later, belongs in a store. Post it, and
fold its events:

```ts
const useDeploy = createShenoraStore('DEPLOY', {
  initial: { status: 'idle', lines: [] as string[] },
  // Loaded on the FIRST subscriber, so a component that mounts mid-run isn't empty:
  // events it missed cannot be replayed.
  snapshot: { type: 'GET_STATE', apply: (s, d) => ({ ...s, ...(d as object) }) },
  on: {
    PROGRESS: (s, p: { line: string }) => ({ ...s, lines: [...s.lines, p.line] }),
    ENDED: (s, p: { ok: boolean }) => ({ ...s, status: p.ok ? 'done' : 'failed' }),
  },
  actions: ({ post }) => ({ start: (cfg: unknown) => post('START', { payload: cfg }) }),
});

// any number of components share ONE subscription:
const status = useDeploy((s) => s.status);
useDeploy.actions.start({ env: 'prod' });
```

Use the **store for shared or long-lived state** and **`useShenoraEvent` for a one-off reaction in a
single component**. A failed `post` has no promise to reject, so it is reported through the bridge's
`onPostError` rather than vanishing — it is bridge-wide, so wire it once at startup
(`getBridge()` takes no options):

```ts
configureBridge({ onPostError: (failure) => log.error(failure.module, failure.type, failure.error) });
```

### Requests in flight: a ready-made progress store

Every request the host handles is tracked automatically — there is nothing to declare on either side.
`useShenoraRequests()` is a `createShenoraStore` instance built the same way as the example above:

```ts
import { useShenoraRequests } from '@shenora/react';

const running = useShenoraRequests((s) => s.running);           // every request still in flight
const finished = useShenoraRequests((s) => s.finished);         // retained history, in the order first seen
const importJob = useShenoraRequests((s) => s.byId[requestId]); // one, by id

useShenoraRequests.actions.cancel(requestId);   // XMLHttpRequest.abort() — the id you sent with
useShenoraRequests.actions.clearFinished();
```

🔴 **The id is the one you already have.** `requestId` is the `id` `post` returned, or a row's own `id`: there is no
second identity to correlate. Cancelling it targets the token the route is running under. An `invoke` you may want to
stop takes a `signal` instead.

⚠ **Most requests never appear here, and that is the design.** The host stays SILENT for the first
50 ms (`IpcRequestTrackerOptions.GracePeriod`): a request that finishes inside that window emits no
event at all — no running snapshot, no completion, nothing retained. So this store is a list of work
that is actually *taking a while*, not a log of every call your page made. Nobody wants a spinner for
five milliseconds of work, and the clock decides that at run time rather than a module author guessing
at authoring time.

`request.progress` is an exported `IpcProgress` (`{ value: number; total?: number; unit?: string }`) —
import the type rather than re-declaring the shape. It is the APP's own unit (bytes of a known total,
items of a known total, an absolute count with no known total, or a genuine percent), never a
kit-assumed percentage: `total` is the denominator when one is known and `undefined` when there is
none, and `unit` is app-defined and uninterpreted. The kit ships no percent helper — render a ratio
only when you have a `total`:

```ts
import type { IpcProgress } from '@shenora/react';

function format(progress?: IpcProgress): string {
  if (!progress) return 'starting…';
  return progress.total
    ? `${Math.round((progress.value / progress.total) * 100)}%`
    : `${progress.value}${progress.unit ? ` ${progress.unit}` : ''}`;   // no known total
}
```

That division is your own policy, not the kit's, which is why it lives here instead of in `src/`.

The store snapshots via `LIST` on first subscribe (so a progress strip that mounts mid-run is not
empty), then folds `REQUEST_UPDATED` by id — one subscription however many components read it. Two
bands, both derived from `byId` on every read: `running` and `finished`. Filtering by your own
`module`/`type` is a plain `Array.filter` over either.

`clearFinished` does not touch local state itself: the host's `REQUEST_REMOVED { requestIds }` is the
one authoritative removal signal the store folds, deleting exactly the named ids. History eviction and
`clearFinished` both publish it, so a long-lived store's mirror of bounded host history cannot drift
from what the host actually did.

⚠ **Work nobody requested does not belong here.** A scheduled job, a background sync, anything the host
starts on its own — those have no request behind them and no response to wait for, so they report on
their own event stream via `useShenoraEvent`. Squeezing them in here is what the previous design did,
and it is why it needed a "waiting" state nothing else could explain.

### Observing the whole stream

`useShenoraEvent` and `createShenoraStore` listen for an exact `(module, type)`. When the vocabulary
isn't knowable up front — plug-in-contributed events, a diagnostics tap, or an adoption shim keeping
a legacy "every host message" handler alive while features migrate one at a time — subscribe broadly
instead. Both mirror the host's `IEventBus` and return an unsubscribe:

```ts
const off = eventBus.subscribeToAll((event) => log.debug(event.module, event.type, event.payload));
eventBus.subscribeToModule('DEPLOY', (event) => audit(event));   // every type from one module
```

Delivery is narrowest-first — exact pair, then module, then catch-all — so a broad observer never
runs ahead of the feature code it is observing. Prefer `subscribe` when you know the pair: a
catch-all wakes for every event on the bus.

Pure-UI development in a plain browser: pass a `fallback` to `configureBridge` (gated behind
`import.meta.env.DEV`) to answer requests with canned data. The kit's own hosts are found by
`createHostTransport()`; another host (a WebSocket, say) implements the small `ShenoraTransport` seam and
speaks the same envelopes.
For CDP-driven testing, `installDevInterceptor()` records IPC/event traffic into ring buffers
and exposes `window.__shenora.call()/waitEvent()`.

MIT © Jiarong Gu
