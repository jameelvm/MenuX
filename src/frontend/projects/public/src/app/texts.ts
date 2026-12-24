import { DOCUMENT, Injectable, computed, effect, inject, signal } from '@angular/core';
import { GuestFiles, Localized } from './guest-files';
import { Hours } from './schedule';

type UiLanguage = 'en' | 'ar';
type Dictionary = Readonly<Record<string, string>>;

/** Shown when even the dictionary can't be loaded, so a guest without a connection reads a sentence, not a key. */
const BUILT_IN: Readonly<Record<UiLanguage, Dictionary>> = {
  en: {
    loading: 'Loading the menu…',
    retry: 'Try again',
    'problem.title': "The menu couldn't be loaded",
    'problem.text': 'Check your internet connection, then try again.',
  },
  ar: {
    loading: 'جارٍ تحميل القائمة…',
    retry: 'حاول مرة أخرى',
    'problem.title': 'تعذّر تحميل القائمة',
    'problem.text': 'تحقق من اتصالك بالإنترنت، ثم حاول مرة أخرى.',
  },
};

const DAY = 86_400_000;
const STORAGE_KEY = 'menux.guest.lang';
const RIGHT_TO_LEFT = ['ar', 'fa', 'he', 'ur'];
const base = (tag: string) => tag.split('-')[0].toLowerCase();

/**
 * The page language and its texts. The page's own words come from `/i18n/{en|ar}.json` (one build for both, D7-5), the
 * menu's words from the files.
 */
@Injectable({ providedIn: 'root' })
export class Texts {
  private readonly files = inject(GuestFiles);
  private readonly document = inject(DOCUMENT);
  private readonly dictionaries = signal<Partial<Record<UiLanguage, Dictionary>>>({});

  /** Until the restaurant's files are read: the phone's language. */
  readonly language = signal(
    base(this.document.defaultView?.navigator.language ?? 'en') === 'ar' ? 'ar' : 'en',
  );
  readonly arabic = computed(() => base(this.language()) === 'ar');
  private readonly ui = computed<UiLanguage>(() => (this.arabic() ? 'ar' : 'en'));

  constructor() {
    effect(() => {
      const root = this.document.documentElement;
      root.lang = this.language();
      root.dir = RIGHT_TO_LEFT.includes(base(this.language())) ? 'rtl' : 'ltr';
    });
  }

  /**
   * Loads the dictionary for a language; false when that failed. A failure isn't an error of its own: the built-in
   * texts cover the page that is shown without a connection.
   */
  async load(tag = this.language()): Promise<boolean> {
    const ui = base(tag) === 'ar' ? 'ar' : 'en';
    if (this.dictionaries()[ui]) {
      return true;
    }
    try {
      const dictionary = await this.files.read<Dictionary>(`i18n/${ui}.json`);
      if (dictionary) {
        this.dictionaries.update((all) => ({ ...all, [ui]: dictionary }));
      }
      return !!dictionary;
    } catch {
      return false;
    }
  }

  /** The guest's choice, remembered on this phone. Without its words the page stays in the language it has. */
  async choose(tag: string): Promise<void> {
    if (await this.load(tag)) {
      this.language.set(tag);
      try {
        localStorage.setItem(STORAGE_KEY, tag);
      } catch {
        // Some in-app browsers block storage: the choice lasts for this page only.
      }
    }
  }

  /** The language to start with: the guest's earlier choice if this restaurant offers it, else the restaurant's. */
  start(offered: readonly string[], fallback: string | undefined): void {
    let saved: string | null = null;
    try {
      saved = localStorage.getItem(STORAGE_KEY);
    } catch {
      // Storage is blocked.
    }
    this.language.set((saved && offered.includes(saved) && saved) || fallback || this.language());
  }

  /** A language in its own words: "English", "العربية". */
  nameOf(tag: string): string {
    try {
      return new Intl.DisplayNames([tag], { type: 'language' }).of(base(tag)) ?? tag;
    } catch {
      return tag;
    }
  }

  get loaded(): boolean {
    return !!this.dictionaries()[this.ui()];
  }

  t(key: string, params: Readonly<Record<string, string | number>> = {}): string {
    const text = this.dictionaries()[this.ui()]?.[key] ?? BUILT_IN[this.ui()][key] ?? key;
    return text.replace(/\{(\w+)\}/g, (match, name: string) => String(params[name] ?? match));
  }

  /** The name of an allergen or dietary code. A code without a name is shown as it is: an allergen is never left out. */
  code(kind: 'allergen' | 'dietary', code: string): string {
    const key = `${kind}.${code}`;
    const name = this.t(key);
    return name === key ? code.replaceAll('_', ' ') : name;
  }

  /** Items in one line: "Milk, Eggs". */
  list(items: readonly string[]): string {
    return items.join(this.arabic() ? '، ' : ', ');
  }

  /** "Open now, until 3:00 PM", or "Closed now". */
  openText(hours: Hours): string {
    if (!hours.open) {
      return this.t('hours.closed');
    }
    return hours.until
      ? this.t('hours.openUntil', { time: this.format(hours.until, { timeStyle: 'short' }) })
      : this.t('hours.open');
  }

  /** "Opens tomorrow at 11:00 AM", or "" when it is open or no opening is planned. */
  opensText(hours: Hours): string {
    if (hours.next === null) {
      return '';
    }
    const days = Math.floor(hours.next / DAY) - Math.floor(hours.now / DAY);
    const time = this.format(hours.next, { timeStyle: 'short' });
    if (days < 2) {
      return this.t(days ? 'opens.tomorrow' : 'opens.today', { time });
    }
    const day: Intl.DateTimeFormatOptions =
      days < 7 ? { weekday: 'long' } : { month: 'long', day: 'numeric' };
    return this.t('opens.day', { day: this.format(hours.next, day), time });
  }

  /** The location's clock is written as UTC (schedule.ts). Latin digits, as for prices. */
  private format(time: number, options: Intl.DateTimeFormatOptions): string {
    return new Intl.DateTimeFormat(`${this.language()}-u-nu-latn`, {
      ...options,
      timeZone: 'UTC',
    }).format(time);
  }

  /** The menu's text in the page language, else in any language it was written in: a dish is never nameless. */
  of(text: Localized | null | undefined): string {
    if (!text) {
      return '';
    }
    const language = this.language();
    const similar = Object.keys(text).find((tag) => base(tag) === base(language) && text[tag]);
    return (
      text[language] ||
      (similar && text[similar]) ||
      Object.values(text).find((value) => !!value) ||
      ''
    );
  }
}
