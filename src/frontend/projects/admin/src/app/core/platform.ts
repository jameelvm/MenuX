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

/** `changed`: someone else was faster, or the business can't be suspended now. `gone`: unknown, or no longer a Super Admin. */
export type PlatformRefusal = 'reason' | 'changed' | 'gone' | 'failed';
export type PlatformResult<T> =
  { readonly kind: 'done'; readonly value: T } | { readonly kind: PlatformRefusal };

export const MAX_REASON = 1000;
const BASE = '/api/platform/businesses';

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
