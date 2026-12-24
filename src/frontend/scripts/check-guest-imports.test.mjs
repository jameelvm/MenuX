import assert from 'node:assert/strict';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { problemsIn } from './check-guest-imports.mjs';

const root = resolve('projects/public');
const check = (source) => problemsIn(join(root, 'src/app/app.ts'), source, root).length;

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
