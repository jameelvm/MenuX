// Guest app import guard (ADR-05, D7-2, D7-3): `projects/public` is its own lightweight build. It may import only its own
// files and the packages listed here, and it has no address of the API or the sign-in.
// Usage: node scripts/check-guest-imports.mjs   (exit code 1 lists every offending import)
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { basename, dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Adding a package here adds bytes to every guest's first visit (150 KB budget, doc 04 §6.2.1). */
const packages = ['@angular/core', '@angular/platform-browser'];

/** The page's fonts, listed in angular.json: files that a browser loads only for the letters it shows. */
const fonts = ['@fontsource-variable/readex-pro/', '@fontsource/noto-serif/'];

/** Fonts of the approved designs (`src/designs`): loaded only with the design's own stylesheet. */
const designFonts = [
  '@fontsource-variable/readex-pro/files/',
  '@fontsource-variable/markazi-text/files/',
  '@fontsource/cormorant-garamond/files/',
  '@fontsource/crimson-pro/files/',
  '@fontsource/dm-sans/files/',
  '@fontsource/el-messiri/files/',
  '@fontsource/lora/files/',
  '@fontsource/noto-serif/files/',
  '@fontsource/playfair-display/files/',
  '@fontsource/tajawal/files/',
];

/** The one place that builds a font's address; the names in the combinations beside it are checked instead. */
const fontMixin = join('designs', 'type', '_type.scss');

/** The admin app's preview is a build of its own; guests must never download its code (MB-8). */
const previewOnly = ['preview.ts', 'preview-files.ts'];

/** Problems in one source file; `file` and `root` are absolute paths. */
export function problemsIn(file, source, root) {
  const problems = [];
  const code = source.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '');
  const imports = [
    ...code.matchAll(/\b(?:from|import|require)\s*\(?\s*['"`]([^'"`]+)['"`]/g),
    ...code.matchAll(/@(?:use|forward|import)\s+(?:url\()?['"]([^'"]+)['"]/g),
    ...code.matchAll(/\b(?:templateUrl|styleUrl)\s*:\s*['"`]([^'"`]+)['"`]/g),
  ].map((match) => match[1]);
  for (const name of new Set(imports)) {
    if (name.startsWith('.')) {
      if (
        previewOnly.includes(`${basename(name)}.ts`) &&
        !previewOnly.includes(basename(file)) &&
        !file.endsWith('.spec.ts')
      ) {
        problems.push(`'${name}' is only for the preview build`);
      }
      if (!resolve(dirname(file), name).startsWith(root + sep)) {
        problems.push(`'${name}' is outside the guest app`);
      }
    } else if (
      name.startsWith('sass:') ||
      (name === 'type' && file.includes(`${sep}designs${sep}`))
    ) {
      continue; // Sass itself, and the font combinations' own helper
    } else if (!packages.includes(name)) {
      problems.push(`'${name}' isn't an allowed package`);
    }
  }
  const styles = /\.s?css$/.test(file) ? code : ''; // scripts: an import like any other, above
  for (const [, name] of styles.matchAll(/(?<!url\()['"](@fontsource[^'"]*)['"]/g)) {
    if (
      !designFonts.some((font) => name.startsWith(font)) ||
      !file.includes(`${sep}designs${sep}`)
    ) {
      problems.push(`'${name}' isn't an approved design font`);
    }
  }
  for (const [, address] of code.matchAll(/url\(\s*['"]?([^'")]+)/g)) {
    if (address === '#{$file}' && file.endsWith(fontMixin)) {
      continue;
    }
    const allowed = address.startsWith('./')
      ? resolve(dirname(file), address).startsWith(root + sep)
      : designFonts.some((font) => address.startsWith(font)) &&
        file.includes(`${sep}designs${sep}`);
    if (!allowed) {
      problems.push(`url(${address}) isn't an own file or an approved design font`);
    }
  }
  for (const [address] of code.matchAll(/['"`/]\/?(?:api|bff|signin-oidc)\/[^'"`\s]*/g)) {
    problems.push(
      `${address} is an API or sign-in address; the guest app reads only published files`,
    );
  }
  return problems;
}

function* files(dir) {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) {
      yield* files(path);
    } else if (/\.(ts|html|scss|css)$/.test(name) && !name.endsWith('.spec.ts')) {
      yield path;
    }
  }
}

function main() {
  const root = resolve('projects/public');
  const problems = [];
  for (const file of files(root)) {
    for (const problem of problemsIn(file, readFileSync(file, 'utf8'), root)) {
      problems.push(`${relative('.', file)}: ${problem}`);
    }
  }

  // The build settings can add code too: styles, scripts, assets and polyfills.
  const { options } = JSON.parse(readFileSync('angular.json', 'utf8')).projects.public.architect
    .build;
  for (const entry of ['styles', 'scripts', 'assets', 'polyfills'].flatMap(
    (k) => options[k] ?? [],
  )) {
    const path = typeof entry === 'string' ? entry : entry.input;
    if (!path.startsWith('projects/public/') && !fonts.some((font) => path.startsWith(font))) {
      problems.push(`angular.json: '${path}' is outside the guest app`);
    }
  }

  if (problems.length > 0) {
    console.error(
      `The guest app must stay separate and light (D7-2, D7-3):\n${problems.join('\n')}`,
    );
    process.exit(1);
  }
  console.log('Guest import check: only its own files and allowed packages.');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main();
}
