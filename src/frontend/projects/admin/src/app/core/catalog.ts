import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { BusinessStore } from './business';
import { Localized } from './localized';
import { Money } from './money';

export type CatalogStatus = 'active' | 'archived';

/** Market-pack settings for the catalog editor (GET /api/catalog/settings). */
export interface CatalogSettings {
  readonly marketPack: string;
  readonly currency: string;
  readonly currencyMinorUnits: number;
  readonly defaultLanguage: string;
  readonly supportedLanguages: readonly string[];
  readonly allergenScheme: { readonly key: string; readonly codes: readonly string[] };
  readonly dietaryCodes: readonly string[];
  readonly halalStatuses: readonly string[];
  /** Market rules not verified yet (legal item L3), in English; shown, never enforced silently. */
  readonly toVerify: readonly string[];
}

export interface Variant {
  readonly id: string | null;
  readonly name: Localized;
  readonly price: Money;
  readonly calories: number | null;
}

export interface CatalogItem {
  readonly id: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly price: Money | null;
  readonly variants: readonly Variant[];
  readonly modifierGroupIds: readonly string[];
  readonly allergens: readonly string[];
  readonly dietary: readonly string[];
  readonly containsPork: boolean | null;
  readonly containsAlcohol: boolean | null;
  readonly halalStatus: string | null;
  readonly calories: number | null;
  readonly imageAssetId: string | null;
  readonly status: CatalogStatus;
  readonly version: number;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly updatedBy: string | null;
}

/** Body of POST and PUT /api/catalog/items (PUT sends the version that was loaded). */
export interface ItemRequest {
  readonly name: Localized;
  readonly description: Localized;
  readonly price: Money | null;
  readonly variants: readonly {
    readonly id: string | null;
    readonly name: Localized;
    readonly price: Money;
    readonly calories: number | null;
  }[];
  readonly modifierGroupIds: readonly string[];
  readonly allergens: readonly string[];
  readonly dietary: readonly string[];
  readonly containsPork: boolean | null;
  readonly containsAlcohol: boolean | null;
  readonly halalStatus: string | null;
  readonly calories: number | null;
  readonly imageAssetId: string | null;
  readonly version: number | null;
}

export interface ItemPage {
  readonly items: readonly CatalogItem[];
  readonly nextCursor: string | null;
}

export interface ModifierOption {
  readonly id: string | null;
  readonly name: Localized;
  readonly priceDelta: Money;
}

export interface ModifierGroup {
  readonly id: string;
  readonly name: Localized;
  readonly options: readonly ModifierOption[];
  readonly minSelections: number;
  readonly maxSelections: number;
  readonly status: CatalogStatus;
  readonly version: number;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly updatedBy: string | null;
}

export interface ModifierGroupRequest {
  readonly name: Localized;
  readonly options: readonly ModifierOption[];
  readonly minSelections: number;
  readonly maxSelections: number;
  readonly version: number | null;
}

/** Field errors (400) keyed like the API: `name`, `price`, `variants[0].price`, `options[1].name` … */
export type FieldErrors = Readonly<Record<string, readonly string[]>>;

/** What a save returned: the saved entity, field errors, a version conflict (409) or another failure. */
export type SaveResult<T> =
  | { readonly kind: 'saved'; readonly value: T }
  | { readonly kind: 'invalid'; readonly errors: FieldErrors }
  | { readonly kind: 'conflict'; readonly currentVersion: number | null }
  | { readonly kind: 'not-found' }
  | { readonly kind: 'forbidden' }
  | { readonly kind: 'failed' };

const BASE = '/api/catalog';

/** Catalog API for the selected business (X-Tenant-Id is added by the API interceptor). */
@Injectable({ providedIn: 'root' })
export class CatalogApi {
  private readonly http = inject(HttpClient);
  private readonly businesses = inject(BusinessStore);
  private settingsCache: { businessId: string; settings: Promise<CatalogSettings> } | null = null;

  /** Market-pack settings, loaded once per selected business. */
  settings(): Promise<CatalogSettings> {
    const businessId = this.businesses.selectedId() ?? '';
    if (this.settingsCache?.businessId !== businessId) {
      const settings = firstValueFrom(this.http.get<CatalogSettings>(`${BASE}/settings`));
      settings.catch(() => (this.settingsCache = null));
      this.settingsCache = { businessId, settings };
    }
    return this.settingsCache.settings;
  }

  /**
   * One page of items by status, in name order. With `query`, only items whose name in any language
   * contains it, searched over the whole catalog by the API (doc 07 C9); a page may then hold fewer
   * items than `limit`, or none, and still have a cursor when part of the catalog is left to search.
   */
  listItems(
    status: CatalogStatus,
    cursor: string | null,
    limit = 50,
    query = '',
  ): Promise<ItemPage> {
    const params: Record<string, string> = { status, limit: String(limit) };
    if (cursor) {
      params['cursor'] = cursor;
    }
    if (query.trim()) {
      params['q'] = query.trim();
    }
    return firstValueFrom(this.http.get<ItemPage>(`${BASE}/items`, { params }));
  }

  getItem(id: string): Promise<CatalogItem> {
    return firstValueFrom(this.http.get<CatalogItem>(`${BASE}/items/${id}`));
  }

  createItem(request: ItemRequest): Promise<SaveResult<CatalogItem>> {
    return save(this.http.post<CatalogItem>(`${BASE}/items`, request));
  }

  updateItem(id: string, request: ItemRequest): Promise<SaveResult<CatalogItem>> {
    return save(this.http.put<CatalogItem>(`${BASE}/items/${id}`, request));
  }

  setItemStatus(
    id: string,
    status: CatalogStatus,
    version: number,
  ): Promise<SaveResult<CatalogItem>> {
    const action = status === 'archived' ? 'archive' : 'restore';
    return save(this.http.post<CatalogItem>(`${BASE}/items/${id}/${action}`, { version }));
  }

  listGroups(status: CatalogStatus): Promise<readonly ModifierGroup[]> {
    return firstValueFrom(
      this.http.get<ModifierGroup[]>(`${BASE}/modifier-groups`, { params: { status } }),
    );
  }

  getGroup(id: string): Promise<ModifierGroup> {
    return firstValueFrom(this.http.get<ModifierGroup>(`${BASE}/modifier-groups/${id}`));
  }

  createGroup(request: ModifierGroupRequest): Promise<SaveResult<ModifierGroup>> {
    return save(this.http.post<ModifierGroup>(`${BASE}/modifier-groups`, request));
  }

  updateGroup(id: string, request: ModifierGroupRequest): Promise<SaveResult<ModifierGroup>> {
    return save(this.http.put<ModifierGroup>(`${BASE}/modifier-groups/${id}`, request));
  }

  setGroupStatus(
    id: string,
    status: CatalogStatus,
    version: number,
  ): Promise<SaveResult<ModifierGroup>> {
    const action = status === 'archived' ? 'archive' : 'restore';
    return save(
      this.http.post<ModifierGroup>(`${BASE}/modifier-groups/${id}/${action}`, { version }),
    );
  }
}

async function save<T>(request: import('rxjs').Observable<T>): Promise<SaveResult<T>> {
  try {
    return { kind: 'saved', value: await firstValueFrom(request) };
  } catch (error) {
    return toSaveFailure(error);
  }
}

/** Maps an HTTP error from a catalog write to a result the editor can show. */
export function toSaveFailure<T>(error: unknown): SaveResult<T> {
  if (!(error instanceof HttpErrorResponse)) {
    return { kind: 'failed' };
  }
  switch (error.status) {
    case 400:
      return { kind: 'invalid', errors: (error.error?.errors as FieldErrors) ?? {} };
    case 403:
      return { kind: 'forbidden' };
    case 404:
      return { kind: 'not-found' };
    case 409:
      return {
        kind: 'conflict',
        currentVersion:
          typeof error.error?.currentVersion === 'number' ? error.error.currentVersion : null,
      };
    default:
      return { kind: 'failed' };
  }
}
