import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import { SaveResult, toSaveFailure } from './catalog';
import { Localized } from './localized';

/** A location (outlet) of the selected business, as `GET /api/locations` returns it. */
export interface Location {
  readonly id: string;
  readonly slug: string;
  readonly name: string;
  /** Free text in the API; the admin offers {@link LOCATION_TYPES} but keeps any other stored value. */
  readonly locationType: string | null;
  readonly timezone: string;
  readonly currency: string;
  readonly status: LocationStatus;
  readonly priceDisplay: PriceDisplay;
}

/** What guests read about prices here (D7-9). `taxInclusive` null: not chosen yet, so guests see no tax statement. */
export interface PriceDisplay {
  readonly taxInclusive: boolean | null;
  readonly priceNote: Localized | null;
}

export type LocationStatus = 'active' | 'inactive';

/** UI options for the location type (product owner, 2026-12-07, doc 13 D4-8); the API accepts any text. */
export const LOCATION_TYPES = ['restaurant', 'hotel', 'cafe', 'shop', 'other'] as const;

export interface CreateLocationRequest {
  readonly slug: string;
  readonly name: string;
  readonly locationType: string | null;
  readonly timezone: string;
  readonly priceDisplay: PriceDisplay;
}

/** Only the fields sent change; `locationType: ''` clears the type. Slug and currency can't change. */
export interface UpdateLocationRequest {
  readonly name: string;
  readonly locationType: string;
  readonly timezone: string;
  /** Replaces the whole setting. */
  readonly priceDisplay: PriceDisplay;
}

export type LocationResult = SaveResult<Location>;

const BASE = '/api/locations';

/**
 * Locations API (week 2) for the selected business. Listing is open to every member and limited to the
 * member's locations; creating and editing need `location.manage` (403 otherwise); a location outside the
 * member's access answers 404. Locations are never deleted: they are deactivated and can be reactivated.
 */
@Injectable({ providedIn: 'root' })
export class LocationsApi {
  private readonly http = inject(HttpClient);

  list(): Promise<readonly Location[]> {
    return firstValueFrom(this.http.get<Location[]>(BASE));
  }

  /** The location, or null when it doesn't exist or is outside the member's access (404). */
  async get(id: string): Promise<Location | null> {
    const result = await run(this.http.get<Location>(`${BASE}/${id}`));
    if (result.kind === 'saved') {
      return result.value;
    }
    if (result.kind === 'not-found') {
      return null;
    }
    throw new Error(`Location ${id} could not be loaded (${result.kind}).`);
  }

  /** Currency is not sent: the API uses the business currency (one currency per business). */
  create(request: CreateLocationRequest): Promise<LocationResult> {
    return run(this.http.post<Location>(BASE, request));
  }

  update(id: string, request: UpdateLocationRequest): Promise<LocationResult> {
    return run(this.http.put<Location>(`${BASE}/${id}`, request));
  }

  setStatus(id: string, status: LocationStatus): Promise<LocationResult> {
    return run(this.http.put<Location>(`${BASE}/${id}`, { status }));
  }
}

async function run(request: Observable<Location>): Promise<LocationResult> {
  try {
    return { kind: 'saved', value: await firstValueFrom(request) };
  } catch (error) {
    return toSaveFailure(error);
  }
}
