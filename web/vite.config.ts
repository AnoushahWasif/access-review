import { configDefaults } from 'vitest/config';
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';

// The API serves the built files from its own origin (decision 13), so cookies need no CORS.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  build: {
    outDir: '../src/AccessReview.Web/wwwroot',
    emptyOutDir: true,
    // Inlined assets become data: URLs, which the CSP (default-src 'self') would block.
    assetsInlineLimit: 0,
  },
  server: {
    proxy: {
      '/api': { target: process.env.API_URL ?? 'http://localhost:5080', changeOrigin: false },
    },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
    restoreMocks: true,
    // e2e/ is Playwright's, run against the Compose stack.
    exclude: [...configDefaults.exclude, 'e2e/**'],
  },
});
