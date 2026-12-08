import { ComboGroup, ComboOption } from '../../shared/combobox';
import { ClientError } from '../catalog/item-form';
import {
  CreateLocationRequest,
  LOCATION_TYPES,
  Location,
  UpdateLocationRequest,
} from '../../core/locations';

/** Editable location fields. `type` is '' (not set), one of LOCATION_TYPES, or an unknown stored value. */
export interface LocationForm {
  name: string;
  slug: string;
  type: string;
  timezone: string;
}

export const MAX_LOCATION_NAME = 100;
/** Mirrors the API (TenancyEndpoints.SlugPattern): 3–50 characters, a-z, 0-9 and inner hyphens. */
export const SLUG_PATTERN = /^[a-z0-9](?:[a-z0-9-]{1,48})[a-z0-9]$/;

/** A Latin slug proposed from the name; empty for names without Latin letters or digits (e.g. Arabic). */
export function suggestSlug(name: string): string {
  return name
    .normalize('NFKD')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 50)
    .replace(/-+$/, '');
}

/** IANA zone names known to this browser (zones with a region, as the API requires a '/'). */
export function timeZones(): readonly string[] {
  const intl = Intl as unknown as { supportedValuesOf?: (key: string) => string[] };
  return (intl.supportedValuesOf?.('timeZone') ?? []).filter((z) => z.includes('/'));
}

/** The browser's own time zone: only a starting point, not assumed to be the location's zone. */
export function browserTimeZone(): string {
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  return zone?.includes('/') ? zone : '';
}

export function isKnownType(type: string | null): boolean {
  return !type || (LOCATION_TYPES as readonly string[]).includes(type);
}

export function toLocationForm(location: Location | null, defaultZone: string): LocationForm {
  return location
    ? {
        name: location.name,
        slug: location.slug,
        type: location.locationType ?? '',
        timezone: location.timezone,
      }
    : { name: '', slug: '', type: '', timezone: defaultZone };
}

/**
 * Client checks that mirror the API's rules, so the person gets an answer before saving. `zones` is the
 * browser's list; an unchanged stored zone is accepted even if this browser doesn't list it. The API
 * stays the authority (it also checks the zone against its own time-zone database).
 */
export function validateLocation(
  form: LocationForm,
  creating: boolean,
  zones: readonly string[],
  storedZone: string | null,
): Record<string, ClientError> {
  const errors: Record<string, ClientError> = {};
  const name = form.name.trim();
  if (name.length < 1 || name.length > MAX_LOCATION_NAME) {
    errors['name'] = { key: 'locations.error.name', params: { max: String(MAX_LOCATION_NAME) } };
  }
  if (creating && !SLUG_PATTERN.test(form.slug.trim())) {
    errors['slug'] = { key: 'locations.error.slug' };
  }
  const zone = form.timezone.trim();
  const listed = zones.length === 0 || zones.includes(zone) || zone === storedZone;
  if (!zone.includes('/') || !listed) {
    errors['timezone'] = { key: 'locations.error.timezone' };
  }
  return errors;
}

export function toCreateRequest(form: LocationForm): CreateLocationRequest {
  return {
    slug: form.slug.trim(),
    name: form.name.trim(),
    locationType: form.type || null,
    timezone: form.timezone.trim(),
  };
}

/** Sends the type as stored when it wasn't changed, so unknown values are never replaced silently. */
export function toUpdateRequest(form: LocationForm): UpdateLocationRequest {
  return { name: form.name.trim(), locationType: form.type, timezone: form.timezone.trim() };
}

/** "UTC+04:00" style offset of a zone at the given moment (DST-dependent), or '' if unknown. */
export function utcOffset(zone: string, at: Date): string {
  try {
    const part = new Intl.DateTimeFormat('en-US', { timeZone: zone, timeZoneName: 'longOffset' })
      .formatToParts(at)
      .find((p) => p.type === 'timeZoneName')?.value;
    if (!part) {
      return '';
    }
    // "GMT", "GMT+04:00", "GMT-03:30"; typographic minus for display.
    const offset = part === 'GMT' ? '+00:00' : part.slice(3);
    return `UTC${offset.replace('-', '−')}`;
  } catch {
    return '';
  }
}

/** Combobox options for zones: label = IANA name, detail = current UTC offset, keywords = city words. */
export function zoneOptions(zones: readonly string[], at: Date): ComboOption[] {
  return zones.map((zone) => {
    const offset = utcOffset(zone, at);
    return {
      value: zone,
      label: zone,
      detail: offset,
      keywords: `${zone.split('/').at(-1)} ${offset.replace('−', '-')} ${offset.replace('UTC', 'GMT').replace('−', '-')}`,
    };
  });
}

/**
 * "Suggested" first (this browser's zone, zones already used by the business's other locations, and the
 * stored zone), then every zone. A stored zone this browser doesn't list is still offered, so it can stay.
 */
export function zoneGroups(
  all: readonly ComboOption[],
  suggested: readonly string[],
  stored: string | null,
  at: Date,
): ComboGroup[] {
  const byValue = new Map(all.map((o) => [o.value, o]));
  const extra = stored && !byValue.has(stored) ? zoneOptions([stored], at) : [];
  extra.forEach((o) => byValue.set(o.value, o));
  const picks = [...new Set(suggested.filter((z) => z))]
    .map((z) => byValue.get(z))
    .filter((o): o is ComboOption => !!o);
  return [
    { labelKey: 'locations.zonesSuggested', options: picks },
    { labelKey: 'locations.zonesAll', options: [...extra, ...all] },
  ];
}
