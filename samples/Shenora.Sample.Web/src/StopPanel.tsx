import { IpcErrorCodes, ShenoraError, useShenoraInvoke } from '@shenora/react';
import { useState } from 'react';
import { Row } from './Row';

interface SlowWork { steps: number; stepMs: number; finishAnyway: boolean }
interface SlowWorkDone { steps: number; toldToStop: boolean }

const ok: React.CSSProperties = { color: '#7fd18c' };
const bad: React.CSSProperties = { color: '#d1907f' };
const quiet: React.CSSProperties = { color: '#9a9a9a' };

/**
 * One slow request, from the click to what really became of it. Pressing stop is a question and not an answer: the line
 * says `stopping` until the host's reply arrives, and then says which of the three it was: stopped, finished
 * all the same, or gone where nobody can tell. The route is `SLOW_WORK` in the app's portable logic, so both
 * samples' pages show this one panel.
 */
export function StopPanel({ hosted, centered }: { hosted: boolean; centered?: boolean }) {
  const [finishAnyway, setFinishAnyway] = useState(false);
  const work = useShenoraInvoke<SlowWorkDone, SlowWork>('SAMPLE_LOGIC', 'SLOW_WORK');
  const busy = work.state === 'running' || work.state === 'stopping';
  const done = work.progress ? `${work.progress.value} of ${work.progress.total}` : 'no steps yet';

  const [style, text] = ((): [React.CSSProperties, string] => {
    switch (work.state) {
      case 'idle': return [quiet, 'slow request: idle'];
      case 'running': return [ok, `working: ${done}`];
      case 'stopping': return [quiet, `stopping: ${done}, and the handler has not answered yet`];
      case 'cancelled': return [quiet, `stopped at ${done}`];
      case 'completed': return [ok, work.data?.toldToStop ? 'finished, although it was told to stop' : 'finished'];
      case 'failed': return [bad, whatFailed(work.error)];
    }
  })();

  return (
    <Row centered={centered} testId="stop-panel">
      <button
        disabled={!hosted || busy}
        data-testid="btn-work-start"
        onClick={() => work.run({ steps: 10, stepMs: 400, finishAnyway })}
      >
        start slow work (4 s)
      </button>
      <button disabled={work.state !== 'running'} data-testid="btn-work-stop" onClick={work.cancel}>stop</button>
      <label style={{ display: 'inline-flex', alignItems: 'center', gap: '0.4rem' }}>
        <input
          type="checkbox"
          checked={finishAnyway}
          disabled={busy}
          onChange={(e) => setFinishAnyway(e.target.checked)}
          style={{ margin: 0 }}
        />
        ignore the stop
      </label>
      <span role="status" style={{ ...style, minWidth: '15rem', textAlign: 'left' }}>{text}</span>
    </Row>
  );
}

/** The one failure an app must word itself: the work may have run, so "try again" would be the wrong advice. */
function whatFailed(error: Error | undefined): string {
  if (error instanceof ShenoraError && error.code === IpcErrorCodes.disconnected) {
    return 'the host went away first: it may have finished, so look before you start it again';
  }
  return error?.message ?? 'failed';
}
