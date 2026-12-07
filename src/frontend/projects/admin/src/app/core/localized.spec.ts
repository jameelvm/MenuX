import { compact, directionOf, formatList, pickLanguage, pickText } from './localized';

describe('localized text', () => {
  const text = { 'ar-AE': 'سلطة', en: 'Salad' };

  it('prefers the content language that matches the interface language', () => {
    expect(pickText(text, 'en', 'ar-AE')).toBe('Salad');
    expect(pickText(text, 'ar', 'ar-AE')).toBe('سلطة');
    expect(pickLanguage(text, 'en', 'ar-AE')).toBe('en');
  });

  it('falls back to the default language, then to any language with text', () => {
    expect(pickText({ 'ar-AE': 'سلطة' }, 'en', 'ar-AE')).toBe('سلطة');
    expect(pickText({ en: 'Salad', 'ar-AE': '' }, 'ar', 'ar-AE')).toBe('Salad');
    expect(pickText(null, 'en', 'en-US')).toBe('');
  });

  it('knows which content languages are right-to-left', () => {
    expect(directionOf('ar-AE')).toBe('rtl');
    expect(directionOf('ar')).toBe('rtl');
    expect(directionOf('en-US')).toBe('ltr');
  });

  it('drops empty values and trims the rest', () => {
    expect(compact({ en: '  Salad ', 'ar-AE': '   ' })).toEqual({ en: 'Salad' });
  });

  it('joins lists the way the interface language does', () => {
    expect(formatList(['Milk', 'Eggs', 'Fish'], 'en')).toBe('Milk, Eggs, and Fish');
    expect(formatList(['الحليب', 'البيض'], 'ar')).toBe('الحليب والبيض');
  });
});
