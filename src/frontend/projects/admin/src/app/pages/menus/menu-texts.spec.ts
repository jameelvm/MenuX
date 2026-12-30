import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { WEEKDAYS } from '../../core/menus';
import {
  DESIGN_FILTERS,
  DESIGN_PANES,
  DESIGN_SETTINGS,
  DESIGN_VIEWS,
  PREVIEW_SIZES,
} from './design-panel';
import { DESIGN_THUMBS } from './design-pictures';
import { MENU_TABS } from './menu-editor';
import { CHANGE_NOTICE_KEYS, NOTICE_KEYS } from './publish-panel';
import {
  JOB_STATES,
  PUBLISH_ERROR_CODES,
  PUBLISH_STATES,
  PUBLISH_STEPS,
  problemKey,
  stateKey,
  stepKey,
} from './publish-state';

/** The approved designs and their options, as in the backend's `MenuDesigns.cs`: each needs its texts here. */
const DESIGNS: Record<string, Record<string, string[]>> = {
  'classic-heritage': {
    palette: ['burgundy', 'olive'],
    ornament: ['olive', 'none'],
    price: ['plain', 'dotted'],
  },
  'garden-fresh': {
    palette: ['garden', 'tomato'],
    photos: ['section', 'dishes'],
    ornament: ['leaves', 'none'],
  },
  'modern-minimal': {
    palette: ['sage', 'clay', 'sea'],
    ornament: ['circles', 'none'],
  },
  'rustic-vintage': {
    palette: ['brick', 'walnut', 'vine'],
    ornament: ['countryside', 'none'],
  },
  'contemporary-arabic': {
    palette: ['teal', 'midnight', 'pomegranate'],
    ornament: ['arch', 'none'],
  },
  'dark-elegance': {
    palette: ['gold', 'silver', 'copper'],
    ornament: ['frame', 'none'],
  },
  'modern-bistro': {
    palette: ['green', 'navy', 'terracotta'],
    photos: ['cards', 'small'],
    ornament: ['awning', 'none'],
  },
  'rustic-bistro': {
    palette: ['wine', 'walnut', 'navy'],
    photos: ['mixed', 'beside'],
    ornament: ['leaves', 'none'],
  },
};
/** The font combinations, as in the backend's `MenuTypographies.cs`. */
const TYPOGRAPHIES = [
  'cafe-sign',
  'soft-bistro',
  'garden-classic',
  'fresh-market',
  'trattoria',
  'country-table',
  'elegant-heritage',
  'heritage',
  'pure',
  'gallery',
  'old-paper',
  'printing-press',
  'calligrapher',
  'palace',
  'luxury-editorial',
  'golden-age',
];
const DESIGN_KEYS = Object.entries(DESIGNS).flatMap(([design, options]) => [
  `design.${design}.name`,
  `design.${design}.text`,
  ...Object.entries(options).flatMap(([option, values]) => [
    `design.option.${option}`,
    ...values.map((value) => `design.${design}.${option}.${value}`),
  ]),
]);

/** Keys the menu screens build at run time; a missing one would show as a raw key on screen. */
const dynamicKeys = [
  ...WEEKDAYS.map((d) => `day.${d}`),
  ...['draft', 'archived'].map((s) => `menus.status.${s}`),
  ...MENU_TABS.map((t) => `menu.tab.${t}`),
  ...['menu.sectionCount', 'menu.itemCount', 'menu.locationCount', 'menu.priceConflicts'].flatMap(
    (k) => [k, `${k}One`],
  ),
  ...PUBLISH_STATES.map((s) => `publish.state.${s}`),
  ...PUBLISH_STATES.filter((s) => s !== 'publishing' && s !== 'failed').map(
    (s) => `publish.detail.${s}`,
  ),
  ...(['PUBLISH', 'ROLLBACK', 'UNPUBLISH'] as const).flatMap((type) => [
    ...JOB_STATES.map((s) => stateKey(s, type)),
    ...PUBLISH_STEPS.map((s) => stepKey(s, type)),
    problemKey('image_unavailable', type),
  ]),
  ...['rollback', 'unpublish'].flatMap((change) => [
    `publish.detail.${change}.building`,
    `publish.detail.${change}.committed`,
  ]),
  ...[...PUBLISH_ERROR_CODES, 'any_other_code'].map((code) => problemKey(code)),
  'publish.detail.restoredSameDraft',
  ...Object.values(NOTICE_KEYS),
  ...Object.values(CHANGE_NOTICE_KEYS),
  ...Object.keys(PREVIEW_SIZES).map((s) => `design.size.${s}`),
  ...DESIGN_PANES.map((p) => `design.pane.${p}`),
  ...DESIGN_FILTERS.map((f) => `design.filter.${f}`),
  ...DESIGN_VIEWS.map((v) => `design.view.${v}`),
  ...DESIGN_KEYS,
  ...Object.keys(DESIGN_SETTINGS).map((s) => `design.option.${s}`),
  ...TYPOGRAPHIES.map((k) => `design.typography.${k}.name`),
];

describe('menu dictionary keys', () => {
  it('every design has its own drawing in the gallery', () => {
    expect(Object.keys(DESIGN_THUMBS).sort()).toEqual(Object.keys(DESIGNS).sort());
  });

  for (const [name, dictionary] of [
    ['en', en],
    ['ar', ar],
  ] as const) {
    it(`${name} has every run-time key`, () => {
      const missing = dynamicKeys.filter((k) => !(k in dictionary));
      expect(missing).toEqual([]);
    });
  }
});
