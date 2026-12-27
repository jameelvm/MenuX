import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';

/** Keys built at run time; a missing one would show as a raw key on screen. */
const dynamicKeys = [
  ...['pending', 'active', 'suspended', 'pending_deletion', 'deleting', 'deleted'].map(
    (s) => `business.status.${s}`,
  ),
  ...['forbidden', 'erasing', 'gone', 'failed', 'load'].map((p) => `export.problem.${p}`),
  ...['forbidden', 'gone', 'failed'].map((p) => `delete.problem.${p}`),
];

describe('business data dictionary keys', () => {
  for (const [name, dictionary] of [
    ['en', en],
    ['ar', ar],
  ] as const) {
    it(`${name} has every run-time key`, () => {
      expect(dynamicKeys.filter((k) => !(k in dictionary))).toEqual([]);
    });
  }
});
