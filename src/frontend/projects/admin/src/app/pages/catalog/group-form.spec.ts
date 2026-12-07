import { CatalogSettings, ModifierGroup } from '../../core/catalog';
import { toGroupForm, toGroupRequest } from './group-form';

const settings: CatalogSettings = {
  marketPack: 'us-pilot',
  currency: 'USD',
  currencyMinorUnits: 2,
  defaultLanguage: 'en-US',
  supportedLanguages: ['en-US'],
  allergenScheme: { key: 'fda-9', codes: [] },
  dietaryCodes: [],
  halalStatuses: [],
  toVerify: [],
};

const group: ModifierGroup = {
  id: 'g1',
  name: { 'en-US': 'Choose a side' },
  options: [
    { id: 'o1', name: { 'en-US': 'Fries' }, priceDelta: { amount: 0, currency: 'USD' } },
    { id: 'o2', name: { 'en-US': 'Salad' }, priceDelta: { amount: 150, currency: 'USD' } },
  ],
  minSelections: 1,
  maxSelections: 1,
  status: 'active',
  version: 2,
  createdAt: '',
  updatedAt: '',
  updatedBy: null,
};

describe('modifier group form', () => {
  it('round-trips a group, keeping option IDs and price changes', () => {
    const form = toGroupForm(group, settings);
    expect(form.options[0].priceDelta).toBe('');
    expect(form.options[1].priceDelta).toBe('1.50');
    const request = toGroupRequest(form, settings, 2).request!;
    expect(request).toEqual({
      name: { 'en-US': 'Choose a side' },
      options: [
        { id: 'o1', name: { 'en-US': 'Fries' }, priceDelta: { amount: 0, currency: 'USD' } },
        { id: 'o2', name: { 'en-US': 'Salad' }, priceDelta: { amount: 150, currency: 'USD' } },
      ],
      minSelections: 1,
      maxSelections: 1,
      version: 2,
    });
  });

  it('starts a new group with two empty options, optional, up to one choice', () => {
    const form = toGroupForm(null, settings);
    expect(form.options.length).toBe(2);
    expect([form.minSelections, form.maxSelections]).toEqual([0, 1]);
  });

  it('allows negative price changes', () => {
    const form = toGroupForm(group, settings);
    form.options[1].priceDelta = '-0.50';
    expect(toGroupRequest(form, settings, 2).request!.options[1].priceDelta.amount).toBe(-50);
  });

  it('reports missing names and impossible selection rules with API field names', () => {
    const form = toGroupForm(null, settings);
    form.options[0].name['en-US'] = 'Fries';
    form.options[1].priceDelta = 'abc';
    form.minSelections = 2;
    form.maxSelections = 3;
    const errors = toGroupRequest(form, settings, null).errors!;
    expect(Object.keys(errors).sort()).toEqual([
      'maxSelections',
      'name',
      'options[1].name',
      'options[1].priceDelta',
    ]);
  });

  it('needs at least one option', () => {
    const form = toGroupForm(group, settings);
    form.options = [];
    expect(toGroupRequest(form, settings, 2).errors!['options'].key).toBe(
      'group.error.optionCount',
    );
  });
});
