import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DOCUMENT } from '@angular/common';
import { Injectable, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import { BusinessProfile } from './business';

export type ExportStatus = 'pending' | 'running' | 'ready' | 'failed' | 'expired';

/** An export of the business's data (D8-2). `expiresAt`: when the file is deleted. */
export interface BusinessExport {
  readonly id: string;
  readonly status: ExportStatus;
  readonly requestedAt: string;
  readonly completedAt: string | null;
  readonly expiresAt: string | null;
  readonly sizeBytes: number | null;
}

export interface ExportLink {
  readonly url: string;
  readonly expiresAt: string;
}

/**
 * Why the API refused. `forbidden`: not an owner of the whole business; `erasing`: erasing has started;
 * `gone`: the export file was deleted; `name`: the typed business name doesn't match.
 */
export type Refusal = 'forbidden' | 'erasing' | 'gone' | 'name' | 'failed';
export type DataResult<T> =
  { readonly kind: 'done'; readonly value: T } | { readonly kind: Refusal };

const EXPORTS = '/api/tenant/exports';
const DELETION = '/api/tenant/deletion';

/** Exporting and deleting the selected business (D8-1 to D8-4). Only its owner may; the API decides. */
@Injectable({ providedIn: 'root' })
export class BusinessDataApi {
  private readonly http = inject(HttpClient);
  private readonly document = inject(DOCUMENT);

  /** The latest exports, newest first. */
  exports(): Promise<DataResult<readonly BusinessExport[]>> {
    return run(this.http.get<BusinessExport[]>(EXPORTS));
  }

  /** Asks for an export, or returns the one that is already being prepared. */
  requestExport(): Promise<DataResult<BusinessExport>> {
    return run(this.http.post<BusinessExport>(EXPORTS, null));
  }

  exportLink(id: string): Promise<DataResult<ExportLink>> {
    return run(this.http.post<ExportLink>(`${EXPORTS}/${id}/link`, null));
  }

  /** The file is sent as an attachment, so the browser downloads it and the page stays open. */
  download(link: ExportLink): void {
    this.document.location.assign(link.url);
  }

  requestDeletion(businessName: string): Promise<DataResult<BusinessProfile>> {
    return run(this.http.put<BusinessProfile>(DELETION, { businessName }));
  }

  cancelDeletion(): Promise<DataResult<BusinessProfile>> {
    return run(this.http.delete<BusinessProfile>(DELETION));
  }
}

async function run<T>(request: Observable<T>): Promise<DataResult<T>> {
  try {
    return { kind: 'done', value: await firstValueFrom(request) };
  } catch (error) {
    return { kind: refusalOf(error) };
  }
}

function refusalOf(error: unknown): Refusal {
  if (!(error instanceof HttpErrorResponse)) {
    return 'failed';
  }
  if (error.status === 403) {
    return 'forbidden';
  }
  if (error.status === 404) {
    return 'gone';
  }
  if (error.status === 400 && error.error?.errors?.businessName) {
    return 'name';
  }
  if (error.status === 409) {
    const code: unknown = error.error?.code;
    return code === 'deletion_started' ? 'erasing' : code === 'export_expired' ? 'gone' : 'failed';
  }
  return 'failed';
}
