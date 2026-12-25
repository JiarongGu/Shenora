// How the app in this folder gets from the release it was written for to the working tree: the migration notes of
// CHANGELOG.md, applied. `node devtools/dev.mjs consumer` (devtools/scripts/consumer.mjs) reads this.
//
// Every bullet under a `### Breaking` newer than `from` needs a step here, or the driver fails: a break nobody has tried to
// migrate from is a note nobody has checked. `from` stays valid after a release, since the steps add up. To move it on, make
// the steps' edits in the app's own files, set `from` (and `ShenoraVersion` in both Notes.csproj and `@shenora/react` in the
// page's package.json), empty `steps`, and fold `facts.after` into `facts.both`.
//
// The app is written once for two shells: this folder is the WebView2 one, and chromium/ has the two files that differ.

/** The release the app's files are written for, as published. */
export const from = '0.25.0';

/**
 * - `entry`: words of the CHANGELOG bullet it is the migration for.
 * - `shell`: `webview2` or `chromium`, where only an app on that shell meets it.
 * - `breaks`: what the compiler says of the untouched app, where the change is one it sees. Anything else it says is a break
 *   the CHANGELOG does not have.
 * - `edits`: what the note tells the app to do. `find` is there exactly once.
 * - `sample`: the same in that release's own sample for the shell, which is compiled as a second and larger old app.
 */
export const steps = [
  {
    entry: '`WebViewHostOptions.ColorScheme` is now `ColorSchemeSetting`',
    shell: 'webview2',
    breaks: /CS0117: 'WebViewHostOptions' .*'ColorScheme'/,
    edits: [{ file: 'Program.cs', find: 'ColorScheme = sp.GetService', with: 'ColorSchemeSetting = sp.GetService' }],
    sample: [{
      file: 'samples/Shenora.Sample.Desktop/Program.cs',
      find: 'ColorScheme = sp.GetService',
      with: 'ColorSchemeSetting = sp.GetService',
    }],
  },
  {
    // No compiler sees it: the old page sends again on NO_TRANSPORT, and so did the work twice (`facts.before`).
    entry: 'rejects with `DISCONNECTED`, not `NO_TRANSPORT`',
    edits: [{
      file: 'page/src/notes.ts',
      find: '    throw error;\n',
      with: `    if (codeOf(error) === IpcErrorCodes.disconnected) {
      // It was sent, and may have run: look, rather than send it twice.
      for (const end = Date.now() + 5000; Date.now() < end; await new Promise((r) => setTimeout(r, 50))) {
        if ((await notes.getAll()).some((note) => note.title === title)) return \`found after \${codeOf(error)}\`;
      }
    }
    throw error;
`,
    }],
  },
  {
    // The call compiles as it is; taking the answer is what the change is for.
    entry: '`SessionController.NavigateAsync` returns a `Task<SessionPageState>`',
    edits: [
      { file: 'NotesModule.cs', find: 'await controller.NavigateAsync(', with: 'SessionPageState page = await controller.NavigateAsync(' },
      { file: 'NotesModule.cs', find: 'return "signed in";', with: 'return $"signed in, page {page}";' },
    ],
  },
  {
    // Nothing to do here: the driver builds the app's Linux launcher with the app's name in it, as the note says an adopter does.
    entry: "`Shenora.Launcher`'s stock Linux binary starts `app/MyApp`",
    shell: 'chromium',
  },
];

/** What the migrated app's log says of the note the page added without a title: a module that was given no logger, as this
 * one, writes to its dispatcher's. 0.25.0 said nothing. */
export const logged = 'NOTES/ADD: [NOTE_EMPTY]';

/** What the page reports of its own run (page/src/main.tsx), beside the `shell` the host names itself. */
export const facts = {
  both: {
    added: { id: 1, title: 'bread' },
    heard: ['bread'],
    refused: 'NOTE_EMPTY',
    theme: 'light, then dark',
    neverSent: 'NO_TRANSPORT',
    shown: 'bread',
  },
  before: {
    signIn: 'signed in',
    inFlight: 'sent again after NO_TRANSPORT',
    notes: ['bread', 'milk', 'milk'],
  },
  after: {
    signIn: 'signed in, page Loaded',
    inFlight: 'found after DISCONNECTED',
    notes: ['bread', 'milk'],
  },
};
