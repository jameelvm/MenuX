import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';

/**
 * Codes the catalog API sends (market packs, media processing) are shown through dictionary keys built at
 * run time, so a missing key would only show up as a raw key on screen. Keep these lists in step with
 * MarketPacks (backend) and RejectReasons (Media).
 */
const dynamicKeys = [
  ...[
    'milk',
    'egg',
    'fish',
    'crustacean_shellfish',
    'tree_nuts',
    'peanut',
    'wheat',
    'soy',
    'sesame',
    'gluten_cereals',
    'sulphites',
  ].map((c) => `allergen.${c}`),
  ...['vegetarian', 'vegan', 'gluten_free'].map((c) => `dietary.${c}`),
  ...['halal', 'not_halal'].map((c) => `halal.${c}`),
  ...['fda-9', 'gso-codex-draft'].map((c) => `scheme.${c}`),
  ...['active', 'archived'].map((c) => `catalog.status.${c}`),
  ...[
    'too_large',
    'unsupported_type',
    'type_mismatch',
    'undecodable',
    'too_many_pixels',
    'processing_failed',
    'other',
  ].map((c) => `photo.reason.${c}`),
  ...['type', 'size', 'quota', 'upload', 'confirm', 'invalid', 'slow'].map(
    (c) => `photo.error.${c}`,
  ),
];

describe('catalog texts', () => {
  it('exist for every code the screens translate at run time', () => {
    for (const key of dynamicKeys) {
      expect((en as Record<string, string>)[key], key).toBeTruthy();
      expect((ar as Record<string, string>)[key], key).toBeTruthy();
    }
  });
});
