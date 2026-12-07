/**
 * Prices are whole minor units (FR-CAT-07): 1450 = 14.50 USD. The editor shows decimals and converts back.
 * [D] Digits are shown Latin in both interface languages (`-u-nu-latn`), which is common in UAE apps; the
 * product owner can change this in one place.
 */

export interface Money {
  readonly amount: number;
  readonly currency: string;
}

const ARABIC_INDIC = /[٠-٩]/g;
const EASTERN_ARABIC = /[۰-۹]/g;

/** Number locale for the interface language. */
export function numberLocale(uiLang: string): string {
  return uiLang === 'ar' ? 'ar-u-nu-latn' : 'en-US';
}

/**
 * "$14.50" style text for an amount in minor units, kept left-to-right inside Arabic sentences: the
 * locale's bidi marks are removed and the amount is wrapped in a left-to-right isolate (LRI … PDI), so
 * "14.50 US$" never turns into "$US 14.50".
 */
export function formatMoney(money: Money, minorUnits: number, uiLang: string): string {
  return isolate(plainMoney(money, minorUnits, uiLang));
}

function plainMoney(money: Money, minorUnits: number, uiLang: string): string {
  return new Intl.NumberFormat(numberLocale(uiLang), {
    style: 'currency',
    currency: money.currency,
    minimumFractionDigits: minorUnits,
    maximumFractionDigits: minorUnits,
  }).format(money.amount / 10 ** minorUnits);
}

/** Signed price change for modifier options: "+$0.50", "−$1.00", or "" for zero. */
export function formatDelta(money: Money, minorUnits: number, uiLang: string): string {
  if (money.amount === 0) {
    return '';
  }
  const text = plainMoney({ ...money, amount: Math.abs(money.amount) }, minorUnits, uiLang);
  return isolate(money.amount > 0 ? `+${text}` : `−${text}`);
}

/** Minor units as an editable decimal string ("14.50"); empty for null. */
export function toDecimalText(amount: number | null | undefined, minorUnits: number): string {
  if (amount === null || amount === undefined) {
    return '';
  }
  const sign = amount < 0 ? '-' : '';
  const abs = Math.abs(amount);
  if (minorUnits === 0) {
    return `${sign}${abs}`;
  }
  const factor = 10 ** minorUnits;
  const whole = Math.floor(abs / factor);
  const fraction = String(abs % factor).padStart(minorUnits, '0');
  return `${sign}${whole}.${fraction}`;
}

/**
 * Parses what a person typed ("14.5", "14,50", "١٤٫٥٠", "-1") into minor units. Returns null for empty
 * input and NaN for text that isn't a price with at most `minorUnits` decimals.
 */
export function parseDecimal(
  text: string,
  minorUnits: number,
  allowNegative = false,
): number | null {
  const normalised = text
    .trim()
    .replace(ARABIC_INDIC, (d) => String(d.charCodeAt(0) - 0x0660))
    .replace(EASTERN_ARABIC, (d) => String(d.charCodeAt(0) - 0x06f0))
    .replace(/[٫,]/g, '.') // Arabic decimal separator and decimal comma
    .replace(/[−–]/g, '-') // minus sign, en dash
    .replace(/\s/g, '');
  if (normalised === '') {
    return null;
  }
  const pattern = new RegExp(`^${allowNegative ? '[-+]?' : '\\+?'}\\d+(\\.\\d{0,${minorUnits}})?$`);
  if (!pattern.test(normalised)) {
    return Number.NaN;
  }
  const negative = normalised.startsWith('-');
  const [whole, fraction = ''] = normalised.replace(/^[-+]/, '').split('.');
  const minor = Number(whole) * 10 ** minorUnits + Number(fraction.padEnd(minorUnits, '0') || '0');
  return negative ? -minor : minor;
}

/** Left-to-right isolate without the locale's own direction marks (RLM/LRM/ALM). */
function isolate(text: string): string {
  return `\u2066${text.replace(/[\u200e\u200f\u061c]/g, '')}\u2069`;
}
