import type { CSSProperties, ReactNode } from 'react';

/**
 * One line of controls and what they say. The gap is the layout's: controls spaced by the text between them sit 4 px
 * apart, and a line that wraps has its rows touching.
 */
export function Row({ children, centered, testId }: { children: ReactNode; centered?: boolean; testId?: string }) {
  const style: CSSProperties = {
    display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: centered ? 'center' : 'flex-start',
    gap: '0.5rem 0.75rem', margin: '0.75rem 0',
  };
  return <div style={style} data-testid={testId}>{children}</div>;
}
