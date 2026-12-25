// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

/**
 * The MAUI sample's page, the file the app carries, over the built client it carries with it. It has no bundler and no
 * React, so nothing else here would notice it breaking. Two stand-ins: MAUI's `HybridWebView` object, which the test
 * answers for, and `import()`, since jsdom runs no module script.
 */
// Read as a file: vite refuses `?raw` outside this project, and the project carries no Node types.
const { readFileSync } = await vi.importActual<{ readFileSync(path: string, encoding: 'utf8'): string }>('node:fs');
const page = readFileSync('../Shenora.Sample.Maui/Resources/Raw/wwwroot/index.html', 'utf8');

interface Sent { id: string; module: string; type: string; payload?: Record<string, unknown> }

const client = import.meta.glob('../../../src/Shenora.React/dist/*.js');
const load = (name: string): Promise<unknown> => {
  const found = client[`../../../src/Shenora.React/dist/${name.replace('./shenora/', '')}`];
  if (!found) throw new Error(`the app does not carry ${name}`);
  return found();
};

let sent: Sent[];
const say = (message: unknown): void => {
  window.dispatchEvent(new CustomEvent('HybridWebViewMessageReceived', { detail: { message: JSON.stringify(message) } }));
};
const answer = async (request: Sent, data?: unknown): Promise<void> => {
  say({ category: 'ipc', id: request.id, success: true, data });
  await settle();
};
const refuse = async (request: Sent, code: string): Promise<void> => {
  say({ category: 'ipc', id: request.id, success: false, error: { code } });
  await settle();
};
const snapshot = async (id: string, state: string, value: number): Promise<void> => {
  say({ category: 'notification', id: 'n', payload: [{ module: 'SHENORA.REQUESTS', type: 'REQUEST_UPDATED', payload: work(id, state, value) }] });
  await settle();
};
const work = (id: string, state: string, value: number) =>
  ({ id, module: 'SAMPLE_LOGIC', type: 'SLOW_WORK', state, progress: { value, total: 10 }, startedAt: '' });
const settle = async (): Promise<void> => { for (let i = 0; i < 10; i++) await Promise.resolve(); };

const last = (type: string): Sent => {
  const found = sent.filter((request) => request.type === type).at(-1);
  if (!found) throw new Error(`the page sent no ${type}`);
  return found;
};
const button = (id: string) => document.getElementById(id) as HTMLButtonElement;
const line = () => document.getElementById('wstate')!.textContent;

/** Load the page, as a new document does, and take it through its handshake. */
async function open(running: unknown[] = []): Promise<void> {
  sent = [];
  const [, body, script] = /<body>([\s\S]*)<script type="module">([\s\S]*)<\/script>/.exec(page)!;
  document.body.innerHTML = body;
  const run = Object.getPrototypeOf(async () => {}).constructor('load', script.replaceAll('import(', 'load(')) as
    (load: (name: string) => Promise<unknown>) => Promise<void>;
  vi.resetModules();   // a document has its own client
  await run(load);
  await answer(last('READY'), { name: 'android', capabilities: [] });
  await answer(last('LIST'), running);
}

let listening: [string, EventListenerOrEventListenerObject][];

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
  listening = [];
  const listen = window.addEventListener.bind(window);
  vi.spyOn(window, 'addEventListener').mockImplementation((type: string, listener: EventListenerOrEventListenerObject) => {
    listening.push([type, listener]);
    listen(type, listener);
  });
  vi.stubGlobal('visualViewport', undefined);
  vi.stubGlobal('HybridWebView', { SendRawMessage: (message: string) => { sent.push(JSON.parse(message) as Sent); } });
  // jsdom plays nothing.
  for (const name of ['load', 'pause'] as const) vi.spyOn(HTMLMediaElement.prototype, name).mockImplementation(() => {});
});
afterEach(() => {
  for (const [type, listener] of listening) window.removeEventListener(type, listener);
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("the MAUI sample's slow request", () => {
  it('is told to stop, and says so only once the host has answered', async () => {
    await open();
    button('wstart').click();
    const started = last('SLOW_WORK');
    await snapshot(started.id, 'running', 3);
    expect(line()).toBe('slow work: working: 3 of 10');

    button('wstop').click();
    await settle();
    expect(last('CANCEL').payload).toEqual({ requestId: started.id });
    expect(line()).toContain('stopping: 3 of 10');
    expect(button('wstart').disabled).toBe(true);

    await refuse(started, 'OPERATION_CANCELLED');
    expect(line()).toBe('slow work: stopped at 3 of 10');
    expect(button('wstart').disabled).toBe(false);
  });

  it('may finish all the same', async () => {
    await open();
    button('wignore').click();
    button('wstart').click();
    const started = last('SLOW_WORK');
    expect(started.payload).toMatchObject({ finishAnyway: true });

    button('wstop').click();
    await answer(started, { steps: 10, toldToStop: true });

    expect(line()).toBe('slow work: finished, although it was told to stop');
  });

  it('is found again by the page that comes after the one that sent it, and can be stopped there', async () => {
    await open([work('from-before', 'running', 4), work('older', 'completed', 10)]);
    expect(line()).toBe('slow work: still working for the page before this one: 4 of 10');
    expect(button('wstart').disabled).toBe(true);

    button('wstop').click();
    expect(last('CANCEL').payload).toEqual({ requestId: 'from-before' });
    await snapshot('from-before', 'running', 5);
    expect(line()).toContain('stopping');

    await snapshot('from-before', 'cancelled', 5);
    expect(line()).toBe("slow work: the last page's work stopped at 5 of 10");
    expect(button('wstart').disabled).toBe(false);
  });

  it('is asked about again when the host lost events, one of which may have been its end', async () => {
    await open([work('from-before', 'running', 4)]);

    say({ category: 'notification', id: 'n', payload: [], dropped: 2 });
    await settle();
    await answer(last('LIST'), [work('from-before', 'completed', 10)]);

    expect(line()).toContain("the last page's work finished");
  });
});
