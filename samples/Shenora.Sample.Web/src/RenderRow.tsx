import { useShenoraInvoke } from '@shenora/react';
import { Row } from './Row';

const ok: React.CSSProperties = { color: '#7fd18c' };
const bad: React.CSSProperties = { color: '#d1907f' };
const quiet: React.CSSProperties = { color: '#9a9a9a' };

/**
 * Lease a pooled OFF-SCREEN browser session in the host and render a page in it (`RENDER`, RenderProbe.cs): the title and
 * the length that come back are from the off-screen page's LIVE DOM, so its script ran. The host's navigation guard says
 * which addresses it may render.
 *
 * useShenoraInvoke and not a bare `invoke`: the host waits up to 60 s for a free session, and the bridge's 30 s default
 * gave up first, saying "failed" for a render that then ran with nobody to show it to. A second click while one runs
 * sends nothing.
 *
 * @param url What to render; none yet keeps the button off.
 */
export function RenderRow({ url, label, centered }: { url: string | undefined; label: string; centered?: boolean }) {
  const render = useShenoraInvoke<{ length: number; title: string }, { url: string }>('RENDER', 'PROBE');
  const text = {
    idle: 'sessions: idle',
    running: 'leasing an offscreen session…',
    stopping: 'stopping…',
    cancelled: 'stopped',
    completed: `offscreen "${render.data?.title}" rendered — ${render.data?.length} chars of live DOM`,
    failed: `refused/failed: ${render.error?.message}`,
  }[render.state];

  return (
    <Row centered={centered}>
      <button data-testid="btn-render" disabled={!url || render.state === 'running'} onClick={() => url && render.run({ url })}>
        {label}
      </button>
      <span data-testid="render-state" style={render.state === 'completed' ? ok : render.state === 'failed' ? bad : quiet}>{text}</span>
    </Row>
  );
}
