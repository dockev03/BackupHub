import { defineConfig } from '@playwright/test'

// End-to-end tests run against the real server (built front served by it, PostgreSQL in a container).
// See e2e/global-setup.ts. Ports are fixed so baseURL is known here; override them with E2E_HTTPS_PORT.
const httpsPort = process.env.E2E_HTTPS_PORT ?? '18443'

export default defineConfig({
  testDir: './e2e',
  testMatch: '**/*.spec.ts',
  globalSetup: './e2e/global-setup.ts',
  // One server, one database, scenarios that build on each other: no parallelism.
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 60_000,
  expect: { timeout: 10_000 },
  reporter: [['list']],
  outputDir: 'test-results',
  use: {
    baseURL: `https://127.0.0.1:${httpsPort}`,
    // The server's certificate is self-signed (ADR-0012).
    ignoreHTTPSErrors: true,
    locale: 'fr-FR',
    trace: 'off',
    screenshot: 'only-on-failure',
    launchOptions: {
      // For a machine whose Chromium is not the one Playwright installs (for example a preinstalled build).
      ...(process.env.E2E_CHROMIUM_PATH ? { executablePath: process.env.E2E_CHROMIUM_PATH } : {}),
    },
  },
})
