import { defineConfig, devices } from '@playwright/test';

/**
 * Browser checks of the guest app (slice 7e, doc 04 §6.2.2) against its production build and example files.
 * CI uses Playwright's own browsers. Locally Chrome and Edge are the installed ones; Safari's engine and Firefox need
 * `npx playwright install webkit firefox` once. The nightly run also uses the installed Chrome and Edge.
 */
const installed = (channel) =>
  process.env.CI && !process.env.MENUX_INSTALLED_BROWSERS ? {} : { channel };

export default defineConfig({
  testDir: 'e2e',
  outputDir: 'dist/e2e',
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  workers: process.env.CI ? 2 : 4,
  // In CI also a page with traces and screenshots, and the results for the last job (.github/scripts/ci-result.mjs).
  reporter: process.env.CI
    ? [
        ['list'],
        ['html', { open: 'never', outputFolder: 'dist/e2e-page' }],
        ['json', { outputFile: process.env.MENUX_RESULTS ?? 'dist/e2e-results.json' }],
      ]
    : 'list',
  use: {
    baseURL: 'http://127.0.0.1:4311',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    { name: 'chrome-phone', use: { ...devices['Pixel 7'], ...installed('chrome') } },
    { name: 'safari-phone', use: { ...devices['iPhone 15'] } },
    { name: 'safari-computer', use: { ...devices['Desktop Safari'] } },
    { name: 'edge-computer', use: { ...devices['Desktop Chrome'], ...installed('msedge') } },
    { name: 'firefox-computer', use: { ...devices['Desktop Firefox'] } },
  ],
  webServer: {
    command: 'node e2e/server.mjs',
    url: 'http://127.0.0.1:4311/index.html',
    reuseExistingServer: false,
  },
});
