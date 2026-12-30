import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import { withoutBusiness } from './http-context';

/** A business as a Super Admin sees it. Suspension and deletion are independent (D8-4). */
export interface PlatformBusiness {
  readonly id: string;
  readonly slug: string;
  readonly displayName: string;
  readonly status: string;
  readonly suspendedAt: string | null;
  readonly deletionRequestedAt: string | null;
  readonly createdAt: string;
}

/** `reason` is internal: only Super Admins get it (D8-9). `by` is null if the account no longer exists. */
export interface SuspensionEvent {
  readonly at: string;
  readonly action: 'suspended' | 'reactivated';
  readonly by: string | null;
  readonly reason: string | null;
}

export interface PlatformBusinessDetail {
  readonly business: PlatformBusiness;
  readonly history: readonly SuspensionEvent[];
}

export interface PlatformBusinessList {
  readonly items: readonly PlatformBusiness[];
  readonly hasMore: boolean;
}

/** One stage of a deletion. `state` and `lastFailureCode` are fixed lists; the raw error never leaves the server (D8-7). */
export interface DeletionStage {
  readonly module: string;
  readonly state:
    'waiting' | 'waiting_for_publishing' | 'running' | 'checking' | 'retrying' | 'done';
  readonly check: number | null;
  readonly needsAttention: boolean;
  readonly startedAt: string | null;
  readonly completedAt: string | null;
  readonly nextAttemptAt: string | null;
  readonly failuresInARow: number;
  readonly totalFailures: number;
  readonly lastFailedAt: string | null;
  readonly lastFailureCode: string | null;
}

interface DeletionBase {
  readonly businessId: string;
  /** Null once the business is erased. */
  readonly name: string | null;
  readonly state: 'waiting' | 'erasing' | 'finishing' | 'completed';
  readonly needsAttention: boolean;
  readonly requestedAt: string;
  readonly eraseAfter: string;
  readonly startedAt: string | null;
  readonly completedAt: string | null;
}

export interface DeletionRow extends DeletionBase {
  readonly stagesDone: number;
  readonly stagesTotal: number;
}

export interface BusinessDeletion extends DeletionBase {
  readonly stages: readonly DeletionStage[];
}

export interface DeletionRows {
  readonly items: readonly DeletionRow[];
  readonly hasMore: boolean;
}

/** What an age would clean up, over all businesses. */
export interface CleanupCount {
  readonly ageMonths: number;
  readonly versions: number;
  readonly businesses: number;
}

export interface CleanupChange {
  readonly at: string;
  readonly by: string | null;
  readonly oldEnabled: boolean;
  readonly newEnabled: boolean;
  readonly oldAgeMonths: number;
  readonly newAgeMonths: number;
}

/** The cleanup of old menu versions (D8-10). `counts` are from the worker's daily check at `countedAt`. */
export interface CleanupSettings {
  readonly enabled: boolean;
  readonly ageMonths: number;
  readonly version: number;
  readonly minAgeMonths: number;
  readonly maxAgeMonths: number;
  readonly keepLatest: number;
  readonly graceDays: number;
  readonly countedAt: string | null;
  readonly counts: readonly CleanupCount[];
  readonly history: readonly CleanupChange[];
}

/** `changed`: someone else was faster, or the business can't be suspended now. `gone`: unknown, or no longer a Super Admin. */
export type PlatformRefusal = 'reason' | 'changed' | 'gone' | 'failed';
export type PlatformResult<T> =
  { readonly kind: 'done'; readonly value: T } | { readonly kind: PlatformRefusal };

export const MAX_REASON = 1000;
const BASE = '/api/platform/businesses';
const DELETIONS = '/api/platform/deletions';
const CLEANUP = '/api/platform/version-cleanup';

/** The Super Admin addresses (D8-7). The API checks the person on every call. */
@Injectable({ providedIn: 'root' })
export class PlatformApi {
  private readonly http = inject(HttpClient);

  list(query: string): Promise<PlatformResult<PlatformBusinessList>> {
    const q = query.trim();
    return run(
      this.http.get<PlatformBusinessList>(BASE, {
        context: withoutBusiness(),
        params: q ? { q } : {},
      }),
    );
  }

  get(id: string): Promise<PlatformResult<PlatformBusinessDetail>> {
    return run(
      this.http.get<PlatformBusinessDetail>(`${BASE}/${id}`, { context: withoutBusiness() }),
    );
  }

  suspend(id: string, reason: string): Promise<PlatformResult<PlatformBusinessDetail>> {
    return run(
      this.http.post<PlatformBusinessDetail>(
        `${BASE}/${id}/suspension`,
        { reason },
        { context: withoutBusiness() },
      ),
    );
  }

  /** `refresh`: the page reads again by itself, so the API doesn't record another opening. */
  deletions(refresh: boolean): Promise<PlatformResult<DeletionRows>> {
    return run(
      this.http.get<DeletionRows>(DELETIONS, {
        context: withoutBusiness(),
        params: refresh ? { refresh } : {},
      }),
    );
  }

  deletion(businessId: string, refresh: boolean): Promise<PlatformResult<BusinessDeletion>> {
    return run(
      this.http.get<BusinessDeletion>(`${DELETIONS}/${businessId}`, {
        context: withoutBusiness(),
        params: refresh ? { refresh } : {},
      }),
    );
  }

  versionCleanup(): Promise<PlatformResult<CleanupSettings>> {
    return run(this.http.get<CleanupSettings>(CLEANUP, { context: withoutBusiness() }));
  }

  /** `version`: the settings the person saw; `changed` if someone saved since. */
  saveVersionCleanup(
    body: Pick<CleanupSettings, 'enabled' | 'ageMonths' | 'version'>,
  ): Promise<PlatformResult<CleanupSettings>> {
    return run(this.http.put<CleanupSettings>(CLEANUP, body, { context: withoutBusiness() }));
  }

  reactivate(id: string): Promise<PlatformResult<PlatformBusinessDetail>> {
    return run(
      this.http.delete<PlatformBusinessDetail>(`${BASE}/${id}/suspension`, {
        context: withoutBusiness(),
      }),
    );
  }
}

async function run<T>(request: Observable<T>): Promise<PlatformResult<T>> {
  try {
    return { kind: 'done', value: await firstValueFrom(request) };
  } catch (error) {
    const status = error instanceof HttpErrorResponse ? error.status : 0;
    return {
      kind:
        status === 400 ? 'reason' : status === 404 ? 'gone' : status === 409 ? 'changed' : 'failed',
    };
  }
}
