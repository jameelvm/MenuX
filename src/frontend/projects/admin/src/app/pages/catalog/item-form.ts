import { CatalogItem, CatalogSettings, ItemRequest } from '../../core/catalog';
import { compact } from '../../core/localized';
import { parseDecimal, toDecimalText } from '../../core/money';

export type TriState = 'unset' | 'yes' | 'no';

/** Editable item: text fields stay strings until saved, so half-typed prices aren't lost. */
export interface ItemForm {
  name: Record<string, string>;
  description: Record<string, string>;
  price: string;
  calories: string;
  variants: VariantForm[];
  modifierGroupIds: string[];
  allergens: string[];
  dietary: string[];
  containsPork: TriState;
  containsAlcohol: TriState;
  halalStatus: string;
  imageAssetId: string | null;
}

export interface VariantForm {
  id: string | null;
  name: Record<string, string>;
  price: string;
  calories: string;
}

/** A client-side check that failed: a dictionary key and its parameters, per API field name. */
export interface ClientError {
  readonly key: string;
  readonly params?: Readonly<Record<string, string>>;
}

export const MAX_NAME = 200;
export const MAX_DESCRIPTION = 2000;
export const MAX_CALORIES = 10_000;

export function emptyText(languages: readonly string[]): Record<string, string> {
  return Object.fromEntries(languages.map((tag) => [tag, '']));
}

export function toForm(item: CatalogItem | null, settings: CatalogSettings): ItemForm {
  const languages = settings.supportedLanguages;
  const minor = settings.currencyMinorUnits;
  const text = (value: Readonly<Record<string, string>> | undefined) => ({
    ...emptyText(languages),
    ...(value ?? {}),
  });
  return {
    name: text(item?.name),
    description: text(item?.description),
    price: toDecimalText(item?.price?.amount, minor),
    calories: item?.calories?.toString() ?? '',
    variants: (item?.variants ?? []).map((v) => ({
      id: v.id,
      name: text(v.name),
      price: toDecimalText(v.price.amount, minor),
      calories: v.calories?.toString() ?? '',
    })),
    modifierGroupIds: [...(item?.modifierGroupIds ?? [])],
    allergens: [...(item?.allergens ?? [])],
    dietary: [...(item?.dietary ?? [])],
    containsPork: fromBool(item?.containsPork),
    containsAlcohol: fromBool(item?.containsAlcohol),
    halalStatus: item?.halalStatus ?? 'unset',
    imageAssetId: item?.imageAssetId ?? null,
  };
}

export function newVariant(languages: readonly string[]): VariantForm {
  return { id: null, name: emptyText(languages), price: '', calories: '' };
}

/**
 * Checks what the API would reject anyway (so the person gets an answer before a round trip) and builds
 * the request. Business rules stay on the server; these mirror CatalogValidator.
 */
export function toRequest(
  form: ItemForm,
  settings: CatalogSettings,
  version: number | null,
): { request: ItemRequest; errors: null } | { request: null; errors: Record<string, ClientError> } {
  const errors: Record<string, ClientError> = {};
  const minor = settings.currencyMinorUnits;
  const currency = settings.currency;
  const example = toDecimalText(1450, minor);

  const name = compact(form.name);
  if (!name[settings.defaultLanguage]) {
    errors['name'] = { key: 'item.error.nameRequired' };
  }

  let price: ItemRequest['price'] = null;
  if (form.variants.length === 0) {
    const amount = parseDecimal(form.price, minor);
    if (amount === null) {
      errors['price'] = { key: 'item.error.priceRequired' };
    } else if (Number.isNaN(amount)) {
      errors['price'] = { key: 'item.error.priceFormat', params: { example } };
    } else {
      price = { amount, currency };
    }
  }

  const variants: ItemRequest['variants'][number][] = [];
  form.variants.forEach((variant, index) => {
    const variantName = compact(variant.name);
    if (!variantName[settings.defaultLanguage]) {
      errors[`variants[${index}].name`] = { key: 'item.error.sizeNameRequired' };
    }
    const amount = parseDecimal(variant.price, minor);
    if (amount === null || Number.isNaN(amount)) {
      errors[`variants[${index}].price`] =
        amount === null
          ? { key: 'item.error.sizePriceRequired' }
          : { key: 'item.error.priceFormat', params: { example } };
    }
    const calories = parseCalories(variant.calories);
    if (Number.isNaN(calories)) {
      errors[`variants[${index}].calories`] = { key: 'item.error.calories' };
    }
    if (amount !== null && !Number.isNaN(amount)) {
      variants.push({
        id: variant.id,
        name: variantName,
        price: { amount, currency },
        calories: Number.isNaN(calories) ? null : calories,
      });
    }
  });

  const calories = form.variants.length === 0 ? parseCalories(form.calories) : null;
  if (Number.isNaN(calories)) {
    errors['calories'] = { key: 'item.error.calories' };
  }

  if (Object.keys(errors).length > 0) {
    return { request: null, errors };
  }

  return {
    errors: null,
    request: {
      name,
      description: compact(form.description),
      price,
      variants,
      modifierGroupIds: [...form.modifierGroupIds],
      allergens: settings.allergenScheme.codes.filter((code) => form.allergens.includes(code)),
      dietary: settings.dietaryCodes.filter((code) => form.dietary.includes(code)),
      containsPork: toBool(form.containsPork),
      containsAlcohol: toBool(form.containsAlcohol),
      halalStatus: form.halalStatus === 'unset' ? null : form.halalStatus,
      calories,
      imageAssetId: form.imageAssetId,
      version,
    },
  };
}

/** Whole calories 0–10 000; null when empty; NaN when not a whole number in range. */
export function parseCalories(text: string): number | null {
  const trimmed = text.trim();
  if (trimmed === '') {
    return null;
  }
  if (!/^\d+$/.test(trimmed)) {
    return Number.NaN;
  }
  const value = Number(trimmed);
  return value <= MAX_CALORIES ? value : Number.NaN;
}

function fromBool(value: boolean | null | undefined): TriState {
  return value === true ? 'yes' : value === false ? 'no' : 'unset';
}

function toBool(value: TriState): boolean | null {
  return value === 'yes' ? true : value === 'no' ? false : null;
}
