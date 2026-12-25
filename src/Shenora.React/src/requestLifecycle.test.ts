// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ShenoraBridge, type ShenoraBridgeOptions } from './bridge.js';
import { ShenoraEventBus } from './eventBus.js';
import { useShenoraInvoke, useShenoraQuery } from './hooks.js';
import { createShenoraStore } from './store.js';
import { FakeTransport } from './testing/fakeTransport.js';
import {
  IpcCategories, IpcErrorCodes, IpcRequestEventTypes, IpcRequestRoutes, IpcRequestsModuleName, IpcRequestStates,
  type IpcRequestStatus,
} from './types.js';

function setup(options: ShenoraBridgeOptions = {}) {
  const transport = new FakeTransport();
  const bus = new ShenoraEventBus();
  const bridge = new ShenoraBridge({ transport, eventBus: bus, ...options });
  return { transport, bus, bridge };
}

/** One host snapshot of a request, as the tracker publishes it. */
function snapshot(id: string, change: Partial<IpcRequestStatus> = {}): IpcRequestStatus {
  return { id, module: 'APP', type: 'SCAN', state: IpcRequestStates.Running, startedAt: '', ...change };
}

/** Push snapshots the way the host does: as one notification batch. */
function push(transport: FakeTransport, statuses: IpcRequestStatus[], dropped?: number): void {
  transport.emitFromHost({
    category: IpcCategories.notification, id: 'b', timestamp: '', dropped,
    payload: statuses.map((payload) => ({ module: IpcRequestsModuleName, type: IpcRequestEventTypes.Updated, payload })),
  });
}

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

describe('an aborted invoke', () => {
  it('rejects at once and asks the host to cancel that request', async () => {
    const onPostError = vi.fn();
    const { transport, bridge } = setup({ onPostError });
    const controller = new AbortController();
    const call = bridge.invoke('APP', 'SCAN', { signal: controller.signal, timeoutMs: Infinity });
    const id = transport.lastRequest().id;

    controller.abort();

    await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
    expect(transport.posted).toHaveLength(2);
    expect(transport.lastRequest()).toMatchObject({
      module: IpcRequestsModuleName, type: IpcRequestRoutes.Cancel, payload: { requestId: id },
    });

    // A host with no request tracking refuses the route, and the handler may still answer: both are nobody's.
    transport.fail(transport.lastRequest().id, IpcErrorCodes.noHandler);
    transport.respond(id, 'late');
    expect(onPostError).not.toHaveBeenCalled();
  });

  it('sends nothing when the signal was aborted before the call', async () => {
    const { transport, bridge } = setup();
    await expect(bridge.invoke('APP', 'SCAN', { signal: AbortSignal.abort() }))
      .rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
    expect(transport.posted).toHaveLength(0);
  });

  it('cancels through a renamed host module', async () => {
    const { transport, bridge } = setup({ requestsModule: 'MY.REQUESTS' });
    const controller = new AbortController();
    const call = bridge.invoke('APP', 'SCAN', { signal: controller.signal });
    controller.abort();
    await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
    expect(transport.lastRequest().module).toBe('MY.REQUESTS');
  });

  it('leaves a long-lived signal once the request is over, however it ended', async () => {
    const { transport, bridge } = setup();
    const controller = new AbortController();
    const added = vi.spyOn(controller.signal, 'addEventListener');
    const removed = vi.spyOn(controller.signal, 'removeEventListener');
    const { signal } = controller;

    const answered = bridge.invoke('APP', 'A', { signal });
    transport.respondToLast(1);
    await expect(answered).resolves.toBe(1);

    const timedOut = bridge.invoke('APP', 'B', { signal, timeoutMs: 10 });
    vi.advanceTimersByTime(10);
    await expect(timedOut).rejects.toMatchObject({ code: IpcErrorCodes.timeout });

    const disposed = bridge.invoke('APP', 'C', { signal });
    bridge.dispose();
    await expect(disposed).rejects.toMatchObject({ code: IpcErrorCodes.disconnected });

    expect(added).toHaveBeenCalledTimes(3);
    expect(removed).toHaveBeenCalledTimes(3);
    controller.abort();
    expect(transport.routes()).toEqual(['A', 'B', 'C']);
  });

  it('stops waiting for a browser fallback', async () => {
    const { bridge } = setup({ transport: null, fallback: () => new Promise(() => {}) });
    const controller = new AbortController();
    const call = bridge.invoke('APP', 'SCAN', { signal: controller.signal, timeoutMs: Infinity });
    controller.abort();
    await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
  });
});

describe('a request that was given up on', () => {
  it('tells its caller how it really ended, once', async () => {
    const { transport, bridge } = setup();
    const onLateResponse = vi.fn();
    for (const answer of ['stopped', 'finished anyway'] as const) {
      const controller = new AbortController();
      const call = bridge.invoke('APP', 'SCAN', { signal: controller.signal, onLateResponse });
      const { id } = transport.lastRequest();
      controller.abort();
      await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
      expect(onLateResponse).not.toHaveBeenCalled();

      if (answer === 'stopped') transport.fail(id, IpcErrorCodes.operationCancelled);
      else transport.respond(id, answer);
      transport.respond(id, 'a second answer is nobody\'s');
      expect(onLateResponse).toHaveBeenCalledTimes(1);
      expect(onLateResponse.mock.calls[0]![0]).toMatchObject(answer === 'stopped'
        ? { success: false, error: { code: IpcErrorCodes.operationCancelled } }
        : { success: true, data: answer });
      onLateResponse.mockClear();
    }
  });

  it('is told of the answer that came after a timeout, and nothing asks the host to stop', async () => {
    const { transport, bridge } = setup();
    const onLateResponse = vi.fn();
    const call = bridge.invoke('APP', 'SCAN', { timeoutMs: 10, onLateResponse });
    vi.advanceTimersByTime(10);
    await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.timeout });
    transport.respondToLast('late');
    expect(onLateResponse).toHaveBeenCalledExactlyOnceWith({ success: true, data: 'late' });
    expect(transport.routes()).toEqual(['SCAN']);
  });

  it('is told that nobody will know when the bridge closes first', async () => {
    const { bridge } = setup();
    const onLateResponse = vi.fn();
    const controller = new AbortController();
    const call = bridge.invoke('APP', 'SCAN', { signal: controller.signal, onLateResponse });
    controller.abort();
    await expect(call).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
    bridge.dispose();
    expect(onLateResponse).toHaveBeenCalledTimes(1);
    expect(onLateResponse.mock.calls[0]![0]).toMatchObject({ success: false, error: { code: IpcErrorCodes.disconnected } });
  });

  it('is not told when its caller waited it out, and a throwing callback breaks nothing', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { transport, bridge } = setup();
    const waited = vi.fn();
    const call = bridge.invoke('APP', 'A', { onLateResponse: waited });
    transport.respondToLast(1);
    await expect(call).resolves.toBe(1);
    expect(waited).not.toHaveBeenCalled();

    const controller = new AbortController();
    const failing = bridge.invoke('APP', 'B', {
      signal: controller.signal, onLateResponse: () => { throw new Error('the app\'s own bug'); },
    });
    const { id } = transport.lastRequest();
    controller.abort();
    await expect(failing).rejects.toMatchObject({ code: IpcErrorCodes.operationCancelled });
    expect(() => transport.respond(id, 2)).not.toThrow();
    expect(logged).toHaveBeenCalledTimes(1);
  });

  it('hears a browser fallback that settles late, whatever it throws', async () => {
    let fail: (error: unknown) => void = () => {};
    const { bridge } = setup({ transport: null, fallback: () => new Promise((_, reject) => { fail = reject; }) });
    const onLateResponse = vi.fn();
    const call = bridge.invoke('APP', 'SCAN', { timeoutMs: 10, onLateResponse });
    vi.advanceTimersByTime(10);
    await expect(call).rejects.toMatchObject({
      code: IpcErrorCodes.timeout, message: expect.stringContaining('(in the configured fallback)') as string,
    });
    fail(new Error('preview broke'));
    await act(async () => {});
    expect(onLateResponse.mock.calls[0]![0]).toMatchObject({
      success: false, error: { code: IpcErrorCodes.unknownError, message: 'preview broke' },
    });
  });
});

describe('an answer that arrived in time', () => {
  it('from a browser fallback: at once or later, whatever it throws, and with nothing left behind', async () => {
    const thrown = new Error('preview broke');
    const answers: Record<string, () => unknown> = {
      NOW: () => 'now', LATER: () => Promise.resolve('later'), THROWS: () => { throw thrown; }, REJECTS: () => Promise.reject(thrown),
    };
    const { bridge } = setup({ transport: null, fallback: (request) => answers[request.type]!() });
    await expect(bridge.invoke('APP', 'NOW')).resolves.toBe('now');
    await expect(bridge.invoke('APP', 'LATER')).resolves.toBe('later');
    await expect(bridge.invoke('APP', 'THROWS')).rejects.toBe(thrown);
    await expect(bridge.invoke('APP', 'REJECTS')).rejects.toBe(thrown);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('to a one-way post: reported once when it failed, and never when it did not', () => {
    const onPostError = vi.fn();
    const { transport, bridge } = setup({ onPostError });
    const failed = bridge.post('APP', 'SAVE');
    transport.fail(failed, 'DISK_FULL');
    transport.fail(failed, 'DISK_FULL');
    transport.respond(bridge.post('APP', 'SAVE'), null);
    expect(onPostError).toHaveBeenCalledExactlyOnceWith({ module: 'APP', type: 'SAVE', id: failed, error: { code: 'DISK_FULL' } });
  });
});

describe('a request that never left', () => {
  it('says NO_TRANSPORT when the channel refuses the post, and keeps nothing', async () => {
    const transport = new FakeTransport();
    transport.post = () => { throw new Error('channel closed'); };
    const { bridge } = setup({ transport });
    await expect(bridge.invoke('APP', 'SCAN')).rejects.toMatchObject({
      code: IpcErrorCodes.noTransport, message: expect.stringContaining('channel closed') as string,
    });
    expect(vi.getTimerCount()).toBe(0);
  });
});

describe('the progress of one request', () => {
  it('reaches its caller only, and stops with the wait', async () => {
    const { transport, bus, bridge } = setup();
    const onProgress = vi.fn();
    const call = bridge.invoke('APP', 'SCAN', { onProgress });
    const { id } = transport.lastRequest();

    push(transport, [snapshot('another'), snapshot(id, { progress: { value: 3, total: 10 } })]);
    expect(onProgress).toHaveBeenCalledExactlyOnceWith(snapshot(id, { progress: { value: 3, total: 10 } }));

    transport.respond(id, 'done');
    await expect(call).resolves.toBe('done');
    push(transport, [snapshot(id, { state: IpcRequestStates.Completed })]);
    expect(onProgress).toHaveBeenCalledTimes(1);
    expect(bus.getSubscriptionCount()).toBe(0);
  });

  it('is read again from the host when notifications were lost', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {});
    const { transport, bridge } = setup();
    const onProgress = vi.fn();
    const call = bridge.invoke('APP', 'SCAN', { onProgress });
    const { id } = transport.lastRequest();

    push(transport, [], 40);
    expect(transport.lastRequest()).toMatchObject({ module: IpcRequestsModuleName, type: IpcRequestRoutes.List });
    transport.respondToLast([snapshot('another'), snapshot(id, { progress: { value: 9 } })]);
    await act(async () => {});
    expect(onProgress).toHaveBeenCalledExactlyOnceWith(snapshot(id, { progress: { value: 9 } }));

    // The answer beat the list: the caller is gone, so what the list says is nobody's.
    push(transport, [], 1);
    const list = transport.lastRequest().id;
    transport.respond(id, 'done');
    await expect(call).resolves.toBe('done');
    transport.respond(list, [snapshot(id, { progress: { value: 10 } })]);
    await act(async () => {});
    expect(onProgress).toHaveBeenCalledTimes(1);
  });
});

describe('useShenoraInvoke', () => {
  function slow(options: { timeoutMs?: number } = {}) {
    const env = setup();
    const hook = renderHook(() =>
      useShenoraInvoke<string, { path: string }>('APP', 'SCAN', { bridge: env.bridge, ...options }));
    const start = (): string => {
      act(() => hook.result.current.run({ path: '/a' }));
      return env.transport.lastRequest().id;
    };
    const answer = (send: () => void): Promise<void> => act(async () => send());
    return { ...env, ...hook, start, answer };
  }

  it('runs, reports progress and completes, with no time limit of its own', async () => {
    const { transport, result, start, answer } = slow();
    expect(result.current.state).toBe('idle');
    const id = start();
    expect(transport.lastRequest()).toMatchObject({ module: 'APP', type: 'SCAN', payload: { path: '/a' } });
    expect(vi.getTimerCount()).toBe(0);

    act(() => push(transport, [snapshot(id, { progress: { value: 2, total: 4 }, detail: { text: 'b.txt' } })]));
    expect(result.current).toMatchObject({ state: 'running', progress: { value: 2, total: 4 }, detail: { text: 'b.txt' } });

    act(() => result.current.run({ path: '/a' })); // the double click
    expect(transport.routes()).toEqual(['SCAN']);

    await answer(() => transport.respond(id, 'ok'));
    expect(result.current).toMatchObject({ state: 'completed', data: 'ok', progress: { value: 2, total: 4 } });
  });

  it('is stopping until the host says it stopped', async () => {
    const { transport, result, start, answer } = slow();
    const id = start();
    await answer(() => result.current.cancel());
    expect(result.current.state).toBe('stopping');
    expect(transport.lastRequest()).toMatchObject({ type: 'CANCEL', payload: { requestId: id } });
    act(() => result.current.cancel());
    expect(transport.routes()).toEqual(['SCAN', 'CANCEL']);

    await answer(() => transport.fail(id, IpcErrorCodes.operationCancelled));
    expect(result.current).toMatchObject({ state: 'cancelled', error: undefined });
  });

  it('says completed when the handler finished despite the stop, and failed when the channel closed', async () => {
    const { transport, bridge, result, start, answer } = slow();
    const first = start();
    await answer(() => result.current.cancel());
    await answer(() => transport.respond(first, 'too late to stop'));
    expect(result.current).toMatchObject({ state: 'completed', data: 'too late to stop' });

    start();
    expect(result.current).toMatchObject({ state: 'running', data: undefined });
    await answer(() => result.current.cancel());
    await answer(() => bridge.dispose());
    expect(result.current).toMatchObject({ state: 'failed', error: { code: IpcErrorCodes.disconnected } });
  });

  it('can run again while the last one is stopping, whose answer then says nothing', async () => {
    const { transport, result, start, answer } = slow();
    const first = start();
    await answer(() => result.current.cancel());
    const second = start();
    await answer(() => transport.fail(first, IpcErrorCodes.operationCancelled));
    expect(result.current.state).toBe('running');
    await answer(() => transport.respond(second, 'second'));
    expect(result.current).toMatchObject({ state: 'completed', data: 'second' });
  });

  it('shows a stop asked for elsewhere, and ends with the request\'s own answer', async () => {
    const { transport, result, start, answer } = slow();
    const id = start();
    act(() => push(transport, [snapshot(id, { state: IpcRequestStates.Cancelled })]));
    expect(result.current.state).toBe('stopping');
    await answer(() => transport.fail(id, IpcErrorCodes.operationCancelled));
    expect(result.current.state).toBe('cancelled');
  });

  it('replaces a timeout with the answer that came after it', async () => {
    const { transport, result, start, answer } = slow({ timeoutMs: 10 });
    const id = start();
    await answer(() => vi.advanceTimersByTime(10));
    expect(result.current).toMatchObject({ state: 'failed', error: { code: IpcErrorCodes.timeout } });
    await answer(() => transport.respond(id, 'late'));
    expect(result.current).toMatchObject({ state: 'completed', data: 'late', error: undefined });
  });

  it('shows nothing of another scope\'s run, and does not let it block this one', async () => {
    const { transport, bridge } = setup();
    const { result, rerender } = renderHook(
      ({ scope }: { scope: string }) => useShenoraInvoke<string>('APP', 'SCAN', { bridge, scope }),
      { initialProps: { scope: 'a' } },
    );
    act(() => result.current.run());
    const first = transport.lastRequest().id;

    rerender({ scope: 'b' });
    expect(result.current.state).toBe('idle');
    act(() => result.current.cancel()); // nothing of b's is running, and a's is not this page's to stop
    expect(transport.routes()).toEqual(['SCAN']);

    act(() => result.current.run());
    const second = transport.lastRequest();
    expect(second.scope).toBe('b');
    await act(async () => transport.respond(first, 'of a'));
    expect(result.current).toMatchObject({ state: 'running', data: undefined });
    await act(async () => transport.respond(second.id, 'of b'));
    expect(result.current).toMatchObject({ state: 'completed', data: 'of b' });
  });
});

describe('useShenoraQuery', () => {
  it('never shows one input\'s data for another, not even when the new fetch fails', async () => {
    const { transport, bridge } = setup();
    const seen: unknown[] = [];
    const { result, rerender } = renderHook(
      ({ id }: { id: number }) => {
        const query = useShenoraQuery<string>('APP', 'GET', { bridge, payload: { id } });
        seen.push([id, query.data]);
        return query;
      },
      { initialProps: { id: 1 } },
    );
    await act(async () => transport.respondToLast('one'));
    expect(result.current).toMatchObject({ data: 'one', loading: false });

    rerender({ id: 2 });
    expect(result.current).toMatchObject({ data: undefined, loading: true });
    await act(async () => transport.fail(transport.lastRequest().id, 'GET_FAILED'));
    expect(result.current).toMatchObject({ data: undefined, loading: false, error: { code: 'GET_FAILED' } });
    expect(seen).not.toContainEqual([2, 'one']); // no render in between showed it either
  });

  it('cancels the fetch nobody waits for: changed inputs, then unmount', () => {
    const { transport, bridge } = setup();
    const { rerender, unmount, result } = renderHook(
      ({ id }: { id: number }) => useShenoraQuery('APP', 'GET', { bridge, payload: { id } }),
      { initialProps: { id: 1 } },
    );
    const first = transport.lastRequest().id;

    rerender({ id: 2 });
    expect(transport.routes()).toEqual(['GET', 'CANCEL', 'GET']);
    expect(transport.posted[1]!.payload).toEqual({ requestId: first });
    expect(result.current.error).toBeUndefined();

    const second = transport.lastRequest().id;
    unmount();
    expect(transport.lastRequest()).toMatchObject({ type: 'CANCEL', payload: { requestId: second } });
  });
});

describe('a mounted store', () => {
  function counter() {
    const env = setup();
    const onError = vi.fn();
    const store = createShenoraStore<{ n: number }>('COUNT', {
      initial: { n: 0 },
      snapshot: { type: 'GET', apply: (_state, data) => data as { n: number } },
      on: { ADD: (state, by: number) => ({ n: state.n + by }) },
      bridge: env.bridge, bus: env.bus, onError,
    });
    return { ...env, store, onError };
  }

  it('reloads after the batch that says the host lost events', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {});
    const { transport, store } = counter();
    store.subscribe(() => {});
    transport.respondToLast({ n: 1 });
    await act(async () => {});

    transport.emitFromHost({
      category: IpcCategories.notification, id: 'b', timestamp: '', dropped: 3,
      payload: [{ module: 'COUNT', type: 'ADD', payload: 1 }],
    });
    expect(store.getState()).toEqual({ n: 2 }); // folded, and known to be wrong
    expect(transport.routes()).toEqual(['GET', 'GET']);
    transport.respondToLast({ n: 5 });
    await act(async () => {});
    expect(store.getState()).toEqual({ n: 5 });
  });

  it('asks again for a snapshot that failed, and stops when unmounted', async () => {
    const { transport, store, onError } = counter();
    const off = store.subscribe(() => {});
    transport.fail(transport.lastRequest().id, 'NOT_READY');
    await act(async () => {});
    expect(onError).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(1_000);
    expect(transport.routes()).toEqual(['GET', 'GET']);
    transport.fail(transport.lastRequest().id, 'NOT_READY');
    await act(async () => {});

    off();
    await act(async () => {});
    vi.advanceTimersByTime(120_000);
    expect(transport.routes()).toEqual(['GET', 'GET']);
  });

  it('does not repeat a request the host can never answer', async () => {
    const { transport, store } = counter();
    store.subscribe(() => {});
    transport.fail(transport.lastRequest().id, IpcErrorCodes.noRoute);
    await act(async () => {});
    vi.advanceTimersByTime(120_000);
    expect(transport.routes()).toEqual(['GET']);
  });

  it('loads again on its first mount although refresh() ran before anyone watched', async () => {
    const { transport, store } = counter();
    const early = store.refresh();
    transport.respondToLast({ n: 1 });
    await early;
    expect(store.getState()).toEqual({ n: 1 });

    store.subscribe(() => {});
    expect(transport.routes()).toEqual(['GET', 'GET']);
  });

  it('refresh supersedes the answer still in flight', async () => {
    const { transport, store } = counter();
    store.subscribe(() => {});
    const refreshed = store.refresh();
    const [older, newer] = transport.posted;
    transport.respond(newer!.id, { n: 9 });
    transport.respond(older!.id, { n: 1 });
    await refreshed;
    expect(store.getState()).toEqual({ n: 9 });
  });
});
