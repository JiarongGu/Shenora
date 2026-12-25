import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { getBridge, type LateResponse, type ShenoraBridge } from './bridge.js';
import { ShenoraError } from './errors.js';
import { eventBus as defaultEventBus, type ShenoraEventBus } from './eventBus.js';
import { IpcErrorCodes, IpcRequestStates, type EventMessage, type IpcLabel, type IpcProgress, type ShellInfo } from './types.js';

/**
 * Host access for components: the (default) bridge and whether a host transport exists.
 *
 * ⚠ The result is MEMOIZED, and not as a micro-optimisation. A fresh object every render is a fresh
 * dependency for every hook that lists it, so `useEffect(…, [shenora])` would re-run on EVERY render.
 * The identity changes only when the bridge does, or when `isAvailable` flips as a host attaches.
 */
export function useShenora(): { isAvailable: boolean; bridge: ShenoraBridge } {
  const bridge = getBridge();
  const isAvailable = bridge.isAvailable;
  return useMemo(() => ({ isAvailable, bridge }), [isAvailable, bridge]);
}

/**
 * What the host IS and what it can do — the way one bundle renders correctly on every shell.
 * Branch on {@link ShellInfo.capabilities}, never on {@link ShellInfo.name}.
 *
 * ```tsx
 * const shell = useShellInfo();
 * return <>{shell?.capabilities.includes(ShellCapabilities.windowChrome) && <TitleBar />}</>;
 * ```
 *
 * `undefined` means no host said anything — a plain browser tab, a host predating the handshake, or a
 * handshake that has not finished. **Treat absent as "assume nothing", never as "assume desktop".**
 *
 * ⚠ **Await `bridge.notifyReady()` before rendering the tree that depends on this.** The value is read
 * SYNCHRONOUSLY from the bridge's cache — a capability learned after layout is a visible flash — so
 * this hook does NOT re-render when a handshake lands later. A component mounted mid-handshake sees
 * `undefined` and keeps seeing it: the "assume nothing" tree, not the one you wanted.
 */
export function useShellInfo(bridge?: ShenoraBridge): ShellInfo | undefined {
  return (bridge ?? getBridge()).shell;
}

/**
 * Subscribe to one (module, type) event for the component's lifetime. The handler receives the
 * unwrapped payload plus the full event, and is kept in a ref rather than in the effect key — no
 * re-subscribe churn, no stale-closure trap.
 *
 * Pass `scope` for a scoped app, or a component in profile A also wakes for profile B's events.
 * Omitting it means "every scope", and a global (scope-less) event still reaches a scoped subscriber.
 */
export function useShenoraEvent<TPayload = unknown>(
  module: string,
  type: string,
  handler: (payload: TPayload, event: EventMessage<TPayload>) => void,
  options: { bus?: ShenoraEventBus; scope?: string } = {},
): void {
  const handlerRef = useRef(handler);
  handlerRef.current = handler;
  const bus = options.bus ?? defaultEventBus;
  const scope = options.scope;

  useEffect(
    () => bus.subscribe<TPayload>(
      module,
      type,
      (event) => handlerRef.current(event.payload as TPayload, event),
      { scope },
    ),
    [module, type, bus, scope],
  );
}

/** What a hook's answer belongs to. An answer is shown only for the inputs it was asked with. */
const keyOf = (...inputs: (string | undefined)[]): string => JSON.stringify(inputs);

/** Result of {@link useShenoraQuery}. */
export interface ShenoraQueryResult<TData> {
  /** The answer for the CURRENT inputs; undefined until it arrives. A failed refetch keeps it. */
  data: TData | undefined;
  error: Error | undefined;
  /** True while a fetch is in flight. */
  loading: boolean;
  /** Re-run the query. */
  refetch: () => void;
}

/**
 * Fetch-on-mount over the bridge: `invoke` + `{data, error, loading, refetch}`. Minimal — no caching,
 * no dedup, no background refresh; an app with data-layer needs brings its own query library and calls
 * `bridge.invoke` from it. The payload participates in the effect key BY VALUE (JSON), so an inline
 * object literal does not refetch every render.
 *
 * Changed inputs (module, type, scope, payload) start from nothing in the same render, so one record's data never shows
 * under another's name. To keep the old list on screen while a new search loads, hold the last `data` yourself.
 *
 * A fetch nobody waits for any more (unmounted, disabled, refetched, or its inputs changed) is CANCELLED on the host,
 * not only ignored here. So use it for reads; a command that must finish belongs in `invoke` or `post`.
 */
export function useShenoraQuery<TData = unknown, TPayload = unknown>(
  module: string,
  type: string,
  options: {
    payload?: TPayload;
    scope?: string;
    /** False = don't fetch (yet). Default true. */
    enabled?: boolean;
    /** Overrides the bridge's default timeout; see `InvokeOptions.timeoutMs`. Read when a fetch starts. */
    timeoutMs?: number;
    bridge?: ShenoraBridge;
  } = {},
): ShenoraQueryResult<TData> {
  const { payload, scope, enabled = true } = options;
  const bridge = options.bridge ?? getBridge();
  const payloadKey = payload === undefined ? '' : JSON.stringify(payload);
  const key = keyOf(module, type, scope, payloadKey);
  const [state, setState] = useState<QueryState<TData>>({ ...notFetched, key, loading: enabled });
  const [fetchToken, setFetchToken] = useState(0);
  const payloadRef = useRef(payload);
  payloadRef.current = payload;
  const timeoutRef = useRef(options.timeoutMs);
  timeoutRef.current = options.timeoutMs;

  useEffect(() => {
    if (!enabled) {
      // The cleanup marked any in-flight fetch stale, so without this `loading` would stay true
      // forever: a spinner that never stops.
      setState((previous) => (previous.loading ? { ...previous, loading: false } : previous));
      return;
    }
    let stale = false;
    const abandon = new AbortController();
    const held = (previous: QueryState<TData>): QueryState<TData> =>
      (previous.key === key ? previous : { ...notFetched, key, loading: false });
    setState((previous) => ({ ...held(previous), loading: true }));
    bridge
      .invoke<TData, TPayload>(module, type, {
        payload: payloadRef.current, scope, timeoutMs: timeoutRef.current, signal: abandon.signal,
      })
      .then(
        (data) => { if (!stale) setState({ key, data, error: undefined, loading: false }); },
        // KEEP these inputs' data alongside the error, so a failed REFETCH does not blank a screen the
        // UI was showing correctly. The caller has both fields and decides which to render.
        (error: Error) => { if (!stale) setState((previous) => ({ ...held(previous), error, loading: false })); },
      );
    return () => {
      stale = true; // first: the abort rejects the promise above, and that rejection is not this query's error
      abandon.abort();
    };
  }, [module, type, scope, enabled, bridge, payloadKey, fetchToken, key]);

  const refetch = useCallback(() => setFetchToken((token) => token + 1), []);

  // Decided while rendering: the effect runs after this render has been shown.
  const { data, error, loading } = state.key === key ? state : { ...notFetched, loading: enabled };
  return { data, error, loading, refetch };
}

interface QueryState<TData> {
  key: string;
  data: TData | undefined;
  error: Error | undefined;
  loading: boolean;
}

const notFetched = { data: undefined, error: undefined };

/**
 * Where one {@link useShenoraInvoke} request is. `stopping` is a stop that was asked for and not confirmed: the handler
 * may still finish, and then the request ends `completed`.
 */
export type ShenoraInvokeState = 'idle' | 'running' | 'stopping' | 'completed' | 'failed' | 'cancelled';

/** Result of {@link useShenoraInvoke}. Everything but the two functions describes the latest `run` of the current route. */
export interface ShenoraInvokeResult<TData, TPayload> {
  state: ShenoraInvokeState;
  /** The answer, once `completed`. */
  data: TData | undefined;
  /**
   * Why it `failed`. Two codes are not the handler's own: `TIMEOUT` (nobody waits any more, and a later answer replaces
   * it) and `DISCONNECTED` (the channel closed first, so whether the work ran is unknown).
   */
  error: Error | undefined;
  /** The last progress the host reported, kept after the end so a UI can say how far it got. */
  progress: IpcProgress | undefined;
  detail: IpcLabel | undefined;
  /** Send the request. Ignored while one is `running`, so a double click starts one; allowed while one is `stopping`. */
  run: (payload: TPayload) => void;
  /** Ask the host to stop it. Ignored when nothing is running. */
  cancel: () => void;
}

type InvokeSnapshot<TData> = Omit<ShenoraInvokeResult<TData, never>, 'run' | 'cancel'>;

const notRunning = { data: undefined, error: undefined, progress: undefined, detail: undefined };
const idle = { state: 'idle' as const, ...notRunning };

/**
 * One slow request with a stop button: `invoke` + `{state, progress, data, error, run, cancel}`. A stop is reported as
 * what HAPPENED, not as what was asked: `cancel` moves to `stopping`, and the host's answer decides between
 * `cancelled`, `completed` (it finished first) and `failed`.
 *
 * ```tsx
 * const scan = useShenoraInvoke<ScanResult, { path: string }>('LIBRARY', 'SCAN');
 * return scan.state === 'running'
 *   ? <button onClick={scan.cancel}>Stop</button>
 *   : <button onClick={() => scan.run({ path })}>Scan</button>;
 * ```
 *
 * No time limit unless `timeoutMs` sets one: the bridge's default would fail exactly the work this hook is for.
 *
 * ⚠ Unmounting does NOT stop the work, and the next mount starts at `idle`. For work that should end with the
 * component, `useEffect(() => cancel, [cancel])`; to show work that outlives it, read `useShenoraRequests`.
 *
 * Another `module`, `type` or `scope` is another request: it starts at `idle` and can run at once, and the one before
 * goes on as after an unmount. ⚠ The payload is not part of that. A page that moves from one record to the next in the
 * same component gives the component a `key`, or the last record's result stays on screen.
 */
export function useShenoraInvoke<TData = unknown, TPayload = void>(
  module: string,
  type: string,
  options: { scope?: string; timeoutMs?: number; bridge?: ShenoraBridge } = {},
): ShenoraInvokeResult<TData, TPayload> {
  const key = keyOf(module, type, options.scope);
  const [held, setHeld] = useState<{ key: string; snapshot: InvokeSnapshot<TData> }>({ key, snapshot: idle });
  const route = useRef({ key, module, type, options });
  route.current = { key, module, type, options };
  const latest = useRef<{ key: string; stop: AbortController; waiting: boolean } | undefined>(undefined);

  const run = useCallback((payload: TPayload) => {
    const { key, module, type, options } = route.current;
    if (latest.current?.waiting && latest.current.key === key) return;
    const mine = { key, stop: new AbortController(), waiting: true };
    latest.current = mine;
    // An answer to an earlier run says nothing about this one.
    const update = (change: Partial<InvokeSnapshot<TData>>): void => {
      if (latest.current === mine) setHeld((previous) => ({ key, snapshot: { ...previous.snapshot, ...change } }));
    };
    const end = (response: LateResponse<TData> | { success: false; error: Error }): void => {
      mine.waiting = false;
      if (response.success) update({ state: 'completed', data: response.data, error: undefined });
      else if (isCancelled(response.error)) update({ state: 'cancelled', error: undefined });
      else update({ state: 'failed', error: response.error });
    };

    setHeld({ key, snapshot: { state: 'running', ...notRunning } });
    (options.bridge ?? getBridge()).invoke<TData, TPayload>(module, type, {
      payload,
      scope: options.scope,
      timeoutMs: options.timeoutMs ?? Infinity,
      signal: mine.stop.signal,
      onProgress: (status) => update({
        progress: status.progress,
        detail: status.detail,
        // Stopped from elsewhere, an activity panel say: told to stop, and still to answer.
        ...(status.state === IpcRequestStates.Cancelled ? { state: 'stopping' as const } : undefined),
      }),
      onLateResponse: end,
    }).then(
      (data) => end({ success: true, data }),
      (error: Error) => {
        if (mine.stop.signal.aborted && isCancelled(error)) return; // our own abort; onLateResponse has the end
        end({ success: false, error });
      },
    );
  }, []);

  const cancel = useCallback(() => {
    const mine = latest.current;
    if (!mine?.waiting || mine.key !== route.current.key) return;
    mine.waiting = false;
    setHeld((previous) => ({ key: mine.key, snapshot: { ...previous.snapshot, state: 'stopping' } }));
    mine.stop.abort();
  }, []);

  return { ...(held.key === key ? held.snapshot : idle), run, cancel };
}

const isCancelled = (error: Error): boolean =>
  error instanceof ShenoraError && error.code === IpcErrorCodes.operationCancelled;
