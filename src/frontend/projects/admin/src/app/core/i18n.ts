import { DOCUMENT } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Injectable, Pipe, PipeTransform, computed, effect, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';

/** Interface languages of the admin app (P2, D4-2): English and Arabic, right-to-left from day one. */
export type Lang = 'en' | 'ar';
export const LANGS: readonly Lang[] = ['en', 'ar'];
export type Dictionary = Readonly<Record<string, string>>;

const STORAGE_KEY = 'menux.admin.lang';

/**
 * Runtime UI dictionaries (P2; doc 12 §2: no per-locale builds). Dictionaries are JSON files under
 * `/i18n/{lang}.json`, loaded at start and on switch. The document's `lang` and `dir` follow the
 * selected language, so CSS logical properties lay the app out right-to-left for Arabic.
 * The interface language is a per-browser preference, independent of the business's menu languages.
 */
@Injectable({ providedIn: 'root' })
export class I18n {
  private readonly http = inject(HttpClient);
  private readonly document = inject(DOCUMENT);
  private readonly dictionaries = signal<Partial<Record<Lang, Dictionary>>>({});

  readonly lang = signal<Lang>('en');
  readonly dir = computed(() => (this.lang() === 'ar' ? 'rtl' : 'ltr'));

  constructor() {
    effect(() => {
      const root = this.document.documentElement;
      root.lang = this.lang();
      root.dir = this.dir();
    });
  }

  /** Loads English (the fallback) and the preferred language: saved choice, else the browser's language. */
  async init(): Promise<void> {
    await this.load('en');
    await this.use(this.preferred());
  }

  async use(lang: Lang): Promise<void> {
    await this.load(lang);
    this.lang.set(lang);
    try {
      localStorage.setItem(STORAGE_KEY, lang);
    } catch {
      // Storage unavailable (private mode): the choice lasts for this page only.
    }
  }

  toggle(): Promise<void> {
    return this.use(this.lang() === 'ar' ? 'en' : 'ar');
  }

  /** The text for `key` in the current language, else English, else the key itself; `{name}` placeholders are filled. */
  t(key: string, params?: Readonly<Record<string, string>>): string {
    const all = this.dictionaries();
    const text = all[this.lang()]?.[key] ?? all.en?.[key] ?? key;
    return params
      ? text.replace(/\{(\w+)\}/g, (match, name: string) => params[name] ?? match)
      : text;
  }

  private preferred(): Lang {
    let saved: string | null = null;
    try {
      saved = localStorage.getItem(STORAGE_KEY);
    } catch {
      saved = null;
    }

    if (saved === 'en' || saved === 'ar') {
      return saved;
    }

    return (this.document.defaultView?.navigator.language ?? 'en').toLowerCase().startsWith('ar')
      ? 'ar'
      : 'en';
  }

  private async load(lang: Lang): Promise<void> {
    if (this.dictionaries()[lang]) {
      return;
    }

    const dictionary = await firstValueFrom(this.http.get<Dictionary>(`/i18n/${lang}.json`));
    this.dictionaries.update((all) => ({ ...all, [lang]: dictionary }));
  }
}

/** `{{ 'nav.menus' | t }}`; impure so it follows language switches (the lookup is a map read). */
@Pipe({ name: 't', pure: false })
export class TranslatePipe implements PipeTransform {
  private readonly i18n = inject(I18n);

  transform(key: string, params?: Readonly<Record<string, string>>): string {
    return this.i18n.t(key, params);
  }
}
