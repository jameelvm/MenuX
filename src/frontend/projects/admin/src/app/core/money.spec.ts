import { formatDelta, formatMoney, parseDecimal, toDecimalText } from './money';

/** Removes the bidi isolate around formatted money so tests compare the visible text. */
const plain = (text: string) => text.replace(/[⁦-⁩]/g, '');

describe('money', () => {
  it('parses decimal text into minor units', () => {
    expect(parseDecimal('14.5', 2)).toBe(1450);
    expect(parseDecimal('14.50', 2)).toBe(1450);
    expect(parseDecimal('14', 2)).toBe(1400);
    expect(parseDecimal(' 0.05 ', 2)).toBe(5);
    expect(parseDecimal('14,5', 2)).toBe(1450);
  });

  it('accepts Arabic-Indic digits and the Arabic decimal separator', () => {
    expect(parseDecimal('١٤٫٥٠', 2)).toBe(1450);
    expect(parseDecimal('۱۲', 2)).toBe(1200);
  });

  it('returns null for empty input and NaN for anything that is not a price', () => {
    expect(parseDecimal('', 2)).toBeNull();
    expect(parseDecimal('   ', 2)).toBeNull();
    expect(parseDecimal('abc', 2)).toBeNaN();
    expect(parseDecimal('1.234', 2)).toBeNaN();
    expect(parseDecimal('1.2.3', 2)).toBeNaN();
    expect(parseDecimal('-1', 2)).toBeNaN();
  });

  it('allows negative amounts only when asked (modifier price changes)', () => {
    expect(parseDecimal('-1.5', 2, true)).toBe(-150);
    expect(parseDecimal('−0.25', 2, true)).toBe(-25);
    expect(parseDecimal('+2', 2, true)).toBe(200);
  });

  it('respects currencies without minor units', () => {
    expect(parseDecimal('1500', 0)).toBe(1500);
    expect(parseDecimal('15.5', 0)).toBeNaN();
    expect(toDecimalText(1500, 0)).toBe('1500');
  });

  it('turns minor units back into editable text', () => {
    expect(toDecimalText(1450, 2)).toBe('14.50');
    expect(toDecimalText(5, 2)).toBe('0.05');
    expect(toDecimalText(-150, 2)).toBe('-1.50');
    expect(toDecimalText(null, 2)).toBe('');
  });

  it('formats prices with Latin digits in both interface languages', () => {
    expect(plain(formatMoney({ amount: 1450, currency: 'USD' }, 2, 'en'))).toBe('$14.50');
    const arabic = plain(formatMoney({ amount: 4250, currency: 'AED' }, 2, 'ar'));
    expect(arabic).toContain('42.50');
    expect(arabic).not.toMatch(/[‎‏]/);
  });

  it('wraps prices in a left-to-right isolate so they keep their order in Arabic text', () => {
    const text = formatMoney({ amount: 1450, currency: 'USD' }, 2, 'ar');
    expect(text.startsWith('⁦')).toBe(true);
    expect(text.endsWith('⁩')).toBe(true);
  });

  it('formats signed price changes and hides zero', () => {
    expect(plain(formatDelta({ amount: 150, currency: 'USD' }, 2, 'en'))).toBe('+$1.50');
    expect(plain(formatDelta({ amount: -100, currency: 'USD' }, 2, 'en'))).toBe('−$1.00');
    expect(formatDelta({ amount: 0, currency: 'USD' }, 2, 'en')).toBe('');
  });
});
