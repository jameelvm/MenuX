const UNITS = ['kilobyte', 'megabyte', 'gigabyte'] as const;

/** "840 kB", "12.4 MB"; never less than 1 kB. */
export function formatSize(bytes: number, lang: string): string {
  let value = Math.max(bytes / 1000, 1);
  let unit = 0;
  while (value >= 1000 && unit < UNITS.length - 1) {
    value /= 1000;
    unit++;
  }
  return new Intl.NumberFormat(lang, {
    style: 'unit',
    unit: UNITS[unit],
    maximumFractionDigits: unit === 0 ? 0 : 1,
  }).format(value);
}
