import { I18n } from '../../core/i18n';

export function formatDateTime(iso: string, lang: string): string {
  return new Intl.DateTimeFormat(lang, { dateStyle: 'medium', timeStyle: 'short' }).format(
    new Date(iso),
  );
}

/** Keeps a name's own direction inside a sentence (Unicode isolates). */
export function isolate(name: string): string {
  return `\u2068${name}\u2069`;
}

/** "Downtown, Harbor, and 4 more"; a menu can have 90 locations. */
export function locationList(
  ids: readonly string[],
  nameOf: (id: string) => string,
  max: number,
  i18n: I18n,
): string {
  if (ids.length === 0) {
    return i18n.t('history.noLocations');
  }
  const names = ids.slice(0, max).map((id) => isolate(nameOf(id)));
  const rest = ids.length - names.length;
  if (rest > 0) {
    names.push(i18n.t('history.moreLocations', { count: String(rest) }));
  }
  return new Intl.ListFormat(i18n.lang(), { type: 'conjunction' }).format(names);
}
