import { HttpBackend, HttpClient, HttpErrorResponse, HttpEventType } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom, lastValueFrom, tap } from 'rxjs';
import { FieldErrors } from './catalog';

export type MediaStatus = 'awaiting_upload' | 'pending' | 'processing' | 'ready' | 'rejected';

export interface Rendition {
  readonly width: number;
  readonly height: number;
  readonly url: string | null;
}

export interface MediaAsset {
  readonly id: string;
  readonly status: MediaStatus;
  readonly contentType: string;
  readonly bytes: number;
  readonly width: number | null;
  readonly height: number | null;
  readonly renditions: readonly Rendition[];
  readonly rejectReason: string | null;
  readonly createdAt: string;
  readonly updatedAt: string;
}

interface UploadTicket {
  readonly asset: MediaAsset;
  readonly uploadUrl: string;
  readonly method: string;
  readonly headers: Readonly<Record<string, string>>;
  readonly expiresAt: string;
}

/** What GET /api/media/{id} found: the asset, or `missing` (404, e.g. the image was deleted). */
export type AssetLookup = MediaAsset | 'missing';

/** Upload limits (doc 07 §3.5 [A]); the API enforces them, the editor checks first for a quick answer. */
export const UPLOAD_TYPES = ['image/jpeg', 'image/png', 'image/webp'] as const;
export const UPLOAD_MAX_BYTES = 10 * 1024 * 1024;

/** Why an upload failed before processing, for a translated message. */
export class UploadError extends Error {
  constructor(
    readonly reason: 'type' | 'size' | 'quota' | 'upload' | 'confirm' | 'invalid',
    readonly fieldErrors: FieldErrors = {},
  ) {
    super(reason);
  }
}

/** Media API: presigned uploads, processing status and rendition URLs. */
@Injectable({ providedIn: 'root' })
export class MediaApi {
  private readonly http = inject(HttpClient);
  /** For the file PUT to storage: no interceptors, so no tenant or anti-forgery headers leave the app. */
  private readonly raw = new HttpClient(inject(HttpBackend));
  private readonly cache = new Map<string, Promise<AssetLookup>>();

  /** One asset; cached once ready or missing (those don't change), refetched otherwise. */
  get(id: string, refresh = false): Promise<AssetLookup> {
    const cached = this.cache.get(id);
    if (cached && !refresh) {
      return cached;
    }
    const lookup = firstValueFrom(this.http.get<MediaAsset>(`/api/media/${id}`)).then(
      (asset) => {
        if (asset.status !== 'ready' && asset.status !== 'rejected') {
          this.cache.delete(id);
        }
        return asset as AssetLookup;
      },
      (error: unknown) => {
        if (error instanceof HttpErrorResponse && error.status === 404) {
          return 'missing' as const;
        }
        this.cache.delete(id);
        throw error;
      },
    );
    this.cache.set(id, lookup);
    return lookup;
  }

  /**
   * Uploads a file: start (presigned URL) → PUT the bytes → confirm. Reports progress 0–1 while sending.
   * Returns the asset in `pending`; call `waitUntilProcessed` for the result.
   */
  async upload(file: File, onProgress: (fraction: number) => void): Promise<MediaAsset> {
    if (!(UPLOAD_TYPES as readonly string[]).includes(file.type)) {
      throw new UploadError('type');
    }
    if (file.size < 1 || file.size > UPLOAD_MAX_BYTES) {
      throw new UploadError('size');
    }

    let ticket: UploadTicket;
    try {
      ticket = await firstValueFrom(
        this.http.post<UploadTicket>('/api/media/uploads', {
          contentType: file.type,
          bytes: file.size,
        }),
      );
    } catch (error) {
      throw uploadFailure(error, 'upload');
    }

    try {
      await lastValueFrom(
        this.raw
          .request(ticket.method, ticket.uploadUrl, {
            body: file,
            headers: { ...ticket.headers },
            reportProgress: true,
            observe: 'events',
          })
          .pipe(
            tap((event) => {
              if (event.type === HttpEventType.UploadProgress && event.total) {
                onProgress(event.loaded / event.total);
              }
            }),
          ),
      );
    } catch {
      throw new UploadError('upload');
    }
    onProgress(1);

    try {
      return await firstValueFrom(
        this.http.post<MediaAsset>(`/api/media/${ticket.asset.id}/complete`, {}),
      );
    } catch (error) {
      throw uploadFailure(error, 'confirm');
    }
  }

  /** Polls until the asset is ready or rejected (or `timeoutMs` passes; then returns the last state). */
  async waitUntilProcessed(
    id: string,
    timeoutMs = 60_000,
    intervalMs = 1000,
  ): Promise<AssetLookup> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const lookup = await this.get(id, true);
      if (lookup === 'missing' || lookup.status === 'ready' || lookup.status === 'rejected') {
        return lookup;
      }
      if (Date.now() >= deadline) {
        return lookup;
      }
      await new Promise((resolve) => setTimeout(resolve, intervalMs));
    }
  }
}

/** The smallest rendition at least `minWidth` wide (else the largest), for thumbnails and previews. */
export function renditionUrl(asset: MediaAsset, minWidth: number): string | null {
  const sorted = [...asset.renditions].filter((r) => !!r.url).sort((a, b) => a.width - b.width);
  return (sorted.find((r) => r.width >= minWidth) ?? sorted.at(-1))?.url ?? null;
}

function uploadFailure(error: unknown, fallback: 'upload' | 'confirm'): UploadError {
  if (error instanceof HttpErrorResponse) {
    if (error.status === 400) {
      return new UploadError('invalid', (error.error?.errors as FieldErrors) ?? {});
    }
    if (error.status === 409 && error.error?.code === 'storage_limit_reached') {
      return new UploadError('quota');
    }
  }
  return new UploadError(fallback);
}
