import { BaseModuleService, IpcErrorCodes, ShenoraError } from '@shenora/react';

export interface Note { id: number; title: string }

interface NoteRequests {
  GET_ALL: void;
  ADD: { title: string };
  IMPORT: { title: string };
  SIGN_IN: void;
  HOW: void;
  REPORT: Record<string, unknown>;
  NEXT: void;
}

class NoteService extends BaseModuleService<NoteRequests> {
  constructor() { super('NOTES'); }
  getAll(): Promise<Note[]> { return this.send('GET_ALL'); }
  add(title: string): Promise<Note> { return this.send('ADD', { payload: { title } }); }
  import(title: string): Promise<Note> { return this.send('IMPORT', { payload: { title } }); }
  signIn(): Promise<{ result: string }> { return this.send('SIGN_IN'); }
  how(): Promise<{ quick: boolean }> { return this.send('HOW'); }
  report(facts: Record<string, unknown>): Promise<void> { return this.send('REPORT', { payload: facts }); }
  /** Staging a release takes as long as its files do. */
  next(): Promise<{ next: string }> { return this.send('NEXT', { timeoutMs: 60_000 }); }
}

export const notes = new NoteService();

export const codeOf = (error: unknown): string => (error instanceof ShenoraError ? error.code : String(error));

/** Import a note, whatever happens to the bridge meanwhile. Says how it went. */
export async function importNote(title: string): Promise<string> {
  try {
    await notes.import(title);
    return 'answered';
  } catch (error) {
    if (codeOf(error) === IpcErrorCodes.noTransport) {
      await notes.import(title);
      return `sent again after ${codeOf(error)}`;
    }
    throw error;
  }
}
