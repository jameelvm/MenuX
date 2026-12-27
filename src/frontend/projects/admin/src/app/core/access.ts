import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';

/** The permissions the screens ask about; the full list is the API's. */
export type Permission =
  | 'tenant.delete'
  | 'tenant.export'
  | 'member.manage'
  | 'location.manage'
  | 'catalog.edit'
  | 'menu.edit'
  | 'menu.publish'
  | 'item.sold_out'
  | 'qr.manage';

/** What the signed-in person has in the selected business. No `locations` = the whole business. */
export interface AccessInfo {
  readonly roles: readonly string[];
  readonly permissions: readonly string[];
  readonly locations: readonly { readonly id: string; readonly name: string }[];
}

/**
 * Hides what a person's role can't do. This is only for a clear screen: the API checks every request again. If the
 * access couldn't be read, everything is shown and the API answers.
 */
@Injectable({ providedIn: 'root' })
export class Access {
  private readonly http = inject(HttpClient);

  /** Kept up to date by the business store. */
  readonly info = signal<AccessInfo | null>(null);
  /** True for someone who isn't limited to some locations. */
  readonly everywhere = computed(() => !this.info()?.locations.length);

  can(permission: Permission): boolean {
    return this.info()?.permissions.includes(permission) ?? true;
  }

  /** For things that concern the whole business, such as deleting it or adding a menu. */
  canEverywhere(permission: Permission): boolean {
    return this.can(permission) && this.everywhere();
  }

  /** As the API (D5-8): someone limited to some locations changes only what belongs to those and no others. */
  canAt(permission: Permission, locationIds: readonly string[]): boolean {
    const own = this.info()?.locations ?? [];
    return (
      this.can(permission) &&
      (own.length === 0 ||
        (locationIds.length > 0 && locationIds.every((id) => own.some((l) => l.id === id))))
    );
  }

  /** The access in the selected business, or null if it can't be read. */
  async read(): Promise<AccessInfo | null> {
    try {
      return await firstValueFrom(this.http.get<AccessInfo>('/api/tenant/access'));
    } catch {
      return null;
    }
  }
}
