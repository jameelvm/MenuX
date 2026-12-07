import { CatalogItem, CatalogSettings } from '../../core/catalog';
import { newVariant, parseCalories, toForm, toRequest } from './item-form';

const settings: CatalogSettings = {
  marketPack: 'ae',
  currency: 'AED',
  currencyMinorUnits: 2,
  defaultLanguage: 'ar-AE',
  supportedLanguages: ['ar-AE', 'en'],
  allergenScheme: { key: 'gso-codex-draft', codes: ['gluten_cereals', 'egg', 'milk'] },
  dietaryCodes: ['vegetarian', 'vegan'],
  halalStatuses: ['halal', 'not_halal'],
  toVerify: [],
};

const item: CatalogItem = {
  id: 'i1',
  name: { 'ar-AE': 'سلطة', en: 'Salad' },
  description: {},
  price: { amount: 4250, currency: 'AED' },
  variants: [],
  modifierGroupIds: ['g1'],
  allergens: ['milk'],
  dietary: ['vegetarian'],
  containsPork: false,
  containsAlcohol: null,
  halalStatus: 'halal',
  calories: 520,
  imageAssetId: 'a1',
  status: 'active',
  version: 3,
  createdAt: '',
  updatedAt: '',
  updatedBy: null,
};

describe('item form', () => {
  it('round-trips an item into a request that keeps every field', () => {
    const result = toRequest(toForm(item, settings), settings, item.version);
    expect(result.errors).toBeNull();
    expect(result.request).toEqual({
      name: { 'ar-AE': 'سلطة', en: 'Salad' },
      description: {},
      price: { amount: 4250, currency: 'AED' },
      variants: [],
      modifierGroupIds: ['g1'],
      allergens: ['milk'],
      dietary: ['vegetarian'],
      containsPork: false,
      containsAlcohol: null,
      halalStatus: 'halal',
      calories: 520,
      imageAssetId: 'a1',
      version: 3,
    });
  });

  it('has an empty field for every business language on a new item', () => {
    const form = toForm(null, settings);
    expect(form.name).toEqual({ 'ar-AE': '', en: '' });
    expect(form.halalStatus).toBe('unset');
    expect(form.containsPork).toBe('unset');
  });

  it('requires a name in the default language and a price', () => {
    const form = toForm(null, settings);
    form.name['en'] = 'Salad';
    const result = toRequest(form, settings, null);
    expect(result.errors).toEqual({
      name: { key: 'item.error.nameRequired' },
      price: { key: 'item.error.priceRequired' },
    });
  });

  it('rejects prices that are not money and calories out of range', () => {
    const form = toForm(item, settings);
    form.price = '12.345';
    form.calories = '10001';
    const errors = toRequest(form, settings, 3).errors!;
    expect(errors['price'].key).toBe('item.error.priceFormat');
    expect(errors['price'].params).toEqual({ example: '14.50' });
    expect(errors['calories'].key).toBe('item.error.calories');
  });

  it('sends sizes instead of a single price, with the API field names for errors', () => {
    const form = toForm(item, settings);
    form.variants = [
      newVariant(settings.supportedLanguages),
      newVariant(settings.supportedLanguages),
    ];
    form.variants[0].name['ar-AE'] = 'عادي';
    form.variants[0].price = '42.50';
    form.variants[1].name['en'] = 'Large';
    const errors = toRequest(form, settings, 3).errors!;
    expect(Object.keys(errors).sort()).toEqual(['variants[1].name', 'variants[1].price']);

    form.variants[1].name['ar-AE'] = 'كبير';
    form.variants[1].price = '55';
    const request = toRequest(form, settings, 3).request!;
    expect(request.price).toBeNull();
    expect(request.calories).toBeNull();
    expect(request.variants.map((v) => v.price.amount)).toEqual([4250, 5500]);
  });

  it('orders allergen and dietary codes as the market pack does', () => {
    const form = toForm(item, settings);
    form.allergens = ['milk', 'gluten_cereals'];
    form.dietary = ['vegan', 'vegetarian'];
    const request = toRequest(form, settings, 3).request!;
    expect(request.allergens).toEqual(['gluten_cereals', 'milk']);
    expect(request.dietary).toEqual(['vegetarian', 'vegan']);
  });

  it('parses whole calories only', () => {
    expect(parseCalories('')).toBeNull();
    expect(parseCalories('520')).toBe(520);
    expect(parseCalories('5.5')).toBeNaN();
    expect(parseCalories('-1')).toBeNaN();
  });
});
