/** Content text in the business's languages, keyed by BCP 47 tag (e.g. `en-US`, `ar-AE`). */
export type Localized = Readonly<Record<string, string>>;

/** Base language of a tag: `ar-AE` → `ar`. */
export function baseLanguage(tag: string): string {
  return tag.split('-')[0].toLowerCase();
}

/** Text direction of a content language. */
export function directionOf(tag: string): 'rtl' | 'ltr' {
  return ['ar', 'fa', 'he', 'ur'].includes(baseLanguage(tag)) ? 'rtl' : 'ltr';
}

/**
 * The text to show an admin: the content language matching the interface language if there is one,
 * else the business's default language, else any language that has text.
 */
export function pickText(
  text: Localized | null | undefined,
  uiLang: string,
  defaultLanguage: string,
): string {
  if (!text) {
    return '';
  }
  const match = Object.keys(text).find((tag) => baseLanguage(tag) === uiLang && text[tag]);
  return (
    (match && text[match]) || text[defaultLanguage] || Object.values(text).find((v) => !!v) || ''
  );
}

/** The content language used by `pickText`, so the text can carry the right `lang` and `dir`. */
export function pickLanguage(
  text: Localized | null | undefined,
  uiLang: string,
  defaultLanguage: string,
): string {
  if (!text) {
    return defaultLanguage;
  }
  const match = Object.keys(text).find((tag) => baseLanguage(tag) === uiLang && text[tag]);
  if (match) {
    return match;
  }
  if (text[defaultLanguage]) {
    return defaultLanguage;
  }
  return Object.keys(text).find((tag) => !!text[tag]) ?? defaultLanguage;
}

/** Display name of a content language in the interface language: `ar-AE` → "Arabic" / "العربية". */
export function languageName(tag: string, uiLang: string): string {
  try {
    return new Intl.DisplayNames([uiLang], { type: 'language' }).of(baseLanguage(tag)) ?? tag;
  } catch {
    return tag;
  }
}

/** Drops empty and whitespace-only values; trims the rest. */
export function compact(text: Record<string, string>): Record<string, string> {
  const result: Record<string, string> = {};
  for (const [tag, value] of Object.entries(text)) {
    const trimmed = (value ?? '').trim();
    if (trimmed) {
      result[tag] = trimmed;
    }
  }
  return result;
}

/** "Milk, Eggs and Fish" / "الحليب والبيض والسمك" in the interface language. */
export function formatList(items: readonly string[], uiLang: string): string {
  try {
    return new Intl.ListFormat(uiLang, { style: 'long', type: 'conjunction' }).format(items);
  } catch {
    return items.join(', ');
  }
}
