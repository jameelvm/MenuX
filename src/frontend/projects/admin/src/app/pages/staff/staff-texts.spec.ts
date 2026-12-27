import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { ROLES } from '../../core/staff';

/** Keys built at run time; a missing one would show as a raw key on screen. */
const common = ['already-member', 'failed'];
const dynamicKeys = [
  ...ROLES.flatMap((r) => [`role.${r}`, `role.${r}.can`]),
  ...['sending', 'sent', 'failed', 'expired'].map((s) => `staff.invitation.${s}`),
  ...[
    ...common,
    'owner-only',
    'outside-rights',
    'already-invited',
    'limit',
    'too-soon',
    'last-owner',
    'forbidden',
    'not-found',
  ].map((p) => `staff.problem.${p}`),
  ...[...common, 'no-link', 'expired', 'not-valid', 'business-unavailable'].map(
    (p) => `accept.problem.${p}`,
  ),
];

describe('staff dictionary keys', () => {
  for (const [name, dictionary] of [
    ['en', en],
    ['ar', ar],
  ] as const) {
    it(`${name} has every run-time key`, () => {
      expect(dynamicKeys.filter((k) => !(k in dictionary))).toEqual([]);
    });
  }
});
