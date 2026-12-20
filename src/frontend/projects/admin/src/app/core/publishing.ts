import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';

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
}

export type PublishJobStatus =
  'REQUESTED' | 'BUILDING' | 'COMMITTED' | 'LIVE' | 'UNCHANGED' | 'SUPERSEDED' | 'FAILED';

export interface PublishProblem {
  readonly code: string;
  /** English only; screens translate by `code`. */
  readonly message: string;
  readonly itemId: string | null;
  readonly locationId: string | null;
}

export interface PublishJob {
  readonly jobId: string;
  readonly menuId: string;
  readonly status: PublishJobStatus;
  readonly draftVersion: number | null;
  readonly publishNumber: number | null;
  readonly errors: readonly PublishProblem[];
}

/** Why a publish request was refused; nothing was published in any of these cases. */
export type PublishRefusal =
  'conflict' | 'forbidden' | 'not-active' | 'not-found' | 'rejected' | 'key-reused' | 'busy';

export type PublishRequestResult =
  | { readonly kind: 'started'; readonly job: PublishJob }
  /** Another publish of this menu is running; this request was not queued. */
  | { readonly kind: 'in-progress'; readonly activeJobId: string }
  | { readonly kind: PublishRefusal }
  /** No usable answer: the request may have arrived, so it must be repeated with the same key. */
  | { readonly kind: 'unknown' };

/** Publishing API (doc 04 §4.1). Every publish needs an `Idempotency-Key` (D5-11). */
@Injectable({ providedIn: 'root' })
export class PublishingApi {
  private readonly http = inject(HttpClient);

  publication(menuId: string): Promise<Publication> {
    return firstValueFrom(this.http.get<Publication>(`/api/menus/${menuId}/publication`));
  }

  job(menuId: string, jobId: string): Promise<PublishJob> {
    return firstValueFrom(this.http.get<PublishJob>(`/api/menus/${menuId}/publish-jobs/${jobId}`));
  }

  async publish(
    menuId: string,
    expectedDraftVersion: number,
    idempotencyKey: string,
  ): Promise<PublishRequestResult> {
    try {
      const job = await firstValueFrom(
        this.http.post<PublishJob>(
          `/api/menus/${menuId}/publish`,
          { expectedDraftVersion },
          { headers: { 'Idempotency-Key': idempotencyKey } },
        ),
      );
      return { kind: 'started', job };
    } catch (error) {
      return toRefusal(error);
    }
  }
}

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
      return { kind: 'not-found' };
    case 409:
      if (code !== 'publishing_in_progress') {
        return { kind: 'conflict' };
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
