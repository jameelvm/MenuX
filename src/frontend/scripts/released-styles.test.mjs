// Released designs and font combinations never change (doc 13 §1l, MB-7): published menus and their old versions use them.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync } from 'node:fs';
import test from 'node:test';
import * as sass from 'sass';

const designs = 'projects/public/src/designs';
const folder = `${designs}/type`;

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

/**
 * The compiled stylesheet of every design, with the drawings it uses. A new look is `{key}-{version + 1}` and a new line.
 * Change a line only to correct a mistake, which also changes the menus published with it.
 */
const releasedDesigns = {
  'classic-heritage-1': '8f753fc7b79d27cd1144e9e41be6e4d6',
  'contemporary-arabic-1': '714da9616725dcb8b23ebbb9dbb42708',
  'dark-elegance-1': 'd0acb1579c5b60644745ebe11ae738dd',
  'garden-fresh-1': 'c623c00376d7c692f3e1ed28767d017b',
  'modern-bistro-1': '31bd429f2115b91c6a0078461d254ee1',
  'modern-minimal-1': 'fca3012f95f9ba668ce38d8d094b9f68',
  'rustic-bistro-1': 'ee3f9ed4202981a6e4d996769af660a6',
  'rustic-vintage-1': '5de03b9efabe6ed739e988dd71c4acb4',
};

const compile = (file) => sass.compile(file, { style: 'compressed' }).css;
const fingerprint = (...parts) =>
  createHash('sha256').update(parts.join('\n')).digest('hex').slice(0, 32);

test('released designs, with their drawings, are never changed or removed', () => {
  const now = {};
  for (const file of readdirSync(designs).filter((f) => f.endsWith('.scss'))) {
    const css = compile(`${designs}/${file}`);
    const drawings = [...new Set([...css.matchAll(/\.\/([a-z-]+\.svg)/g)].map((m) => m[1]))].sort();
    now[file.replace('.scss', '')] = fingerprint(
      css,
      ...drawings.map((d) => readFileSync(`${designs}/${d}`, 'utf8').replaceAll('\r\n', '\n')),
    );
  }
  assert.deepEqual(now, releasedDesigns);
});

test('released font combinations are never changed or removed', () => {
  const now = {};
  for (const file of readdirSync(folder).sort()) {
    const source = readFileSync(`${folder}/${file}`, 'utf8');
    // The samples of the designs' own fonts are only for the admin app.
    if (!file.startsWith('_') && source.includes('Released:')) {
      now[file.replace('.scss', '')] = fingerprint(compile(`${folder}/${file}`));
    }
  }
  assert.deepEqual(now, released);
});
