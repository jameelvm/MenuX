// Released font combinations never change (doc 13 §1l; as MB-7): published menus and their old versions use them.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync } from 'node:fs';
import test from 'node:test';
import * as sass from 'sass';

const folder = 'projects/public/src/designs/type';

/** The compiled stylesheet of every combination guests load. Never edit a line: add `{key}-{version + 1}`. */
const released = {
  'cafe-sign-1': 'f6dcb7bf05a10f7c18c3bae28cf89e29',
  'calligrapher-1': '7a8f7e7e8c1173334e3b36b653af18ac',
  'elegant-heritage-1': 'e6da05e68844504239724e44dead78c5',
  'fresh-market-1': 'ad6638e360c955a75f36cd5e52686696',
  'gallery-1': 'ba19f6e4fa868f3da463cd23c7daf03c',
  'luxury-editorial-1': '69b49b928af0bf9b20ca6496f7d19e68',
  'printing-press-1': '69ffd732fcbd76efe4e0c14ba6ac4c58',
  'trattoria-1': '2b537475f81e03465473d2f390fdbcac',
};

test('released font combinations are never changed or removed', () => {
  const now = {};
  for (const file of readdirSync(folder).sort()) {
    const source = readFileSync(`${folder}/${file}`, 'utf8');
    // The samples of the designs' own fonts are only for the admin app.
    if (!file.startsWith('_') && source.includes('Released:')) {
      const { css } = sass.compile(`${folder}/${file}`, { style: 'compressed' });
      now[file.replace('.scss', '')] = createHash('sha256').update(css).digest('hex').slice(0, 32);
    }
  }
  assert.deepEqual(now, released);
});
