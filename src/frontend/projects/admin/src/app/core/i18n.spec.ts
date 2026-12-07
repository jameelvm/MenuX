import { DOCUMENT } from '@angular/common';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import ar from '../../../public/i18n/ar.json';
import en from '../../../public/i18n/en.json';
import { I18n } from './i18n';

describe('UI dictionaries', () => {
  it('have the same keys in English and Arabic', () => {
    expect(Object.keys(ar).sort()).toEqual(Object.keys(en).sort());
  });

  it('use the same placeholders in both languages', () => {
    const placeholders = (text: string) => (text.match(/\{\w+\}/g) ?? []).sort();
    for (const [key, text] of Object.entries(en)) {
      expect(placeholders((ar as Record<string, string>)[key]), key).toEqual(placeholders(text));
    }
  });

  it('have no empty texts', () => {
    for (const [key, text] of [...Object.entries(en), ...Object.entries(ar)]) {
      expect(text.trim(), key).not.toBe('');
    }
  });
});

describe('I18n', () => {
  let i18n: I18n;
  let http: HttpTestingController;
  let document: Document;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    i18n = TestBed.inject(I18n);
    http = TestBed.inject(HttpTestingController);
    document = TestBed.inject(DOCUMENT);
  });

  afterEach(() => http.verify());

  async function start(): Promise<void> {
    const init = i18n.init();
    http.expectOne('/i18n/en.json').flush(en);
    await init;
  }

  it('switches the document to right-to-left Arabic and back', async () => {
    await start();
    TestBed.tick();
    expect([document.documentElement.lang, document.documentElement.dir]).toEqual(['en', 'ltr']);

    const switching = i18n.use('ar');
    http.expectOne('/i18n/ar.json').flush(ar);
    await switching;
    TestBed.tick();
    expect([document.documentElement.lang, document.documentElement.dir]).toEqual(['ar', 'rtl']);
    expect(i18n.t('nav.menus')).toBe(ar['nav.menus']);
    expect(localStorage.getItem('menux.admin.lang')).toBe('ar');

    await i18n.use('en'); // already loaded: no request
    TestBed.tick();
    expect(document.documentElement.dir).toBe('ltr');
  });

  it('starts in the saved language', async () => {
    localStorage.setItem('menux.admin.lang', 'ar');
    const init = i18n.init();
    http.expectOne('/i18n/en.json').flush(en);
    await new Promise<void>((resolve) => setTimeout(resolve));
    http.expectOne('/i18n/ar.json').flush(ar);
    await init;
    expect(i18n.lang()).toBe('ar');
  });

  it('falls back to English, then to the key, and fills placeholders', async () => {
    await start();
    const switching = i18n.use('ar');
    http.expectOne('/i18n/ar.json').flush({ 'nav.menus': 'القوائم' });
    await switching;
    expect(i18n.t('nav.catalog')).toBe(en['nav.catalog']);
    expect(i18n.t('no.such.key')).toBe('no.such.key');
    expect(i18n.t('home.welcome', { name: 'Sam' })).toBe(
      ar['home.welcome'] ? en['home.welcome'].replace('{name}', 'Sam') : '',
    );
  });
});
