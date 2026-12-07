import { CatalogSettings, ModifierGroup, ModifierGroupRequest } from '../../core/catalog';
import { compact } from '../../core/localized';
import { parseDecimal, toDecimalText } from '../../core/money';
import { ClientError, emptyText } from './item-form';

export const MAX_OPTIONS = 50;

export interface OptionForm {
  id: string | null;
  name: Record<string, string>;
  priceDelta: string;
}

/** Editable modifier group (FR-CAT-04): options with a price change, and how many a guest picks. */
export interface GroupForm {
  name: Record<string, string>;
  options: OptionForm[];
  minSelections: number;
  maxSelections: number;
}

export function newOption(languages: readonly string[]): OptionForm {
  return { id: null, name: emptyText(languages), priceDelta: '' };
}

export function toGroupForm(group: ModifierGroup | null, settings: CatalogSettings): GroupForm {
  const languages = settings.supportedLanguages;
  const text = (value: Readonly<Record<string, string>> | undefined) => ({
    ...emptyText(languages),
    ...(value ?? {}),
  });
  return {
    name: text(group?.name),
    options: group
      ? group.options.map((o) => ({
          id: o.id,
          name: text(o.name),
          priceDelta:
            o.priceDelta.amount === 0
              ? ''
              : toDecimalText(o.priceDelta.amount, settings.currencyMinorUnits),
        }))
      : [newOption(languages), newOption(languages)],
    minSelections: group?.minSelections ?? 0,
    maxSelections: group?.maxSelections ?? 1,
  };
}

/** Mirrors CatalogValidator.Group so the person gets an answer before a round trip. */
export function toGroupRequest(
  form: GroupForm,
  settings: CatalogSettings,
  version: number | null,
):
  | { request: ModifierGroupRequest; errors: null }
  | { request: null; errors: Record<string, ClientError> } {
  const errors: Record<string, ClientError> = {};
  const minor = settings.currencyMinorUnits;
  const name = compact(form.name);
  if (!name[settings.defaultLanguage]) {
    errors['name'] = { key: 'group.error.nameRequired' };
  }
  if (form.options.length === 0 || form.options.length > MAX_OPTIONS) {
    errors['options'] = { key: 'group.error.optionCount', params: { max: String(MAX_OPTIONS) } };
  }

  const options: ModifierGroupRequest['options'][number][] = [];
  form.options.forEach((option, index) => {
    const optionName = compact(option.name);
    if (!optionName[settings.defaultLanguage]) {
      errors[`options[${index}].name`] = { key: 'group.error.optionNameRequired' };
    }
    const delta = parseDecimal(option.priceDelta, minor, true);
    if (Number.isNaN(delta)) {
      errors[`options[${index}].priceDelta`] = {
        key: 'group.error.delta',
        params: { example: toDecimalText(50, minor) },
      };
    }
    options.push({
      id: option.id,
      name: optionName,
      priceDelta: {
        amount: delta === null || Number.isNaN(delta) ? 0 : delta,
        currency: settings.currency,
      },
    });
  });

  const { minSelections: min, maxSelections: max } = form;
  if (
    !Number.isInteger(min) ||
    !Number.isInteger(max) ||
    min < 0 ||
    max < 1 ||
    min > max ||
    max > Math.max(form.options.length, 1)
  ) {
    errors['maxSelections'] = { key: 'group.error.selections' };
  }

  if (Object.keys(errors).length > 0) {
    return { request: null, errors };
  }
  return {
    errors: null,
    request: { name, options, minSelections: min, maxSelections: max, version },
  };
}
