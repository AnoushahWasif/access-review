import { defineConfig, devices } from '@playwright/test';

/**
 * End-to-end tests against the Compose stack (TESTING.md). Start it first:
 *   scripts/dev-cert.sh && docker compose up -d --build
 * then, from web/, with NODE_EXTRA_CA_CERTS=../.certs/localhost.crt:
 *   npx playwright test
 * Global setup seeds the empty install through the API; it needs a fresh stack each run.
 */
export default defineConfig({
  testDir: './e2e',
  globalSetup: './e2e/global-setup.ts',
  // The tests share one seeded install and change it (decisions), so they run in order.
  workers: 1,
  fullyParallel: false,
  retries: 0,
  forbidOnly: !!process.env.CI,
  timeout: 60_000,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: process.env.E2E_BASE_URL ?? 'https://localhost:8443',
    // The stack's certificate is self-signed for localhost; the browser can't be given a CA here.
    ignoreHTTPSErrors: true,
    trace: 'retain-on-failure',
  },
  projects: [
    { name: 'sign-in', testMatch: /auth\.setup\.ts/ },
    { name: 'chromium', use: { ...devices['Desktop Chrome'] }, dependencies: ['sign-in'] },
  ],
});
