// @vitest-environment jsdom
import { configureBridge, type IpcRequest } from '@shenora/react';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { StreamViewer } from './StreamViewer';

/**
 * The pane against a host whose every answer and event the test sends when it chooses: starting a browser takes
 * seconds, and these are about what a person does in them. The bridge, the bus and the hooks are the shipped ones. The
 * host's half of the same story is `StreamModuleTests`.
 */
class Host {
  posted: IpcRequest<Record<string, unknown>>[] = [];
  private tell: (message: string) => void = () => {};

  transport = {
    post: (message: string) => { this.posted.push(JSON.parse(message)); },
    subscribe: (listener: (message: string) => void) => { this.tell = listener; return () => {}; },
  };

  /** Every request of one route, oldest first. */
  sent = (type: string) => this.posted.filter((request) => request.type === type);
  last = (type: string) => this.sent(type).at(-1)!;

  answer = (request: IpcRequest, data: unknown = {}) =>
    this.say({ category: 'ipc', id: request.id, success: true, data });
  refuse = (request: IpcRequest, code: string) =>
    this.say({ category: 'ipc', id: request.id, success: false, error: { code } });

  /** An event about the stream that `start` asked for. */
  event = (start: IpcRequest | { scope?: string }, type: string, payload: unknown) =>
    this.say({ category: 'notification', id: 'n', payload: [{ module: 'STREAM', type, payload, scope: start.scope }] });
  ended = (start: IpcRequest | { scope?: string }, reason: string) => this.event(start, 'ENDED', { reason });
  frame = (start: IpcRequest, bytes: string) =>
    this.event(start, 'FRAME', { bytes, format: 'jpeg', width: 800, height: 600 });

  private say = (message: unknown) => act(async () => this.tell(JSON.stringify(message)));
}

const button = (name: 'start' | 'stop') => screen.getByTestId<HTMLButtonElement>(`stream-${name}`);
const click = (name: 'start' | 'stop') => act(async () => { fireEvent.click(button(name)); });
const picture = () => screen.getByTestId<HTMLImageElement>('stream-frame').src;
const text = () => document.body.textContent ?? '';

let host: Host;

beforeEach(() => {
  host = new Host();
  configureBridge({ transport: host.transport });
});
afterEach(cleanup);

/** Click start and have the host say it runs. */
async function run(): Promise<IpcRequest> {
  await click('start');
  const start = host.last('START');
  await host.answer(start, { started: true });
  return start;
}

describe('StreamViewer', () => {
  it('stops one whose browser is still starting, at once, and tells the host which', async () => {
    render(<StreamViewer hosted />);
    await click('start');
    const start = host.last('START');
    expect(text()).toContain('starting a browser');

    await click('stop');

    expect(text()).toContain('not streaming');
    expect(text()).not.toContain('stream error');
    expect(button('start').disabled).toBe(false);
    expect(host.last('CANCEL').payload).toEqual({ requestId: start.id });
    expect(start.scope).toBeTruthy();
    expect(host.last('STOP').scope).toBe(start.scope);
  });

  it('starts again before the stop was answered, and that answer is not about the new one', async () => {
    render(<StreamViewer hosted />);
    await click('start');
    await click('stop');
    await click('start');
    expect(host.sent('START')).toHaveLength(2);

    await host.answer(host.last('STOP'));

    expect(text()).toContain('starting a browser');
    expect(button('stop').disabled).toBe(false);   // or the browser now starting could not be stopped
    await host.answer(host.last('START'), { started: true });
    expect(text()).toContain('waiting for the first frame');
  });

  it('does not take the end of the stream before for the end of this one', async () => {
    render(<StreamViewer hosted />);
    const first = await run();
    await click('stop');
    await host.answer(host.last('STOP'));
    const second = await run();

    await host.ended(first, 'Disposed');   // batched, so it can come after all of that

    expect(button('stop').disabled).toBe(false);
    expect(text()).not.toContain('ended:');
    await host.frame(second, 'AAEC');
    expect(text()).toContain('streaming 800×600');
  });

  it('shows no picture of the stream before', async () => {
    render(<StreamViewer hosted />);
    const first = await run();
    await host.frame(first, 'OLD0');
    await click('stop');
    await host.answer(host.last('STOP'));
    await run();

    await host.frame(first, 'OLD1');

    expect(picture()).not.toContain('OLD');
    expect(text()).toContain('waiting for the first frame');
  });

  /** The end is batched, so for a moment the stop is answered and the picture still there. */
  it('does not say it streams once it was stopped', async () => {
    render(<StreamViewer hosted />);
    const start = await run();
    await host.frame(start, 'AAEC');
    expect(text()).toContain('streaming 800×600');

    await click('stop');
    await host.answer(host.last('STOP'));
    expect(text()).toContain('not streaming');

    await host.ended(start, 'Disposed');
    expect(text()).toContain('ended: Disposed');
  });

  /** After a reload the host ends the old page's stream, and the new page's listeners hear of it. */
  it('says nothing about a stream it never started', async () => {
    render(<StreamViewer hosted />);

    await host.ended({ scope: 'the-page-before' }, 'Disposed');

    expect(text()).toContain('not streaming');
    expect(text()).not.toContain('ended:');
  });

  it('is not left running by a stream whose end came before the answer to its start', async () => {
    render(<StreamViewer hosted />);
    await click('start');
    const start = host.last('START');

    await host.ended(start, 'RendererFailed');
    await host.answer(start, { started: true });

    expect(text()).toContain('RendererFailed');
    expect(button('start').disabled).toBe(false);
    expect(host.sent('INPUT')).toHaveLength(0);
  });

  it('says why a start failed, and can start again', async () => {
    render(<StreamViewer hosted />);
    await click('start');

    await host.refuse(host.last('START'), 'STREAM_DIED');

    expect(text()).toContain('stream error');
    await run();
    expect(text()).not.toContain('stream error');
  });

  it('keeps stop there when the stop itself failed', async () => {
    render(<StreamViewer hosted />);
    await run();
    await click('stop');

    await host.refuse(host.last('STOP'), 'UNKNOWN_ERROR');

    expect(text()).toContain('stream error');
    expect(button('stop').disabled).toBe(false);
  });

  /** The pointer crosses the pane on its way to the button, so input is always under way when a stream stops. */
  it('does not report input that arrived after the stop as an error', async () => {
    render(<StreamViewer hosted />);
    const start = await run();
    const input = host.last('INPUT');
    expect(input.scope).toBe(start.scope);
    await click('stop');
    await host.answer(host.last('STOP'));

    await host.refuse(input, 'STREAM_NOT_RUNNING');

    expect(text()).not.toContain('stream error');
  });

  it('stops what is starting when the pane goes away, and sends nothing when there is nothing', async () => {
    const pane = render(<StreamViewer hosted />);
    await click('start');
    const start = host.last('START');
    pane.unmount();
    expect(host.last('CANCEL').payload).toEqual({ requestId: start.id });
    expect(host.last('STOP').scope).toBe(start.scope);

    host.posted = [];
    render(<StreamViewer hosted />).unmount();
    expect(host.posted).toEqual([]);
  });
});
