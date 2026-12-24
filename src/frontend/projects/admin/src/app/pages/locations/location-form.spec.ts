import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { LOCATION_TYPES, Location } from '../../core/locations';
import {
  isKnownType,
  lacksTaxSetting,
  suggestSlug,
  toCreateRequest,
  toLocationForm,
  toUpdateRequest,
  utcOffset,
  validateLocation,
  zoneGroups,
  zoneOptions,
} from './location-form';

const stored: Location = {
  id: 'l1',
  slug: 'downtown',
  name: 'Downtown',
  locationType: 'food truck',
  timezone: 'Asia/Calcutta',
  currency: 'USD',
  status: 'active',
  priceDisplay: { taxInclusive: null, priceNote: { 'en-US': 'Plus tax', 'fr-FR': 'Hors taxe' } },
};
const languages = ['en-US', 'ar-AE'];
const noPrices = { tax: '' as const, note: { 'en-US': '', 'ar-AE': '' } };
const zones = ['America/New_York', 'Asia/Dubai', 'Asia/Kolkata'];

describe('location form', () => {
  it('suggests a Latin slug from the name', () => {
    expect(suggestSlug('Downtown Café #1')).toBe('downtown-cafe-1');
    expect(suggestSlug('  Airport -- Kiosk ')).toBe('airport-kiosk');
    expect(suggestSlug('a'.repeat(49) + ' b')).toBe('a'.repeat(49));
  });

  it('suggests nothing for a name without Latin letters, so the person types one', () => {
    expect(suggestSlug('مطعم الواحة')).toBe('');
    const form = {
      ...toLocationForm(null, 'Asia/Dubai', languages),
      name: 'مطعم الواحة',
      slug: 'al-waha',
    };
    expect(validateLocation(form, true, zones, null)).toEqual({});
  });

  it('checks the slug like the API, only when creating', () => {
    const form = { ...toLocationForm(null, 'Asia/Dubai', languages), name: 'X' };
    for (const slug of ['ab', '-abc', 'abc-', 'ABC', 'a_b_c', 'a'.repeat(51)]) {
      expect(validateLocation({ ...form, slug }, true, zones, null)['slug']).toBeDefined();
    }
    expect(validateLocation({ ...form, slug: 'abc' }, true, zones, null)['slug']).toBeUndefined();
    expect(
      validateLocation({ ...form, slug: '' }, false, zones, 'Asia/Dubai')['slug'],
    ).toBeUndefined();
  });

  it('requires a name of 1–100 characters', () => {
    const form = { ...toLocationForm(null, 'Asia/Dubai', languages), slug: 'abc' };
    expect(validateLocation({ ...form, name: '  ' }, true, zones, null)['name']).toBeDefined();
    expect(
      validateLocation({ ...form, name: 'x'.repeat(101) }, true, zones, null)['name'],
    ).toBeDefined();
    expect(
      validateLocation({ ...form, name: 'x'.repeat(100) }, true, zones, null)['name'],
    ).toBeUndefined();
  });

  it('accepts a listed zone, or the unchanged stored zone even if this browser does not list it', () => {
    const form = { name: 'X', slug: 'abc', type: '', timezone: 'Mars/Base', ...noPrices };
    expect(validateLocation(form, true, zones, null)['timezone']).toBeDefined();
    expect(
      validateLocation({ ...form, timezone: 'UTC' }, true, [], null)['timezone'],
    ).toBeDefined();
    expect(
      validateLocation({ ...form, timezone: 'Asia/Dubai' }, true, zones, null)['timezone'],
    ).toBeUndefined();
    expect(
      validateLocation({ ...form, timezone: 'Asia/Calcutta' }, false, zones, 'Asia/Calcutta')[
        'timezone'
      ],
    ).toBeUndefined();
  });

  it('starts a new location in the given zone and keeps stored values when editing', () => {
    expect(toLocationForm(null, 'Asia/Dubai', languages)).toEqual({
      name: '',
      slug: '',
      type: '',
      timezone: 'Asia/Dubai',
      ...noPrices,
    });
    expect(toLocationForm(stored, 'Asia/Dubai', languages)).toEqual({
      name: 'Downtown',
      slug: 'downtown',
      type: 'food truck',
      timezone: 'Asia/Calcutta',
      tax: '',
      note: { 'en-US': 'Plus tax', 'ar-AE': '' }, // French isn't offered any more
    });
  });

  it('keeps an unknown stored type unless another is chosen, and clears with Not set', () => {
    const form = toLocationForm(stored, '', languages);
    expect(isKnownType('food truck')).toBe(false);
    expect(toUpdateRequest(form).locationType).toBe('food truck');
    expect(toUpdateRequest({ ...form, type: '' }).locationType).toBe('');
    expect(toUpdateRequest({ ...form, type: 'hotel' }).locationType).toBe('hotel');
  });

  it('creates without a currency (the business currency applies) and sends no type when not set', () => {
    const request = toCreateRequest({
      name: ' Downtown ',
      slug: ' downtown ',
      type: '',
      timezone: 'Asia/Dubai',
      ...noPrices,
    });
    expect(request).toEqual({
      slug: 'downtown',
      name: 'Downtown',
      locationType: null,
      timezone: 'Asia/Dubai',
      priceDisplay: { taxInclusive: null, priceNote: {} },
    });
    expect('currency' in request).toBe(false);
  });

  it('sends the tax setting as chosen and never assumes one (D7-9)', () => {
    const form = toLocationForm(stored, '', languages);
    expect(toUpdateRequest(form).priceDisplay).toEqual({
      taxInclusive: null,
      priceNote: { 'en-US': 'Plus tax' },
    });
    for (const [tax, taxInclusive] of [
      ['included', true],
      ['excluded', false],
    ] as const) {
      expect(toUpdateRequest({ ...form, tax }).priceDisplay.taxInclusive).toBe(taxInclusive);
      const saved = { ...stored, priceDisplay: { taxInclusive, priceNote: null } };
      expect(toLocationForm(saved, '', languages).tax).toBe(tax);
    }
    expect(toUpdateRequest({ ...form, note: { 'en-US': ' ' } }).priceDisplay.priceNote).toEqual({});
  });

  it('limits a price note to 300 characters', () => {
    const form = toLocationForm(stored, '', languages);
    const errors = (length: number) =>
      validateLocation({ ...form, note: { 'ar-AE': 'x'.repeat(length) } }, false, [], null);
    expect(errors(300)).toEqual({});
    expect(errors(301)['priceDisplay.priceNote'].params).toEqual({ max: '300' });
  });

  it('marks a missing tax setting only where guests can see prices', () => {
    expect(lacksTaxSetting(stored)).toBe(true);
    expect(lacksTaxSetting({ ...stored, status: 'inactive' })).toBe(false);
    const chosen = { taxInclusive: false, priceNote: null };
    expect(lacksTaxSetting({ ...stored, priceDisplay: chosen })).toBe(false);
  });

  it('has dictionary entries for every type and status in both languages', () => {
    const keys = [
      ...LOCATION_TYPES.map((t) => `businessType.${t}`),
      'locations.type.none',
      ...['none', 'included', 'excluded'].map((o) => `locations.tax.${o}`),
      'locations.status.active',
      'locations.status.inactive',
      ...['name', 'slug', 'timezone', 'status', 'type', 'priceDisplay.priceNote'].map(
        (f) => `locations.error.${f}`,
      ),
    ];
    for (const dictionary of [en, ar] as Record<string, string>[]) {
      expect(keys.filter((k) => !(k in dictionary))).toEqual([]);
    }
  });
});

describe('time-zone options', () => {
  const at = new Date('2026-01-15T12:00:00Z');

  it('shows the current UTC offset', () => {
    expect(utcOffset('Asia/Dubai', at)).toBe('UTC+04:00');
    expect(utcOffset('America/New_York', at)).toBe('UTC\u221205:00');
    expect(utcOffset('Europe/London', at)).toBe('UTC+00:00');
    expect(utcOffset('Not/AZone', at)).toBe('');
  });

  it('suggests the given zones first and keeps a stored zone the browser does not list', () => {
    const all = zoneOptions(['America/New_York', 'Asia/Dubai'], at);
    const groups = zoneGroups(
      all,
      ['Asia/Dubai', '', 'Asia/Dubai', 'Asia/Calcutta'],
      'Asia/Calcutta',
      at,
    );
    expect(groups[0].options.map((o) => o.value)).toEqual(['Asia/Dubai', 'Asia/Calcutta']);
    expect(groups[1].options.map((o) => o.value)).toEqual([
      'Asia/Calcutta',
      'America/New_York',
      'Asia/Dubai',
    ]);
    expect(all[0].keywords).toContain('New_York');
  });
});
