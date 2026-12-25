import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import {
  ColorScheme, configureBridge, eventBus, getBridge, useShenoraEvent, useShenoraQuery, WindowCommands,
} from '@shenora/react';
import { codeOf, importNote, notes, type Note } from './notes';

const dark = window.matchMedia('(prefers-color-scheme: dark)');
const theme = (): string => (dark.matches ? 'dark' : 'light');

/** Wait for something that comes on its own, 5 s at most. */
async function until(what: () => boolean | Promise<boolean>): Promise<void> {
  for (const end = Date.now() + 5000; !(await what()) && Date.now() < end;) await new Promise((r) => setTimeout(r, 50));
}

/** What a person would do with the app, once. Each fact is compared by the driver (upgrade.mjs has what it expects). */
async function useTheApp(facts: Record<string, unknown>): Promise<void> {
  const heard: string[] = [];
  eventBus.subscribe<Note>('NOTES', 'ADDED', (event) => { heard.push(event.payload!.title); });

  facts.shell = (await getBridge().notifyReady())?.name;
  // Kept by the browser, in the app's data: an update or a restart that lost it would count from 1 again.
  facts.launches = Number(localStorage.getItem('launches') ?? 0) + 1;
  localStorage.setItem('launches', String(facts.launches));
  facts.added = await notes.add('bread');
  if ((await notes.how()).quick) return;
  await until(() => heard.length > 0);
  facts.heard = [...heard];
  facts.refused = await notes.add('').then(() => 'taken', codeOf);

  const before = theme();
  await new ColorScheme().set('dark');
  await until(() => dark.matches);
  facts.theme = `${before}, then ${theme()}`;

  facts.signIn = (await notes.signIn()).result;

  // The bridge is replaced while a request is on its way.
  const replaced = getBridge();
  const importing = importNote('milk').catch((error: unknown) => `failed with ${codeOf(error)}`);
  configureBridge({ defaultTimeoutMs: 10_000 });
  facts.neverSent = await replaced.invoke('NOTES', 'GET_ALL').then(() => 'answered', codeOf);
  facts.inFlight = await importing;
  // Longer than an import takes, so one sent twice has landed twice.
  await new Promise((r) => setTimeout(r, 1000));
  facts.notes = (await notes.getAll()).map((note) => note.title);
}

let used = false;

function App() {
  const { data, refetch } = useShenoraQuery<Note[]>('NOTES', 'GET_ALL');
  const [status, setStatus] = useState('working');
  useShenoraEvent<Note>('NOTES', 'ADDED', () => { void refetch(); });
  useEffect(() => {
    if (used) return;
    used = true;
    const facts: Record<string, unknown> = {};
    useTheApp(facts)
      .catch((error: unknown) => { facts.failed = `${codeOf(error)} ${JSON.stringify(error)}`; })
      .then(async () => {
        setStatus('done');
        // What a component shows, read from the document: the hook answers through the package's own React.
        await until(() => document.querySelectorAll('li').length > 0);
        await notes.report({ ...facts, shown: document.querySelector('li')?.textContent });
        if ((await notes.next()).next !== 'staying') await new WindowCommands().close();
      })
      .catch(console.error);
  }, []);
  return (
    <main>
      <h1>Notes: {status}</h1>
      <ul>{data?.map((note) => <li key={note.id}>{note.title}</li>)}</ul>
    </main>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
