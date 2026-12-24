import { formatDelta, formatMoney } from './money';

const plain = (text: string) => text.replace(/[\u2066\u2069]/g, '').replace(/\u00a0/g, ' ');

describe('prices', () => {
  it('shows minor units with the decimals of the currency', () => {
    expect(plain(formatMoney({ amount: 1450, currency: 'USD' }, false))).toBe('$14.50');
    expect(plain(formatMoney({ amount: 1450, currency: 'AED' }, false))).toBe('AED 14.50');
    expect(plain(formatMoney({ amount: 1450, currency: 'JPY' }, false))).toBe('¥1,450');
  });

  it('keeps Latin digits and the amount together in Arabic', () => {
    const text = formatMoney({ amount: 1450, currency: 'USD' }, true);
    expect(text).toMatch(/^\u2066[^\u200e\u200f\u061c]*14\.50[^\u200e\u200f\u061c]*\u2069$/);
  });

  it('shows what an extra adds or takes off, and nothing for zero', () => {
    expect(plain(formatDelta({ amount: 50, currency: 'USD' }, false))).toBe('+$0.50');
    expect(plain(formatDelta({ amount: -100, currency: 'USD' }, false))).toBe('−$1.00');
    expect(formatDelta({ amount: 0, currency: 'USD' }, false)).toBe('');
  });
});
