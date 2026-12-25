import { defineConfig } from 'vite';

// The host embeds what this builds (Notes.csproj).
export default defineConfig({
  esbuild: { jsx: 'automatic' },
  build: { outDir: '../wwwroot', emptyOutDir: true },
});
