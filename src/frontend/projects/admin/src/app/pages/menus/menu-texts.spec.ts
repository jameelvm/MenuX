import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { WEEKDAYS } from '../../core/menus';
import { NOTICE_KEYS } from './publish-panel';
import { PUBLISH_ERROR_CODES, PUBLISH_STATES, PUBLISH_STEPS, problemKey } from './publish-state';

/** Keys the menu screens build at run time; a missing one would show as a raw key on screen. */
const dynamicKeys = [
  ...WEEKDAYS.map((d) => `day.${d}`),
  ...['draft', 'archived'].map((s) => `menus.status.${s}`),
  ...['content', 'locations', 'schedule', 'details'].map((t) => `menu.tab.${t}`),
  ...['menu.sectionCount', 'menu.itemCount', 'menu.locationCount'].flatMap((k) => [k, `${k}One`]),
  ...PUBLISH_STATES.map((s) => `publish.state.${s}`),
  ...PUBLISH_STATES.filter((s) => s !== 'publishing' && s !== 'failed').map(
    (s) => `publish.detail.${s}`,
  ),
  ...PUBLISH_STEPS.map((s) => `publish.step.${s}`),
  ...[...PUBLISH_ERROR_CODES, 'any_other_code'].map(problemKey),
  ...Object.values(NOTICE_KEYS),
];

describe('menu dictionary keys', () => {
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
