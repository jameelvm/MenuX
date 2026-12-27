import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Access } from './access';
import { withoutBusiness } from './http-context';

export interface BusinessSummary {
  readonly id: string;
  readonly slug: string;
  readonly displayName: string;
  readonly status: string;
}

export interface BusinessProfile {
  readonly id: string;
  readonly slug: string;
  readonly displayName: string;
  readonly businessType: string;
  readonly countryCode: string;
  readonly defaultCurrency: string;
  readonly defaultLanguage: string;
  readonly supportedLanguages: readonly string[];
  readonly marketPack: string;
  readonly status: string;
  /** Independent of a deletion (D8-4): `status` can be `pending_deletion` while this is true. */
  readonly suspended: boolean;
  readonly deletion: { readonly requestedAt: string; readonly eraseAfter: string } | null;
}

export interface CreateBusinessRequest {
  readonly displayName: string;
  readonly slug: string;
  readonly businessType: string;
  readonly countryCode: string;
}

const STORAGE_KEY = 'menux.admin.business';

/**
 * Business (tenant) selection. The selected ID is only a hint for which `X-Tenant-Id` to send: the API
 * verifies the membership on every call and answers 404 for a business the user can't access.
 */
@Injectable({ providedIn: 'root' })
export class BusinessStore {
  private readonly http = inject(HttpClient);
  private readonly access = inject(Access);

  readonly selectedId = signal<string | null>(readStored());
  readonly businesses = signal<readonly BusinessSummary[] | null>(null);
  readonly current = signal<BusinessProfile | null>(null);
  /** Set when the remembered business is no longer accessible, so the picker can say so. */
  readonly lostAccess = signal(false);
  readonly hasCurrent = computed(
    () => this.current() !== null && this.current()?.id === this.selectedId(),
  );

  async loadBusinesses(): Promise<readonly BusinessSummary[]> {
    const list = await firstValueFrom(
      this.http.get<BusinessSummary[]>('/api/me/tenants', { context: withoutBusiness() }),
    );
    this.businesses.set(list);
    return list;
  }

  /** Selects a business and loads its profile; false (and nothing selected) if it isn't accessible. */
  async select(id: string): Promise<boolean> {
    this.setSelected(id);
    try {
      const [profile, access] = await Promise.all([
        firstValueFrom(this.http.get<BusinessProfile>('/api/tenant')),
        this.access.read(),
      ]);
      this.access.info.set(access);
      this.current.set(profile);
      this.lostAccess.set(false);
      return true;
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && (error.status === 404 || error.status === 403)) {
        this.clear();
        this.lostAccess.set(true);
        return false;
      }

      throw error;
    }
  }

  /**
   * True once a business is selected and loaded: the remembered one if it is still listed, otherwise the
   * only one if the user belongs to exactly one business. Otherwise the user picks.
   */
  async ensureSelected(): Promise<boolean> {
    if (this.hasCurrent()) {
      return true;
    }

    const list = this.businesses() ?? (await this.loadBusinesses());
    const remembered = this.selectedId();
    if (remembered && list.some((b) => b.id === remembered)) {
      return this.select(remembered);
    }

    if (remembered) {
      this.clear();
      this.lostAccess.set(true);
    }

    return list.length === 1 ? this.select(list[0].id) : false;
  }

  async create(request: CreateBusinessRequest): Promise<BusinessProfile> {
    const created = await firstValueFrom(
      this.http.post<BusinessProfile>('/api/tenants', request, { context: withoutBusiness() }),
    );
    await this.loadBusinesses();
    await this.select(created.id);
    return created;
  }

  /** Takes over the profile the API returned after a change, also in the business list. */
  changed(profile: BusinessProfile): void {
    if (profile.id !== this.selectedId()) {
      return;
    }
    this.current.set(profile);
    this.businesses.update(
      (list) =>
        list?.map((b) =>
          b.id === profile.id
            ? { ...b, displayName: profile.displayName, status: profile.status }
            : b,
        ) ?? null,
    );
  }

  /** Reads the profile and the person's own access again; if that fails, the ones on screen stay. */
  async refresh(): Promise<void> {
    const id = this.selectedId();
    try {
      const [profile, access] = await Promise.all([
        firstValueFrom(this.http.get<BusinessProfile>('/api/tenant')),
        this.access.read(),
      ]);
      if (access && id === this.selectedId()) {
        this.access.info.set(access);
      }
      this.changed(profile);
    } catch {
      // Every change is checked by the API anyway.
    }
  }

  clear(): void {
    this.setSelected(null);
    this.current.set(null);
    this.access.info.set(null);
  }

  private setSelected(id: string | null): void {
    this.selectedId.set(id);
    try {
      if (id) {
        localStorage.setItem(STORAGE_KEY, id);
      } else {
        localStorage.removeItem(STORAGE_KEY);
      }
    } catch {
      // Storage unavailable: the selection lasts for this page only.
    }
  }
}

function readStored(): string | null {
  try {
    return localStorage.getItem(STORAGE_KEY);
  } catch {
    return null;
  }
}
