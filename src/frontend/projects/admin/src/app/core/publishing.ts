import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Localized } from './localized';
import { Money } from './money';
import type { DesignChoice } from './menus';

export type PublicationStatus = 'NOT_PUBLISHED' | 'LIVE' | 'UNPUBLISHED';

/** What is published now (GET /api/menus/{id}/publication); `activeJobId` while a job holds the menu. */
export interface Publication {
  readonly menuId: string;
  readonly status: PublicationStatus;
  readonly publishNumber: number | null;
  /** The draft version the published version was made from. */
  readonly sourceDraftVersion: number | null;
  readonly locationIds: readonly string[];
  readonly publishedAt: string | null;
  /** User ID; `MembersApi.nameOf` gives the name. */
  readonly publishedBy: string | null;
  readonly activeJobId: string | null;
  /** Grows with every change of what is live; a rollback or unpublish sends the one the person saw (D6-1). */
  readonly pointerRevision: number | null;
  /** The older version this one restored. */
  readonly rolledBackTo: number | null;
}

/**
 * The draft in the published file formats (GET /api/menus/{id}/preview), passed on to the guest page in the preview
 * frame. Only the parts this app reads itself are typed. `problems` would block a publish.
 */
export interface MenuPreview {
  readonly tenantId: string;
  readonly snapshotKey: string;
  readonly manifest: unknown;
  readonly snapshot: {
    readonly design?: { readonly kind: string };
    readonly name: Localized;
    readonly sections: readonly {
      readonly items: readonly {
        readonly name: Localized;
        readonly price: Money | null;
        readonly image: { readonly assetId: string } | null;
      }[];
    }[];
  };
  readonly problems: readonly {
    readonly code: string;
    readonly message: string;
    readonly itemName?: string | null;
  }[];
}

/** One entry of the version history (GET /api/menus/{id}/versions). */
export interface PublishedVersion {
  readonly publishNumber: number;
  readonly locationIds: readonly string[];
  readonly itemCount: number;
  readonly publishedAt: string;
  readonly publishedBy: string;
  readonly rolledBackTo: number | null;
  /** Holds a menu price on an item with sizes (D7-8): guests would see the size prices. */
  readonly hasPriceConflict: boolean;
  /** False once an old version was cleaned up (D5-5): only its entry is left. */
  readonly canBeRestored: boolean;
}

export interface VersionPage {
  readonly versions: readonly PublishedVersion[];
  readonly nextCursor: string | null;
}

export type PublishJobType = 'PUBLISH' | 'ROLLBACK' | 'UNPUBLISH';

export type PublishJobStatus =
  'REQUESTED' | 'BUILDING' | 'COMMITTED' | 'LIVE' | 'UNCHANGED' | 'SUPERSEDED' | 'FAILED';

export interface PublishProblem {
  readonly code: string;
  /** English only; screens translate by `code`. */
  readonly message: string;
  readonly itemId: string | null;
  readonly locationId: string | null;
  /** From a restored version: the item may have another name by now, or be gone. */
  readonly itemName?: Localized | null;
}

export interface PublishJob {
  readonly jobId: string;
  readonly menuId: string;
  readonly type: PublishJobType;
  readonly status: PublishJobStatus;
  readonly draftVersion: number | null;
  readonly publishNumber: number | null;
  readonly errors: readonly PublishProblem[];
}

/** Why a request was refused; nothing was changed in any of these cases. */
export type PublishRefusal =
  | 'conflict'
  | 'forbidden'
  | 'not-active'
  | 'not-found'
  | 'rejected'
  | 'key-reused'
  | 'busy'
  | 'publication-changed'
  | 'not-live'
  | 'already-live'
  | 'being-archived'
  | 'version-not-found';

export type PublishRequestResult =
  | { readonly kind: 'started'; readonly job: PublishJob }
  /** Another job of this menu is running; this request was not queued. */
  | { readonly kind: 'in-progress'; readonly activeJobId: string }
  | { readonly kind: PublishRefusal }
  /** No usable answer: the request may have arrived, so it must be repeated with the same key. */
  | { readonly kind: 'unknown' };

/** Publishing API (doc 04 §4.1). Every request needs an `Idempotency-Key` (D5-11). */
@Injectable({ providedIn: 'root' })
export class PublishingApi {
  private readonly http = inject(HttpClient);

  publication(menuId: string): Promise<Publication> {
    return firstValueFrom(this.http.get<Publication>(`/api/menus/${menuId}/publication`));
  }

  job(menuId: string, jobId: string): Promise<PublishJob> {
    return firstValueFrom(this.http.get<PublishJob>(`/api/menus/${menuId}/publish-jobs/${jobId}`));
  }

  /** The draft as guests would see it, with a design that may not be saved yet (null: the standard look). */
  preview(menuId: string, design: DesignChoice | null): Promise<MenuPreview> {
    const options = Object.entries(design?.options ?? {}).map(([key, value]) => `${key}:${value}`);
    return firstValueFrom(
      this.http.get<MenuPreview>(`/api/menus/${menuId}/preview`, {
        params: {
          design: design?.template ?? 'none',
          ...(options.length && { options: options.join(',') }),
          ...(design?.typography && { typography: design.typography }),
        },
      }),
    );
  }

  /** Published versions, newest first. */
  versions(menuId: string, cursor: string | null): Promise<VersionPage> {
    return firstValueFrom(
      this.http.get<VersionPage>(`/api/menus/${menuId}/versions`, {
        params: cursor ? { cursor } : {},
      }),
    );
  }

  publish(
    menuId: string,
    expectedDraftVersion: number,
    idempotencyKey: string,
  ): Promise<PublishRequestResult> {
    return this.request(`/api/menus/${menuId}/publish`, { expectedDraftVersion }, idempotencyKey);
  }

  /** Restores an earlier version as a new one. */
  rollback(
    menuId: string,
    publishNumber: number,
    expectedPointerRevision: number,
    idempotencyKey: string,
  ): Promise<PublishRequestResult> {
    return this.request(
      `/api/menus/${menuId}/rollback`,
      { publishNumber, expectedPointerRevision },
      idempotencyKey,
    );
  }

  /** Takes the menu offline at every location. */
  unpublish(
    menuId: string,
    expectedPointerRevision: number,
    idempotencyKey: string,
  ): Promise<PublishRequestResult> {
    return this.request(
      `/api/menus/${menuId}/unpublish`,
      { expectedPointerRevision },
      idempotencyKey,
    );
  }

  private async request(
    url: string,
    body: object,
    idempotencyKey: string,
  ): Promise<PublishRequestResult> {
    try {
      const job = await firstValueFrom(
        this.http.post<PublishJob>(url, body, { headers: { 'Idempotency-Key': idempotencyKey } }),
      );
      return { kind: 'started', job };
    } catch (error) {
      return toRefusal(error);
    }
  }
}

/** 409 codes with their own message; any other one means that the draft was changed. */
const CONFLICTS: Readonly<Record<string, PublishRefusal>> = {
  publication_changed: 'publication-changed',
  menu_not_live: 'not-live',
  version_already_live: 'already-live',
  menu_being_archived: 'being-archived',
  version_cleaned_up: 'version-not-found',
};

function toRefusal(error: unknown): PublishRequestResult {
  if (!(error instanceof HttpErrorResponse)) {
    return { kind: 'unknown' };
  }
  const code: unknown = error.error?.code;
  const activeJobId: unknown = error.error?.activeJobId;
  switch (error.status) {
    case 400:
      return { kind: 'rejected' };
    case 403:
      return { kind: code === 'tenant_not_active' ? 'not-active' : 'forbidden' };
    case 404:
      return { kind: code === 'version_not_found' ? 'version-not-found' : 'not-found' };
    case 409:
      if (code !== 'publishing_in_progress') {
        return { kind: CONFLICTS[String(code)] ?? 'conflict' };
      }
      return typeof activeJobId === 'string'
        ? { kind: 'in-progress', activeJobId }
        : { kind: 'busy' };
    case 422:
      return { kind: 'key-reused' };
    case 503:
      return { kind: 'busy' };
    default:
      return { kind: 'unknown' };
  }
}
