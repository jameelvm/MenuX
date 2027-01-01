// Speed of the guest app's first visit (NFR-PERF-01, doc 04 §6.2.1): Lighthouse's mobile profile, a slow 4G connection
// (150 ms, 1.6 Mbit/s) and a processor four times slower, simulated. 75th percentile over repeated visits.
//   npx ng build public && node scripts/check-guest-speed.mjs
// Without names: the standard look. With names of example addresses (`e2e/site.mjs`), those pages, such as a design:
//   node scripts/check-guest-speed.mjs trattoria trattoria-ar
// With --designs: the standard look and every design, each in English and Arabic (the nightly run).
// A simulation on a fast computer: the real phone on a real 4G connection is a separate check in the AWS phase.
import { existsSync } from 'node:fs';
import { chromium } from '@playwright/test';
import { launch } from 'chrome-launcher';
import lighthouse from 'lighthouse';
import { PORT, start } from '../e2e/server.mjs';
import { DESIGNS, addresses } from '../e2e/site.mjs';

// GitHub's Linux machines don't allow Chrome's sandbox for a downloaded browser; only our own files are opened.
const FLAGS = ['--headless=new', ...(process.env.CI ? ['--no-sandbox'] : [])];
const VISITS = 5;
const LIMIT_MS = 1500;

const p75 = (values) => [...values].sort((a, b) => a - b)[Math.ceil(values.length * 0.75) - 1];
const server = await start();
// Playwright's own browser in CI, else the installed Chrome.
const chromePath = existsSync(chromium.executablePath()) ? chromium.executablePath() : undefined;
let failed = false;

/** The example page of each design; a new design without one stops the check instead of being left out. */
const PAGES = {
  standard: ['menu', 'arabic'],
  'classic-heritage': ['heritage', 'heritageArabic'],
  'garden-fresh': ['garden', 'gardenArabic'],
  'modern-minimal': ['minimal', 'minimalArabic'],
  'rustic-vintage': ['rustic', 'rusticArabic'],
  'contemporary-arabic': ['arch', 'archArabic'],
  'dark-elegance': ['dark', 'darkArabic'],
  'modern-bistro': ['bistro', 'bistroArabic'],
  'rustic-bistro': ['turns', 'turnsArabic'],
};
const names = process.argv
  .slice(2)
  .flatMap((name) =>
    name === '--designs' ? Object.keys(DESIGNS).flatMap((design) => PAGES[design] ?? design) : name,
  );

const named = names.map((name) => {
  if (!addresses[name]) {
    throw new Error(`No example address is called "${name}".`);
  }
  return [name, addresses[name]];
});
const pages = [
  ['English', addresses.menu],
  ['Arabic', addresses.arabic],
];

for (const [language, address] of named.length ? named : pages) {
  const paint = [];
  const largest = [];
  let version;
  for (let visit = 0; visit < VISITS; visit++) {
    const chrome = await launch({
      chromePath,
      chromeFlags: FLAGS,
      logLevel: 'silent',
    });
    try {
      const { lhr } = await lighthouse(`http://127.0.0.1:${PORT}${address}`, {
        port: chrome.port,
        onlyAudits: ['first-contentful-paint', 'largest-contentful-paint'],
        logLevel: 'error',
      });
      if (lhr.runtimeError) {
        throw new Error(lhr.runtimeError.message);
      }
      version = lhr.lighthouseVersion;
      paint.push(lhr.audits['first-contentful-paint'].numericValue);
      largest.push(lhr.audits['largest-contentful-paint'].numericValue);
    } finally {
      chrome.kill();
    }
  }
  const first = p75(paint);
  failed ||= !(first < LIMIT_MS);
  console.log(
    `${language}: first paint ${Math.round(first)} ms (limit ${LIMIT_MS}), largest part of the page ` +
      `${Math.round(p75(largest))} ms (no limit set). Lighthouse ${version}, ${VISITS} visits, 75th percentile.`,
  );
}
server.close();
process.exitCode = failed ? 1 : 0;
