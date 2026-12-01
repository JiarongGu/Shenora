import { useEffect, useRef, useState } from 'react';
import type { ShenoraBridge } from './bridge.js';
import type { ShenoraEventBus } from './eventBus.js';
import { useShenoraEvent } from './hooks.js';
import { debounce } from './internal.js';
import { BaseModuleService } from './moduleService.js';

/** The top resize edges — the only ones that exist: the frameless technique keeps the native
 * side/bottom resize borders, so only the top (covered by the WebView) needs page-side help. */
export type WindowResizeEdge = 'top' | 'topLeft' | 'topRight';

/** Which system caption button a page-drawn region stands in for (mirrors the host's enum). */
export type CaptionButtonKind = 'minimize' | 'maximize' | 'close';

/**
 * Where the page drew one caption button, in CSS px relative to the page — i.e. straight out of
 * `getBoundingClientRect()`. The host converts to physical px at the window's DPI.
 */
export interface CaptionButtonRect {
  kind: CaptionButtonKind;
  x: number;
  y: number;
  width: number;
  height: number;
}

/**
 * What the OS is doing to the page's caption buttons: the one the pointer is over, and the one being pressed.
 * Absent means none.
 */
export interface CaptionButtonState {
  hot?: CaptionButtonKind;
  pressed?: CaptionButtonKind;
}

/**
 * The colours of the caption buttons the window paints (`NativeCaptionButtons`), each a CSS hex colour: `#rgb`,
 * `#rgba`, `#rrggbb` or `#rrggbbaa`. Mirrors the host's `CaptionButtonColors`.
 */
export interface CaptionButtonColors {
  /** The title bar's own colour. The WebView2 shell paints it behind its buttons; the Chromium shell's idle buttons
   * show the page through them, so it is unused there. */
  surface: string;
  /** A hovered minimize or maximize button's background. */
  hover: string;
  /** A pressed minimize or maximize button's background. */
  pressed: string;
  /** The glyphs. */
  glyph: string;
  /** A hovered close button's background, red by the platform's convention. */
  closeHover: string;
  /** A pressed close button's background. */
  closePressed: string;
  /** The close glyph while close is hovered or pressed. Absent: `glyph`. */
  closeGlyphHot?: string;
  /** The idle glyphs while the window is inactive. Absent: `glyph` at about a third of its opacity. */
  inactiveGlyph?: string;
}

/**
 * The page's own colours for the window to wear with its theme ({@link WindowCommands.setTheme}), each a CSS hex colour;
 * their alpha is ignored. One left out keeps the colour the window has. Mirrors the host's `WindowThemeColors`.
 */
export interface WindowThemeColors {
  /** The page's background: the window's fill, which shows before the page draws and while it resizes. */
  background?: string;
  /** The window's 1 px edge (Windows 11). */
  border?: string;
}

/** The host's `SHENORA.WINDOW` event names, pinned against it by `WireMirrorTests`. */
export const WindowEventTypes = {
  /** A {@link CaptionButtonState}, sent to the window's own page. See {@link useCaptionButtonState}. */
  CaptionButtonState: 'CAPTION_BUTTON_STATE',
} as const;

// ⚠ A plain interface — NOT `extends Record<string, unknown>`, which widens `keyof TRequests & string`
// back to `string`, so a mistyped route compiles and every payload collapses to `unknown`.
interface WindowRequests {
  MINIMIZE: void;
  TOGGLE_MAXIMIZE: void;
  CLOSE: void;
  IS_MAXIMIZED: void;
  START_DRAG: void;
  START_RESIZE: { edge: WindowResizeEdge };
  SHOW_SYSTEM_MENU: void;
  SET_THEME: { dark: boolean; colors?: WindowThemeColors };
  SET_CAPTION_BUTTONS: { buttons: CaptionButtonRect[] };
  SET_CAPTION_BUTTON_COLORS: { colors?: CaptionButtonColors };
  CLOSE_SPLASH: void;
}

/**
 * Typed client for the host's `SHENORA.WINDOW` module (`WindowCommandModule` in Shenora.Windows) —
 * drive the frameless window's chrome from the page: chrome buttons call
 * `minimize`/`toggleMaximize`/`close`, the header's `onMouseDown` calls `startDrag` (the window
 * then drags natively — snap and multi-monitor included), and a thin strip at the very top
 * calls `startResize` on mousedown. `setTheme` resyncs the native chrome on a runtime
 * light↔dark switch (without it the frame keeps the old theme's border; measured host-side).
 */
export class WindowCommands extends BaseModuleService<WindowRequests> {
  constructor(bridge?: ShenoraBridge) {
    super('SHENORA.WINDOW', bridge);
  }

  minimize(): Promise<void> {
    return this.send('MINIMIZE');
  }

  toggleMaximize(): Promise<void> {
    return this.send('TOGGLE_MAXIMIZE');
  }

  close(): Promise<void> {
    return this.send('CLOSE');
  }

  /** Authoritative maximize state (the DOM sees a maximize only as a resize). */
  async isMaximized(): Promise<boolean> {
    const result: { maximized: boolean } = await this.send('IS_MAXIMIZED');
    return result.maximized;
  }

  /** Call from the header's `onMouseDown` — hands off to the OS move loop. */
  startDrag(): Promise<void> {
    return this.send('START_DRAG');
  }

  /** Call from the top strip's `onMouseDown` — hands off to the OS size loop. */
  startResize(edge: WindowResizeEdge = 'top'): Promise<void> {
    return this.send('START_RESIZE', { payload: { edge } });
  }

  /**
   * Open the window's system menu at the pointer, as a right click on a real caption does. Call from the header's
   * `onContextMenu`, and `preventDefault()` there so the browser's own menu does not open too. It resolves as the
   * menu opens, not when it closes. A Chromium page's `-webkit-app-region: drag` area opens the menu on a right click
   * without it.
   *
   * ⚠ Rejects with `NO_ROUTE` on the Chromium shell outside Windows.
   */
  showSystemMenu(): Promise<void> {
    return this.send('SHOW_SYSTEM_MENU');
  }

  /**
   * Resync the native chrome to the page's theme: light or dark, and the page's own `colors` for the window to wear.
   * Send it as the page starts and on every theme change. On the WebView2 shell an `OptimizedForm` wears the colours
   * itself and keeps the last it was sent, so the host holds no copy of the page's palette; then the host's
   * `WindowCommandOptions.ApplyTheme` runs, if it set one. The Chromium shell's painted caption buttons follow `dark`;
   * it does not read `colors`.
   *
   * ⚠ Rejects with `NO_ROUTE` on the WebView2 shell from a window that is not an `OptimizedForm`, unless the host set
   * `WindowCommandOptions.ApplyTheme` (the main window only); on the Chromium shell unless the window paints its own
   * caption buttons; and with `INVALID_PAYLOAD_VALUE` for a colour that is not CSS hex.
   */
  setTheme(dark: boolean, colors?: WindowThemeColors): Promise<void> {
    return this.send('SET_THEME', { payload: colors ? { dark, colors } : { dark } });
  }

  /**
   * Tell the host where the page drew its caption buttons, so the OS treats them as the real thing —
   * chiefly so Windows 11 offers **Snap Layouts** on the maximize button.
   *
   * ⚠ The host then takes over CLICKS in those rects and performs minimize/maximize/close itself, so
   * your `onClick` handlers stop firing there. CSS `:hover` stops firing too: render hot and pressed from
   * {@link useCaptionButtonState}.
   *
   * ⚠ The Chromium shell forgets the rects when a new document loads, so send them from the page on
   * every load as well as on every layout change.
   *
   * On either shell the window can paint the buttons itself instead (`NativeCaptionButtons` on
   * `OptimizedFormOptions` or `ChromiumWindowOptions`): then the page reserves the rects and draws nothing
   * there. The Chromium shell's painted buttons follow {@link WindowCommands.setTheme}.
   *
   * ⚠ Re-send on every layout change: the rectangles are a snapshot, and a stale one moves the
   * hit-test off the button the user can see. Pass an empty array to hand the pixels back to the page.
   *
   * ⚠ Rejects with `NO_ROUTE` on the Chromium shell outside Windows, and on the WebView2 shell unless the host set
   * `WindowCommandOptions.SetCaptionButtons` (from a secondary window: unless it is an `OptimizedForm`).
   */
  setCaptionButtons(buttons: CaptionButtonRect[]): Promise<void> {
    return this.send('SET_CAPTION_BUTTONS', { payload: { buttons } });
  }

  /**
   * Colour the caption buttons the window paints, to match the page's title bar; send them again when the page's
   * theme changes. `null` goes back to the default: on the Chromium shell the colours of {@link WindowCommands.setTheme},
   * on the WebView2 shell a fallback from the form's own colour (it replaces `OptimizedForm.CaptionButtonColors`).
   * The row's height is the page's: the rects sent to {@link WindowCommands.setCaptionButtons}.
   *
   * ⚠ Rejects with `NO_ROUTE` where the window does not paint its buttons, and with `INVALID_PAYLOAD_VALUE` for a
   * colour that is not CSS hex.
   */
  setCaptionButtonColors(colors: CaptionButtonColors | null): Promise<void> {
    return this.send('SET_CAPTION_BUTTON_COLORS', { payload: colors ? { colors } : {} });
  }

  /**
   * Tell the shell the page's own state is ready to be seen, so it lifts its splash. Call it once the first screen
   * has its data, from the main window's page.
   *
   * On the Chromium shell this releases a splash held with `ChromiumSplashOptions.HoldUntilClosed` (one not held lifts
   * at the ready handshake by itself), which still waits for the app's own `OnShown` boot work; with no splash it does
   * nothing. On the WebView2 shell it calls `WindowCommandOptions.CloseSplash`, the app's own splash.
   *
   * ⚠ Rejects with `NO_ROUTE` on the WebView2 shell unless the host set `WindowCommandOptions.CloseSplash`, and always
   * from a secondary window there.
   */
  closeSplash(): Promise<void> {
    return this.send('CLOSE_SPLASH');
  }
}

/**
 * Which caption button to render hot or pressed, for buttons registered with
 * {@link WindowCommands.setCaptionButtons}, where CSS `:hover` no longer fires. The Chromium shell sends it to
 * the window's own page as the pointer moves. The WebView2 shell sends nothing by itself: with
 * `NativeCaptionButtons` it paints the caption buttons itself, and an app drawing its own there can emit this
 * event from `OptimizedForm.CaptionButtonStateChanged`.
 */
export function useCaptionButtonState(options: { bus?: ShenoraEventBus } = {}): CaptionButtonState {
  const [state, setState] = useState<CaptionButtonState>({});
  useShenoraEvent<CaptionButtonState | undefined>(
    'SHENORA.WINDOW',
    WindowEventTypes.CaptionButtonState,
    (payload) => setState(payload ?? {}),
    { bus: options.bus },
  );
  return state;
}

/**
 * The authoritative maximize state, re-queried when a resize SETTLES — a maximize/restore always
 * resizes the window, and the DOM has no other signal for a maximize. Failures
 * (plain browser, no host) leave it false.
 *
 * ⚠ Read once immediately, then only on the TRAILING edge of a 100 ms debounce, so there are no
 * intermediate values during a drag to build on. Maximize/restore is a single step; only the end
 * state exists.
 */
export function useWindowMaximized(commands?: WindowCommands): boolean {
  const [maximized, setMaximized] = useState(false);
  const defaultCommands = useRef<WindowCommands | undefined>(undefined);

  useEffect(() => {
    const target = commands ?? (defaultCommands.current ??= new WindowCommands());
    let stale = false;
    const query = () => {
      target.isMaximized().then(
        (value) => {
          if (!stale) setMaximized(value);
        },
        () => {},
      );
    };

    // `resize` fires continuously while a window is dragged, and each event undebounced is a full IPC
    // round-trip arming its own 30-second timeout timer. 100 ms matches the drop-zone bounds sync.
    const refresh = debounce(query, 100);
    query(); // the initial read is immediate — nothing to coalesce yet
    window.addEventListener('resize', refresh);
    return () => {
      stale = true;
      refresh.cancel(); // a pending timer must not fire against an unmounted component
      window.removeEventListener('resize', refresh);
    };
  }, [commands]);

  return maximized;
}
