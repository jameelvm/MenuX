import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import type { Location } from './locations';
import { SaveResult, toSaveFailure } from './catalog';
import { Localized } from './localized';
import { Money } from './money';

export type MenuStatus = 'draft' | 'archived';
export type Weekday = 'mon' | 'tue' | 'wed' | 'thu' | 'fri' | 'sat' | 'sun';
export const WEEKDAYS: readonly Weekday[] = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];

export interface MenuSummary {
  readonly id: string;
  readonly name: Localized;
  readonly status: MenuStatus;
  readonly locationIds: readonly string[];
  readonly hasUnpublishedChanges: boolean;
  readonly draftVersion: number;
  readonly updatedAt: string;
}

export interface Placement {
  readonly itemId: string;
  readonly priceOverride: Money | null;
  readonly hidden: boolean;
  readonly soldOut: boolean;
}

export interface Section {
  readonly id: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly hidden: boolean;
  readonly items: readonly Placement[];
}

export interface WeeklyWindow {
  readonly day: Weekday;
  readonly start: string;
  readonly end: string;
}

export interface TimeWindow {
  readonly start: string;
  readonly end: string;
}

export interface DateOverride {
  readonly from: string;
  readonly to: string;
  readonly closed: boolean;
  readonly windows: readonly TimeWindow[];
}

/** FR-MENU-06 with the D4-6 rules (location time zone, overnight windows, overrides replace weekly). */
export interface Schedule {
  readonly weekly: readonly WeeklyWindow[];
  readonly dateOverrides: readonly DateOverride[];
}

/** A design by its approved names (FR-MENU-13); colours, fonts and layout belong to the design itself. */
export interface DesignChoice {
  readonly template: string;
  readonly options: Readonly<Record<string, string>>;
  /** The font combination; null: the design's own fonts, as in menus from before there was a choice. */
  readonly typography: string | null;
}

/** A font combination of a design; guests get its fonts, for English and Arabic, from the guest app. */
export interface DesignTypography {
  readonly key: string;
  readonly version: number;
  /** The design's own fonts. */
  readonly isOwn: boolean;
}

/** An approved design (`GET /api/menus/designs`). The `palette` option names one of `palettes`. */
export interface DesignTemplate {
  readonly template: string;
  readonly version: number;
  readonly kind: string;
  readonly palettes: readonly {
    readonly key: string;
    readonly colors: Readonly<Record<string, string>>;
  }[];
  /** The first value is the default. */
  readonly options: readonly { readonly key: string; readonly values: readonly string[] }[];
  /** The first is the default for a new choice. */
  readonly typographies: readonly DesignTypography[];
  /** False: withdrawn; only a menu saved with it may still choose it. */
  readonly offered: boolean;
}

/** The design a draft was saved with, as a choice. */
export function savedChoice({ design }: MenuDraft): DesignChoice | null {
  return (
    design && {
      template: design.template,
      options: design.options,
      typography: design.typography?.key ?? null,
    }
  );
}

/** The whole draft of a menu; every change returns it again with a new `draftVersion`. */
export interface MenuDraft {
  readonly id: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly status: MenuStatus;
  readonly locationIds: readonly string[];
  readonly schedule: Schedule | null;
  /** null: the standard MenuX look. */
  readonly design:
    | (Omit<DesignChoice, 'typography'> & {
        readonly version: number;
        readonly typography: { readonly key: string; readonly version: number } | null;
      })
    | null;
  readonly hasUnpublishedChanges: boolean;
  readonly draftVersion: number;
  readonly sections: readonly Section[];
  readonly updatedAt: string;
}

/** Where a catalog item is placed (GET /api/menus/placements?itemId=). */
export interface ItemPlacement {
  readonly menuId: string;
  readonly menuName: Localized;
  readonly menuStatus: MenuStatus;
  readonly sectionId: string;
  readonly sectionName: Localized;
  readonly priceOverride: Money | null;
  readonly hidden: boolean;
  readonly soldOut: boolean;
}

export type { Location } from './locations';

export type MenuResult =
  | SaveResult<MenuDraft>
  /** Archiving is refused: the menu is live, or a publishing job is running (D6-6). */
  | { readonly kind: 'menu-live' }
  | { readonly kind: 'publishing' };

const BASE = '/api/menus';

/**
 * Menu authoring API (week 4 slice 1). Changes send the `draftVersion` that was loaded; a stale one returns
 * 409 (T9 option A) and the editor offers the latest version.
 */
@Injectable({ providedIn: 'root' })
export class MenusApi {
  private readonly http = inject(HttpClient);

  async list(status: MenuStatus): Promise<readonly MenuSummary[]> {
    const response = await firstValueFrom(
      this.http.get<{ menus: MenuSummary[] }>(BASE, { params: { status } }),
    );
    return response.menus;
  }

  get(id: string): Promise<MenuDraft> {
    return firstValueFrom(this.http.get<MenuDraft>(`${BASE}/${id}`));
  }

  async placementsOf(itemId: string): Promise<readonly ItemPlacement[]> {
    const response = await firstValueFrom(
      this.http.get<{ placements: ItemPlacement[] }>(`${BASE}/placements`, { params: { itemId } }),
    );
    return response.placements;
  }

  async locations(): Promise<readonly Location[]> {
    return firstValueFrom(this.http.get<Location[]>('/api/locations'));
  }

  create(name: Localized, description: Localized): Promise<MenuResult> {
    return run(this.http.post<MenuDraft>(BASE, { name, description }));
  }

  updateHeader(
    id: string,
    name: Localized,
    description: Localized,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(this.http.put<MenuDraft>(`${BASE}/${id}`, { name, description, draftVersion }));
  }

  setLocations(
    id: string,
    locationIds: readonly string[],
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(this.http.put<MenuDraft>(`${BASE}/${id}/locations`, { locationIds, draftVersion }));
  }

  setSchedule(id: string, schedule: Schedule | null, draftVersion: number): Promise<MenuResult> {
    return run(this.http.put<MenuDraft>(`${BASE}/${id}/schedule`, { schedule, draftVersion }));
  }

  setDesign(id: string, design: DesignChoice | null, draftVersion: number): Promise<MenuResult> {
    return run(this.http.put<MenuDraft>(`${BASE}/${id}/design`, { design, draftVersion }));
  }

  async designs(): Promise<readonly DesignTemplate[]> {
    const response = await firstValueFrom(
      this.http.get<{ designs: DesignTemplate[] }>(`${BASE}/designs`),
    );
    return response.designs;
  }

  setStatus(id: string, status: MenuStatus, draftVersion: number): Promise<MenuResult> {
    const action = status === 'archived' ? 'archive' : 'restore';
    return run(this.http.post<MenuDraft>(`${BASE}/${id}/${action}`, { draftVersion }));
  }

  addSection(id: string, name: Localized, draftVersion: number): Promise<MenuResult> {
    return run(this.http.post<MenuDraft>(`${BASE}/${id}/sections`, { name, draftVersion }));
  }

  updateSection(
    id: string,
    sectionId: string,
    section: { name: Localized; description: Localized; hidden: boolean },
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.put<MenuDraft>(`${BASE}/${id}/sections/${sectionId}`, { ...section, draftVersion }),
    );
  }

  removeSection(id: string, sectionId: string, draftVersion: number): Promise<MenuResult> {
    return run(
      this.http.delete<MenuDraft>(`${BASE}/${id}/sections/${sectionId}`, {
        params: { draftVersion: String(draftVersion) },
      }),
    );
  }

  /** Moves a section after `afterSectionId`, or to the top when it is null. */
  moveSection(
    id: string,
    sectionId: string,
    afterSectionId: string | null,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.post<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/move`, {
        afterSectionId,
        draftVersion,
      }),
    );
  }

  addItem(
    id: string,
    sectionId: string,
    itemId: string,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.post<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/items`, {
        itemId,
        draftVersion,
      }),
    );
  }

  updateItem(
    id: string,
    sectionId: string,
    itemId: string,
    settings: { priceOverride: Money | null; hidden: boolean },
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.put<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/items/${itemId}`, {
        ...settings,
        draftVersion,
      }),
    );
  }

  removeItem(
    id: string,
    sectionId: string,
    itemId: string,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.delete<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/items/${itemId}`, {
        params: { draftVersion: String(draftVersion) },
      }),
    );
  }

  /** Moves an item after `afterItemId` in `toSectionId` (its own section when null), or to the top. */
  moveItem(
    id: string,
    sectionId: string,
    itemId: string,
    toSectionId: string | null,
    afterItemId: string | null,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.post<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/items/${itemId}/move`, {
        toSectionId,
        afterItemId,
        draftVersion,
      }),
    );
  }

  setSoldOut(
    id: string,
    sectionId: string,
    itemId: string,
    soldOut: boolean,
    draftVersion: number,
  ): Promise<MenuResult> {
    return run(
      this.http.put<MenuDraft>(`${BASE}/${id}/sections/${sectionId}/items/${itemId}/sold-out`, {
        soldOut,
        draftVersion,
      }),
    );
  }
}

async function run(request: Observable<MenuDraft>): Promise<MenuResult> {
  try {
    return { kind: 'saved', value: await firstValueFrom(request) };
  } catch (error) {
    if (error instanceof HttpErrorResponse && error.status === 409) {
      switch (error.error?.code) {
        case 'menu_live':
          return { kind: 'menu-live' };
        case 'publishing_in_progress':
          return { kind: 'publishing' };
      }
    }
    return toSaveFailure(error);
  }
}
