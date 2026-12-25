import { ShenoraError } from './errors.js';
import { eventBus as defaultEventBus, type ShenoraEventBus } from './eventBus.js';
import { randomId } from './internal.js';
import { createHostTransport, type ShenoraTransport } from './transport.js';
import {
  HANDSHAKE_MODULE,
  HANDSHAKE_TYPE,
  IpcCategories,
  IpcErrorCodes,
  IpcRequestEventTypes,
  IpcRequestRoutes,
  IpcRequestsModuleName,
  type IpcError,
  type IpcNotificationBatch,
  type IpcRequest,
  type IpcRequestStatus,
  type IpcResponse,
  type ShellInfo,
} from './types.js';

/** Inputs for {@link ShenoraBridge}. */
export interface ShenoraBridgeOptions {
  /**
   * The channel to the host. Default: whichever Shenora host this page is in — WebView2 postMessage
   * on the desktop shell, `HybridWebView` on the MAUI shell — else null (plain browser). Supply your
   * own for another shell, or a scripted fake for tests and preview harnesses.
   */
  transport?: ShenoraTransport | null;

  /** The event bus host notifications are unbundled into. Default: the shared bus. */
  eventBus?: ShenoraEventBus;

  /** Per-request timeout in ms when the call doesn't set one; `Infinity` for none. Family default: 30 000. */
  defaultTimeoutMs?: number;

  /**
   * Pure-UI development seam: answers requests when NO transport exists (a plain browser tab).
   * Return the response data, or a promise; throw to reject.
   *
   * ⚠ Gate the call site with `import.meta.env.DEV` so production stays hard-failing.
   */
  fallback?: (request: IpcRequest) => unknown;

  /**
   * Where a FAILED {@link ShenoraBridge.post} is reported. Default: `console.error`.
   *
   * ⚠ Route it into the app's logger or toast. A one-way send has no promise to reject, so its
   * failures are otherwise invisible.
   */
  onPostError?: (error: PostFailure) => void;

  /**
   * How many unawaited {@link ShenoraBridge.post} ids to remember for error reporting. Default 256.
   * Capped drop-oldest, so a host that never answers cannot grow the set without bound; evicting an
   * id only loses its error report.
   */
  maxTrackedPosts?: number;

  /**
   * The host module a request's cancel and progress travel through (see {@link InvokeOptions}). Must match the host's
   * `IpcRequestTrackerOptions.ModuleName`; default `'SHENORA.REQUESTS'` on both sides.
   */
  requestsModule?: string;
}

/** A one-way {@link ShenoraBridge.post} whose host handler answered with a failure. */
export interface PostFailure {
  module: string;
  type: string;
  /** The request id, so it can be tied to a host log line. */
  id: string;
  error: IpcError;
}

/**
 * How a request really ended, told to {@link InvokeOptions.onLateResponse} after its caller gave up on it. A handler
 * that stopped answers `OPERATION_CANCELLED`; `DISCONNECTED` means nobody will ever know.
 */
export type LateResponse<TData = unknown> =
  | { success: true; data: TData }
  | { success: false; error: ShenoraError };

/** Per-call inputs for {@link ShenoraBridge.invoke}. */
export interface InvokeOptions<TPayload = unknown, TData = unknown> {
  payload?: TPayload;
  /** Optional app-defined routing scope. */
  scope?: string;
  /**
   * Overrides the bridge's default timeout. `Infinity` waits without one, for a request that waits on a
   * PERSON (a dialog, a confirmation): any limit there rejects a page whose host is still waiting. A delay
   * longer than a timer can hold (2^31−1 ms) means the same, where `setTimeout` would fire it at once.
   *
   * ⚠ A timeout does not stop the handler. For a deadline that does, pass `signal: AbortSignal.timeout(ms)`.
   */
  timeoutMs?: number;
  /**
   * Abandons the request. The promise rejects with `OPERATION_CANCELLED` at once, and the host is asked to cancel the
   * handler, which sees it on its `CancellationToken`. A signal already aborted sends nothing.
   *
   * ⚠ Cancelling is a request, not an undo: a handler past its last token check still finishes. Pass
   * {@link onLateResponse} to hear which it was.
   */
  signal?: AbortSignal;
  /**
   * Each snapshot of THIS request while the caller waits: progress, detail and state, as the host reports them. Lost
   * notifications are made good by asking the host for the current one. The first comes once the request has outlived
   * the host's grace period (50 ms), so a quick request never calls it, nor does a host without request tracking.
   */
  onProgress?: (status: IpcRequestStatus) => void;
  /**
   * How a request that was given up on (aborted or timed out) really ended. Called once, after the promise rejected,
   * and never for a request its caller waited out. Without it the late answer is dropped.
   */
  onLateResponse?: (response: LateResponse<TData>) => void;
}

/** Per-call inputs for {@link ShenoraBridge.post}. */
export interface PostOptions<TPayload = unknown> {
  payload?: TPayload;
  /** Optional app-defined routing scope. */
  scope?: string;
}

/** A request the host has still to answer. Its caller waits, or gave up and asked to hear the end anyway. */
interface PendingRequest {
  module: string;
  type: string;
  resolve: (data: unknown) => void;
  reject: (error: unknown) => void;
  /** Leaves the timer, the caller's signal and the event bus, all of which may outlive this request. */
  release: () => void;
}

/** A client-side failure of one request, in the shape a host failure has. */
const failure = (code: string, module: string, type: string, what: string): ShenoraError => new ShenoraError({
  code,
  message: `${module}.${type} ${what}`,
  parameters: { module, type },
});

/** What a browser fallback threw, which may be anything, in the shape a host failure has. */
const asShenoraError = (error: unknown): ShenoraError => (error instanceof ShenoraError ? error : new ShenoraError({
  code: IpcErrorCodes.unknownError,
  message: error instanceof Error ? error.message : String(error),
}));

/** Run one of the caller's callbacks: a throw in it is its own bug, and must not break the bridge's handling. */
const notify = <T>(callback: (value: T) => void, value: T, module: string, type: string): void => {
  try {
    callback(value);
  } catch (error) {
    console.error(`[shenora] a callback for ${module}.${type} failed:`, error);
  }
};

const envelope = <TPayload>(module: string, type: string, options: PostOptions<TPayload>): IpcRequest<TPayload> => ({
  id: randomId(),
  module,
  type,
  scope: options.scope,
  payload: options.payload,
  timestamp: new Date().toISOString(),
});

/** The caller's own abort: it is told at once, whatever the handler does next. */
const cancelledError = (module: string, type: string): ShenoraError =>
  failure(IpcErrorCodes.operationCancelled, module, type, 'was cancelled by its caller.');

/** The longest delay `setTimeout` honours; it fires a longer one at once. */
const MAX_TIMER_MS = 2_147_483_647;

/** A promise-like: only these need racing against a timeout — a plain value has already settled. */
const isThenable = (value: unknown): value is PromiseLike<unknown> =>
  typeof value === 'object' && value !== null
  && typeof (value as { then?: unknown }).then === 'function';

/**
 * The client side of the Shenora IPC contract: correlated request/response over a pluggable
 * transport, category routing of host messages (`ipc` → resolve the pending call, `notification` →
 * unbundle the batch into the event bus), per-request timeout, the ready handshake, and a browser
 * fallback seam for pure-UI development.
 *
 * Most apps use the lazy default instance via {@link getBridge}/{@link configureBridge}; create
 * instances directly for tests or multi-transport setups.
 */
export class ShenoraBridge {
  private readonly transport: ShenoraTransport | null;
  private readonly eventBus: ShenoraEventBus;
  private readonly defaultTimeoutMs: number;
  private readonly fallback?: (request: IpcRequest) => unknown;
  private readonly pending = new Map<string, PendingRequest>();
  // Ids of one-way sends, kept ONLY so a failed response can be reported instead of vanishing.
  // A Map for its insertion-ordered keys, so the cap can evict the oldest.
  private readonly unawaited = new Map<string, { module: string; type: string }>();
  private readonly maxTrackedPosts: number;
  private readonly requestsModule: string;
  private readonly onPostError: (failure: PostFailure) => void;
  private readonly unsubscribe?: () => void;
  private disposed = false;
  private shellInfo: ShellInfo | undefined;

  constructor(options: ShenoraBridgeOptions = {}) {
    this.transport = options.transport !== undefined ? options.transport : createHostTransport();
    this.eventBus = options.eventBus ?? defaultEventBus;
    this.defaultTimeoutMs = options.defaultTimeoutMs ?? 30_000;
    this.fallback = options.fallback;
    this.maxTrackedPosts = options.maxTrackedPosts ?? 256;
    this.requestsModule = options.requestsModule ?? IpcRequestsModuleName;
    this.onPostError = options.onPostError
      ?? ((failure) => console.error(
        `[shenora] ${failure.module}.${failure.type} (post) failed: ${failure.error.code}`,
        failure.error,
      ));
    this.unsubscribe = this.transport?.subscribe((message) => this.onHostMessage(message));
  }

  /**
   * True when this bridge can actually send: a transport to a host exists AND the bridge has not been
   * disposed. The check to make on a reference that may have outlived a {@link configureBridge} swap.
   */
  get isAvailable(): boolean {
    return !this.disposed && this.transport !== null;
  }

  /**
   * Send a request and await its typed response data. It rejects with a {@link ShenoraError} whose code says what is
   * known about the work:
   * - the host's own code: the handler failed, or was cancelled from elsewhere (`OPERATION_CANCELLED`);
   * - `OPERATION_CANCELLED` from {@link InvokeOptions.signal}, or `TIMEOUT`: the CALLER stopped waiting, and
   *   {@link InvokeOptions.onLateResponse} hears the end;
   * - `NO_TRANSPORT`: never sent, so nothing ran;
   * - `DISCONNECTED`: sent, and the bridge was disposed or the channel failed before the answer. It may have run.
   */
  invoke<TData = unknown, TPayload = unknown>(
    module: string,
    type: string,
    options: InvokeOptions<TPayload, TData> = {},
  ): Promise<TData> {
    if (this.disposed) {
      // Fail fast: the transport subscription is gone, so a response could never correlate and the
      // call would otherwise burn the full timeout.
      return Promise.reject(failure(
        IpcErrorCodes.noTransport, module, type, 'cannot be sent: the bridge is disposed.'));
    }
    if (options.signal?.aborted) return Promise.reject(cancelledError(module, type));

    const request = envelope(module, type, options);
    if (this.transport) {
      const transport = this.transport;
      return this.track(request, options, '', () => transport.post(JSON.stringify(request)));
    }

    if (!this.fallback) {
      return Promise.reject(failure(IpcErrorCodes.noTransport, module, type,
        'cannot be sent: this page is not inside a Shenora host, and no fallback is configured.'));
    }
    let result: unknown;
    try {
      result = this.fallback(request as IpcRequest);
    } catch (error) {
      return Promise.reject(error);
    }
    // Only a thenable can keep the caller waiting; a plain value has already settled.
    if (!isThenable(result)) return Promise.resolve(result as TData);
    const answer = result;
    return this.track(request, options, ' (in the configured fallback)', () => void answer.then(
      (data) => this.settle(request.id, (entry) => entry.resolve(data)),
      (error: unknown) => this.settle(request.id, (entry) => entry.reject(error))));
  }

  /** The one lifecycle of a request that can be waited for, whoever answers it: `send` starts it, {@link settle} ends it. */
  private track<TData, TPayload>(
    request: IpcRequest<TPayload>,
    options: InvokeOptions<TPayload, TData>,
    where: string,
    send: () => void,
  ): Promise<TData> {
    const { id, module, type } = request;
    const { signal, onProgress, onLateResponse } = options;
    const timeoutMs = options.timeoutMs ?? this.defaultTimeoutMs;

    return new Promise<TData>((resolve, reject) => {
      const cleanups: (() => void)[] = [];
      const release = (): void => { for (const cleanup of cleanups.splice(0)) cleanup(); };

      const giveUp = (error: ShenoraError): void => {
        release();
        if (onLateResponse) {
          const tell = (response: LateResponse<TData>): void => notify(onLateResponse, response, module, type);
          this.pending.set(id, {
            module,
            type,
            resolve: (data) => tell({ success: true, data: data as TData }),
            reject: (late) => tell({ success: false, error: asShenoraError(late) }),
            release,
          });
        } else {
          this.pending.delete(id);
        }
        reject(error);
      };

      this.pending.set(id, { module, type, resolve: (data) => resolve(data as TData), reject, release });

      // Written so NaN stays bounded: it fires at once, as it always has, rather than waiting forever.
      if (!(timeoutMs > MAX_TIMER_MS)) {
        const timer = setTimeout(
          () => giveUp(failure(IpcErrorCodes.timeout, module, type, `timed out after ${timeoutMs} ms${where}.`)),
          timeoutMs);
        cleanups.push(() => clearTimeout(timer));
      }
      if (signal) {
        const onAbort = (): void => {
          giveUp(cancelledError(module, type));
          this.cancelOnHost(id);
        };
        signal.addEventListener('abort', onAbort, { once: true });
        cleanups.push(() => signal.removeEventListener('abort', onAbort));
      }
      if (onProgress) {
        cleanups.push(this.watch(id, (status) => notify(onProgress, status, module, type)));
      }

      try {
        send();
      } catch (error) {
        this.settle(id, (entry) => entry.reject(failure(IpcErrorCodes.noTransport, module, type,
          `could not be sent: ${error instanceof Error ? error.message : String(error)}`)));
      }
    });
  }

  /** End a request once; false when it was not waiting, or not ours. */
  private settle(id: string, end: (entry: PendingRequest) => void): boolean {
    const entry = this.pending.get(id);
    if (!entry) return false;
    this.pending.delete(id);
    entry.release();
    end(entry);
    return true;
  }

  /** Follow one request's snapshots until the returned cleanup runs. */
  private watch(id: string, told: (status: IpcRequestStatus) => void): () => void {
    let watching = true;
    const offUpdates = this.eventBus.subscribe<IpcRequestStatus>(
      this.requestsModule, IpcRequestEventTypes.Updated,
      ({ payload }) => { if (payload?.id === id) told(payload); });
    // The lost ones may include this request's last word, and nothing would send it again.
    const offLoss = this.eventBus.subscribeToLoss(() => {
      this.invoke<IpcRequestStatus[]>(this.requestsModule, IpcRequestRoutes.List).then(
        (all) => {
          const now = watching && Array.isArray(all) ? all.find((status) => status.id === id) : undefined;
          if (now) told(now);
        },
        () => { /* No worse than before the question: the next snapshot, or the answer, still comes. */ });
    });
    return () => {
      watching = false;
      offUpdates();
      offLoss();
    };
  }

  /**
   * Ask the host to cancel a request this page gave up on. The answer to THIS is nobody's: the request's own answer
   * says what happened, and a host without request tracking refuses the route, which is no failure worth reporting.
   */
  private cancelOnHost(requestId: string): void {
    if (this.disposed || !this.transport) return;
    try {
      this.transport.post(JSON.stringify(
        envelope(this.requestsModule, IpcRequestRoutes.Cancel, { payload: { requestId } })));
    } catch {
      // The channel is gone, and the host's own teardown cancels what it was running.
    }
  }

  /**
   * Send WITHOUT awaiting a reply, and return the request id: for work that streams its results back as
   * notifications (D23), and for a command nobody waits on. One slow request somebody does wait on is
   * {@link invoke} with a `signal`.
   *
   * ⚠ Awaited or not, a handler's code before its first `await` runs on the host's UI thread.
   *
   * A failed response is reported through `onPostError` (default `console.error`) rather than
   * dropped. The id is remembered for that — see {@link ShenoraBridgeOptions.maxTrackedPosts}. No
   * timer is set, so there is no deadline.
   *
   * ⚠ No transport (a plain browser tab) is a silent no-op, and **so is a DISPOSED bridge** — where
   * `invoke` would reject with `NO_TRANSPORT`, this just returns the id, so a stale reference kept
   * across a {@link configureBridge} swap looks like it is still sending. `isAvailable` is the check.
   */
  post<TPayload = unknown>(module: string, type: string, options: PostOptions<TPayload> = {}): string {
    const request = envelope(module, type, options);
    if (this.disposed || !this.transport) return request.id;

    // Remembered ONLY to report a failure, drop-oldest at the cap.
    if (this.unawaited.size >= this.maxTrackedPosts) {
      const oldest = this.unawaited.keys().next();
      if (!oldest.done) this.unawaited.delete(oldest.value);
    }
    this.unawaited.set(request.id, { module, type });

    try {
      this.transport.post(JSON.stringify(request));
    } catch (error) {
      this.unawaited.delete(request.id);
      this.onPostError({
        module,
        type,
        id: request.id,
        error: {
          code: IpcErrorCodes.noTransport,
          message: error instanceof Error ? error.message : String(error),
        },
      });
    }
    return request.id;
  }

  /**
   * The ready handshake: tells the host the page's listeners are attached, which starts
   * notification delivery (events buffered host-side arrive in the first batch). Call once the
   * app shell has subscribed — a reloaded page calls it again on its fresh startup, which is
   * also the host's cue to reset per-page state. No-transport is a silent no-op so browser dev
   * doesn't error.
   *
   * ⚠ Any per-page state YOUR host resets on this handshake races whatever the page sent before it,
   * and in React that is structural rather than bad luck: CHILD effects run before PARENT effects.
   *
   * ⚠ The returned promise REJECTS on a failed handshake (disposed bridge, timeout). Handle it —
   * `void bridge.notifyReady()` turns that into an unhandled rejection, which in a WebView2 page is
   * a silent console error.
   */
  async notifyReady<TPayload = unknown>(payload?: TPayload): Promise<ShellInfo | undefined> {
    if (!this.transport) return undefined;
    // The host answers with what it IS and what it can do, so a page can render one tree on every
    // shell instead of sniffing the platform. A host that says nothing leaves it UNDEFINED (never
    // null — JSON null means absent on this wire) — and absent means "assume nothing", never
    // "assume desktop".
    const shell = await this.invoke<ShellInfo | undefined>(HANDSHAKE_MODULE, HANDSHAKE_TYPE, { payload });
    this.shellInfo = shell && typeof shell === 'object' && typeof shell.name === 'string'
      ? { name: shell.name, capabilities: Array.isArray(shell.capabilities) ? shell.capabilities : [] }
      : undefined;
    return this.shellInfo;
  }

  /**
   * What the host said it was during {@link notifyReady} — undefined before the handshake, or when
   * the host advertised nothing. Cached so components can read it synchronously while rendering; a
   * capability learned after layout is a visible flash.
   */
  get shell(): ShellInfo | undefined {
    return this.shellInfo;
  }

  /** Reject everything in flight with `DISCONNECTED` and detach from the transport. */
  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    this.unsubscribe?.();
    for (const id of [...this.pending.keys()]) {
      this.settle(id, (entry) => entry.reject(failure(IpcErrorCodes.disconnected, entry.module, entry.type,
        'was not answered before the bridge was disposed. It may still have run.')));
    }
    // Pure bookkeeping with nothing to settle — dropped so a disposed bridge holds no references.
    this.unawaited.clear();
  }

  private onHostMessage(message: string): void {
    let parsed: unknown;
    try {
      parsed = JSON.parse(message) as unknown;
    } catch (error) {
      console.error('[shenora] ignored unparseable host message:', error);
      return;
    }

    // ⚠ A literal `null` is VALID JSON and survives the parse, and property access on it throws —
    // out of a transport listener, i.e. an uncaught page error with no caller to catch it. Anything
    // that is not an object simply is not ours.
    if (parsed === null || typeof parsed !== 'object') return;
    const { category } = parsed as { category?: string };

    if (category === IpcCategories.ipc) {
      const response = parsed as IpcResponse;
      if (typeof response.id !== 'string') return;
      const answered = this.settle(response.id, (entry) => {
        if (response.success) entry.resolve(response.data);
        else entry.reject(new ShenoraError(response.error ?? { code: IpcErrorCodes.unknownError }));
      });
      if (answered) return;
      // Either this answers a one-way `post`, whose FAILURE must be surfaced because there is no promise to reject, or
      // it is foreign, or late for a caller who did not ask to hear it, and stays ignored.
      const posted = this.unawaited.get(response.id);
      if (!posted) return;
      this.unawaited.delete(response.id);
      if (!response.success) {
        this.onPostError({
          module: posted.module,
          type: posted.type,
          id: response.id,
          error: response.error ?? { code: IpcErrorCodes.unknownError },
        });
      }
      return;
    }

    if (category === IpcCategories.notification) {
      // Always a batch (a single notification is a batch of one) — unbundle in order.
      const batch = parsed as IpcNotificationBatch;
      if (!Array.isArray(batch.payload)) return;
      for (const item of batch.payload) {
        if (item && typeof item.module === 'string' && typeof item.type === 'string') {
          this.eventBus.emit({ module: item.module, type: item.type, payload: item.payload, scope: item.scope });
        }
      }
      // AFTER the batch: a store reloads on this, and must not fold these older events over the fresh snapshot.
      if (typeof batch.dropped === 'number' && batch.dropped > 0) {
        console.warn(`[shenora] the host lost ${batch.dropped} notification(s); stores with a snapshot reload.`);
        this.eventBus.reportLoss(batch.dropped);
      }
    }
    // Unknown categories: not ours — ignore (forward compatibility).
  }
}

let defaultBridge: ShenoraBridge | undefined;

/** The lazy default bridge (created with default options on first use). */
export function getBridge(): ShenoraBridge {
  return (defaultBridge ??= new ShenoraBridge());
}

/**
 * Create the default bridge with options — call once at startup, before anything uses
 * {@link getBridge}. Calling again (tests, HMR) disposes the previous default first.
 */
export function configureBridge(options: ShenoraBridgeOptions): ShenoraBridge {
  defaultBridge?.dispose();
  defaultBridge = new ShenoraBridge(options);
  return defaultBridge;
}
