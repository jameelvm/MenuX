import { Money } from './guest-files';

/**
 * Prices are whole minor units (1450 = 14.50 USD); the number of decimals comes from the currency. Digits are Latin in
 * both languages, as in the admin app.
 */
export function formatMoney(money: Money, arabic: boolean): string {
  return isolate(plain(money, arabic));
}

/** Price change of an extra: "+$0.50", "−$1.00", or "" when it costs nothing more. */
export function formatDelta(money: Money, arabic: boolean): string {
  if (money.amount === 0) {
    return '';
  }
  const text = plain({ ...money, amount: Math.abs(money.amount) }, arabic);
  return isolate(`${money.amount > 0 ? '+' : '−'}${text}`);
}

function plain(money: Money, arabic: boolean): string {
  const format = new Intl.NumberFormat(arabic ? 'ar-u-nu-latn' : 'en-US', {
    style: 'currency',
    currency: money.currency,
  });
  return format.format(money.amount / 10 ** (format.resolvedOptions().maximumFractionDigits ?? 2));
}

/** Keeps an amount left-to-right inside Arabic text, without the locale's own direction marks. */
function isolate(text: string): string {
  return `\u2066${text.replace(/[\u200e\u200f\u061c]/g, '')}\u2069`;
}
