import assert from 'node:assert/strict';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { problemsIn } from './check-guest-imports.mjs';

const root = resolve('projects/public');
const check = (source, file = 'src/app/app.ts') =>
  problemsIn(join(root, file), source, root).length;

test('own files and the allowed packages pass', () => {
  assert.equal(check(`import { a } from './a';\nimport { b } from '@angular/core';`), 0);
  assert.equal(check(`// from '@angular/forms'\n/* import x from 'admin' */`), 0);
});

test('admin code, other packages and API addresses are refused', () => {
  for (const source of [
    `import { Api } from '../../../admin/src/app/core/api';`,
    `import type { Api } from '../../../admin/src/app/core/api';`,
    `export * from '../../../admin/src/app/core/money';`,
    `import {\n  FormsModule,\n} from '@angular/forms';`,
    `import '@fontsource/noto-sans-arabic';`,
    `const m = await import('../../../admin/src/main');`,
    `@use '../../../admin/src/styles';`,
    `templateUrl: '../../../admin/src/app/app.html'`,
    `fetch('/api/menus')`,
    'fetch(`/bff/user`)',
  ]) {
    assert.equal(check(source), 1, source);
  }
});

test('only designs bring approved fonts, and guests never get the preview code', () => {
  const font = `src: url('@fontsource/crimson-pro/files/crimson-pro-latin-400-normal.woff2')`;
  const design = 'src/designs/classic-heritage-1.scss';
  assert.equal(check(font, design), 0);
  assert.equal(check(`background: url('./divider.svg')`, design), 0);
  assert.equal(check(font, 'src/styles.scss'), 1);
  assert.equal(check(`src: url('https://fonts.example/a.woff2')`, design), 1);
  assert.equal(check(`src: url('@fontsource/other/files/a.woff2')`, design), 1);

  const preview = `import { PreviewFiles } from './preview-files';`;
  assert.equal(check(preview), 1);
  assert.equal(check(`import { PreviewFiles } from './app/preview-files';`, 'src/preview.ts'), 0);
});
