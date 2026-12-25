import { getBridge, IpcErrorCodes, ShenoraError, useShenoraEvent } from '@shenora/react';
import { useCallback, useEffect, useRef, useState } from 'react';

/**
 * THE SEAM TEST for the kit's StreamingSession (P5.5 H9.5 / D21).
 *
 * The kit ships an off-screen browser that streams frames out and accepts synthetic input. It ships
 * no transport, no viewer, and no opinion about what that is for. So this file — in the SAMPLE, not
 * the library — is the product: a co-browse pane. Nothing here reaches into the kit; the whole
 * contract is the four lifecycle points (started / navigated / frames / ended) plus typed input.
 *
 * The transport being the app's job is the visible part: frames are JPEG BYTES and this bridge is
 * JSON, so the host base64s them into notifications and this decodes them into a data URL. A
 * server-backed profile would push the same bytes down a WebSocket and render them from a blob URL
 * instead — the session would not know the difference.
 *
 * Input goes back in the kit's LEGACY wire shape on purpose: it exercises the documented adoption
 * shim (`SessionInput.TryParseLegacyJson`), which is the path a real migrating consumer takes. A
 * greenfield app would send its own shape and build `SessionInput` records host-side.
 *
 * Starting a browser takes seconds, and a person stops, starts again or leaves in them. So every stream has a NAME, sent
 * as the request's `scope` and carried back by its events, and nothing here acts on an answer or an event without asking
 * whose it is: the end of the stream before arrives after the next one was started, and used to end that one here.
 */
interface Frame {
  bytes: string;
  format: string;
  width: number;
  height: number;
}

interface Ended {
  reason: string;
  detail?: string;
}

/** One stream, from the click that asked for it to its end. */
interface Stream {
  name: string;
  /** Gives up on a START the host has not answered yet. */
  starting: AbortController;
  /** Stopped, failed or ended: whatever still arrives about it changes nothing. */
  over: boolean;
}

/**
 * @param url The page to stream, this app's own unless the shell has another: a session browser in the Chromium shell is
 * served nothing of the app's, so its sample streams a page on loopback.
 */
export function StreamViewer({ hosted, url = `${window.location.origin}/` }: { hosted: boolean; url?: string }) {
  const [frame, setFrame] = useState<Frame>();
  const [ended, setEnded] = useState<Ended>();
  const [phase, setPhase] = useState<'idle' | 'starting' | 'running'>('idle');
  const running = phase === 'running';
  const [error, setError] = useState<string>();
  const imgRef = useRef<HTMLImageElement>(null);
  const held = useRef(false);
  /** The stream this pane shows. A ref and not state: an answer must be judged by what is true as it arrives. */
  const stream = useRef<Stream>(undefined);

  /** This stream is done with; the pane is idle, unless it has moved on to another. */
  const finish = (mine: Stream) => {
    mine.over = true;
    if (stream.current === mine) setPhase('idle');
  };

  useShenoraEvent<Frame>('STREAM', 'FRAME', (f, { scope }) => {
    if (stream.current?.name === scope && !stream.current?.over) setFrame(f);
  });
  useShenoraEvent<Ended>('STREAM', 'ENDED', (e, { scope }) => {
    const mine = stream.current;
    if (!mine || mine.name !== scope) return;   // the stream before this one, or the page before this one's
    setEnded(e);
    finish(mine);
  });

  // Coordinates cross as FRACTIONS of the displayed image, which is what makes the protocol
  // independent of how big this pane happens to be — the host maps them to CSS px using the
  // viewport it emulates.
  const send = useCallback((input: unknown) => {
    const mine = stream.current;
    if (!mine || mine.over) return;
    getBridge()
      .invoke('STREAM', 'INPUT', { scope: mine.name, payload: { input: JSON.stringify(input) } })
      // Refused because the stream stopped first is no error: the pointer crosses the pane on its way to `stop`.
      .catch((e: unknown) => { if (!mine.over) setError(String(e)); });
  }, []);

  const fractions = (event: React.PointerEvent | React.WheelEvent) => {
    const rect = imgRef.current?.getBoundingClientRect();
    if (!rect || rect.width === 0 || rect.height === 0) return null;
    return { fx: (event.clientX - rect.left) / rect.width, fy: (event.clientY - rect.top) / rect.height };
  };

  const start = async () => {
    if (stream.current && !stream.current.over) return;
    const mine: Stream = { name: crypto.randomUUID(), starting: new AbortController(), over: false };
    stream.current = mine;
    setPhase('starting');
    setError(undefined);
    setEnded(undefined);
    setFrame(undefined); // the last stream's picture is not this one's
    try {
      // This app's OWN origin — loopback while the dev server serves, the virtual host once
      // packaged. The host's NavigationGuard refuses anything else, which is the SSRF seam
      // demonstrated rather than described; the host also hands the session its bundle, so the
      // packaged origin actually renders (E1).
      //
      // No time limit: one that ran out would leave a stream running that this pane says it does not have.
      await getBridge().invoke('STREAM', 'START', {
        scope: mine.name, payload: { url }, timeoutMs: Infinity, signal: mine.starting.signal,
      });
      if (mine.over) return; // its end overtook this answer
      setPhase('running');
      // Mirror this pane's box 1:1 into the page. Sent once here; a real viewer would also send it
      // from a ResizeObserver.
      const rect = imgRef.current?.getBoundingClientRect();
      send({ type: 'viewport', width: Math.round(rect?.width || 640), height: Math.round(rect?.height || 420),
             dpr: window.devicePixelRatio });
    } catch (e: unknown) {
      const current = stream.current === mine;
      finish(mine);
      if (current && !(e instanceof ShenoraError && e.code === IpcErrorCodes.operationCancelled)) setError(String(e));
    }
  };

  // Both halves, because the page cannot know which one finds it: the abort answers a START still under way at once
  // and cancels it, and the STOP ends a stream whose START was answered while the click was on its way.
  const stop = async () => {
    const mine = stream.current;
    if (!mine || mine.over) return;
    mine.starting.abort();
    try {
      await getBridge().invoke('STREAM', 'STOP', { scope: mine.name });
      finish(mine);
    } catch (e: unknown) {
      // It may still be streaming, so `stop` stays there to press again.
      if (stream.current === mine) setError(String(e));
    }
  };

  // Stop the host-side session when this component goes away. A page RELOAD does not run this (effect cleanups do not
  // run then), so the host ends the stream itself when a new document loads: only it sees a reload.
  useEffect(() => () => {
    const mine = stream.current;
    if (!mine || mine.over) return;
    mine.over = true;
    mine.starting.abort();
    getBridge().invoke('STREAM', 'STOP', { scope: mine.name }).catch(() => {});
  }, []);

  return (
    // An EXPLICIT width, not just max-width. Found by running it: this sits in a centered,
    // shrink-to-fit column, and before the first frame the <img> has no src — so the box collapsed,
    // start() measured ~0, and the viewport it sent was clamped up to the kit's 320x240 MINIMUM. The
    // stream then rendered at 320x240 no matter how big the pane was.
    <div style={{ width: '32rem', maxWidth: '100%', margin: '1rem auto 0' }}>
      <div style={{ display: 'flex', gap: '0.75rem', justifyContent: 'center', marginBottom: '0.75rem' }}>
        <button type="button" onClick={start} disabled={!hosted || phase !== 'idle'} data-testid="stream-start">
          start stream
        </button>
        <button type="button" onClick={stop} disabled={!hosted || phase === 'idle'} data-testid="stream-stop">
          stop
        </button>
      </div>

      <img
        ref={imgRef}
        data-testid="stream-frame"
        alt="streamed page"
        src={frame ? `data:image/${frame.format};base64,${frame.bytes}` : undefined}
        style={{
          display: 'block', // an inline <img> with no src does not honour the height below
          width: '100%', height: '14rem', objectFit: 'contain',
          border: '1px dashed #555', borderRadius: 8, background: '#161616',
          // The pane must not fight the page it is mirroring for gestures.
          touchAction: 'none', cursor: running ? 'crosshair' : 'default',
        }}
        onPointerDown={(e) => {
          const p = fractions(e);
          if (!running || !p) return;
          held.current = true;
          e.currentTarget.setPointerCapture(e.pointerId);
          send({ type: 'mouse', event: 'pressed', ...p });
        }}
        onPointerMove={(e) => {
          const p = fractions(e);
          // Moves are only interesting while the stream is live; a held button carries through so
          // the host can emit buttons:1 and drags actually work.
          if (running && p) send({ type: 'mouse', event: 'moved', ...p });
        }}
        onPointerUp={(e) => {
          const p = fractions(e);
          if (!running || !p) return;
          held.current = false;
          send({ type: 'mouse', event: 'released', ...p });
        }}
        onWheel={(e) => {
          const p = fractions(e);
          if (running && p) send({ type: 'wheel', ...p, dy: e.deltaY });
        }}
      />

      <p style={{ margin: '0.4rem 0 0', fontSize: '0.85rem', color: '#9a9a9a' }}>
        {error
          ? <span style={{ color: '#d1907f' }}>stream error: {error}</span>
          : ended
            // The lifecycle hook earning its keep: the frame channel completing says "no more
            // frames", the reason says whether that was a stop or a crash.
            ? <>ended: <b>{ended.reason}</b>{ended.detail ? ` (${ended.detail})` : ''}</>
            : frame && phase !== 'idle'   // a stop is answered before the end arrives, and the picture stays until then
              ? <>streaming {frame.width}&times;{frame.height} &mdash; click and scroll it</>
              : { idle: 'not streaming', starting: 'starting a browser…', running: 'waiting for the first frame…' }[phase]}
      </p>
    </div>
  );
}
