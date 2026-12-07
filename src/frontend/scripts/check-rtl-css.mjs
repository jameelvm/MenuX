// Right-to-left guard (NFR-ACC-03): stylesheets and component templates of both apps may use only
// CSS logical properties. Physical left/right properties and values break the mirrored Arabic layout.
// Usage: node scripts/check-rtl-css.mjs   (exit code 1 lists every offending line)
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';

const roots = ['projects/admin/src', 'projects/public/src'];
const extensions = ['.scss', '.css', '.html', '.ts'];
const rules = [
  [/\b(margin|padding|border)-(left|right)\b/, 'use margin/padding/border-inline-start|end'],
  [/\b(left|right)\s*:/, 'use inset-inline-start|end'],
  [/\btext-align\s*:\s*(left|right)\b/, 'use text-align: start|end'],
  [/\bfloat\s*:\s*(left|right)\b/, 'use float: inline-start|inline-end'],
  [/\bclear\s*:\s*(left|right)\b/, 'use clear: inline-start|inline-end'],
  [/\bborder-(top|bottom)-(left|right)-radius\b/, 'use border-start-start-radius etc.'],
];

function* files(dir) {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) {
      yield* files(path);
    } else if (extensions.some((e) => name.endsWith(e)) && !name.endsWith('.spec.ts')) {
      yield path;
    }
  }
}

/** In .ts files only inline `styles`/`template` content matters; checking whole lines is close enough and stays strict. */
const problems = [];
for (const root of roots) {
  for (const file of files(root)) {
    readFileSync(file, 'utf8')
      .split(/\r?\n/)
      .forEach((line, index) => {
        for (const [pattern, hint] of rules) {
          if (pattern.test(line) && !line.includes('rtl-ok')) {
            problems.push(`${relative('.', file)}:${index + 1}: ${line.trim()}  (${hint})`);
          }
        }
      });
  }
}

if (problems.length > 0) {
  console.error(
    `Physical (left/right) CSS found; use logical properties for right-to-left support:\n${problems.join('\n')}`,
  );
  process.exit(1);
}

console.log('RTL check: only logical CSS properties used.');
