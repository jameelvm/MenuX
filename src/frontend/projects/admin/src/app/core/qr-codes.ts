import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';

/** A location's QR code; `url` is the address it encodes. Revoking is permanent (D6-20). */
export interface QrCode {
  readonly code: string;
  readonly locationId: string;
  readonly name: string;
  readonly status: 'ACTIVE' | 'REVOKED';
  readonly url: string;
  readonly createdAt: string;
  readonly revokedAt: string | null;
}

export type QrImageFormat = 'svg' | 'png';

export const QR_REFUSALS = [
  'invalid',
  'forbidden',
  'not-active',
  'not-found',
  'revoked',
  'key-reused',
] as const;
export type QrRefusalKind = (typeof QR_REFUSALS)[number];

export type QrRefusal =
  | { readonly kind: QrRefusalKind }
  /** Too many requests (D6-21); `seconds` until the next attempt can succeed. */
  | { readonly kind: 'rate-limited'; readonly seconds: number }
  /** No usable answer: a create may have arrived, so it must be repeated with the same key. */
  | { readonly kind: 'unknown' };

export type QrResult = { readonly kind: 'done'; readonly value: QrCode } | QrRefusal;
export type QrImageResult = { readonly kind: 'done'; readonly value: Blob } | QrRefusal;

/** QR codes API (ADR-11, D6-20…D6-22). Every member can list and print; changes need `qr.manage`. */
@Injectable({ providedIn: 'root' })
export class QrCodesApi {
  private readonly http = inject(HttpClient);

  /** The location's codes, newest first. */
  async list(locationId: string): Promise<readonly QrCode[]> {
    const url = `/api/locations/${locationId}/qr-codes`;
    return (await firstValueFrom(this.http.get<{ codes: QrCode[] }>(url))).codes;
  }

  create(locationId: string, name: string, idempotencyKey: string): Promise<QrResult> {
    return run(
      this.http.post<QrCode>(
        `/api/locations/${locationId}/qr-codes`,
        { name },
        { headers: { 'Idempotency-Key': idempotencyKey } },
      ),
    );
  }

  /** Permanent. Revoking a code that is already revoked succeeds and changes nothing. */
  revoke(code: string): Promise<QrResult> {
    return run(this.http.post<QrCode>(`/api/qr-codes/${code}/revoke`, null));
  }

  /** Fetched here, not with a plain link or `<img src>`: the request needs the business header. */
  image(code: string, format: QrImageFormat, size: number): Promise<QrImageResult> {
    return run(
      this.http.get(`/api/qr-codes/${code}/image`, {
        params: { format, size },
        responseType: 'blob',
      }),
    );
  }
}

async function run<T>(
  request: Parameters<typeof firstValueFrom<T>>[0],
): Promise<{ readonly kind: 'done'; readonly value: T } | QrRefusal> {
  try {
    return { kind: 'done', value: await firstValueFrom(request) };
  } catch (error) {
    return toRefusal(error);
  }
}

function toRefusal(error: unknown): QrRefusal {
  if (!(error instanceof HttpErrorResponse)) {
    return { kind: 'unknown' };
  }
  switch (error.status) {
    case 400:
      return { kind: 'invalid' };
    case 403:
      return { kind: error.error?.code === 'tenant_not_active' ? 'not-active' : 'forbidden' };
    case 404:
      return { kind: 'not-found' };
    case 409:
      return { kind: 'revoked' }; // the only conflict of this API; an image error's body is a blob
    case 422:
      return { kind: 'key-reused' };
    case 429: {
      const seconds = Number(error.headers.get('Retry-After'));
      return { kind: 'rate-limited', seconds: seconds > 0 ? seconds : 60 };
    }
    default:
      return { kind: 'unknown' };
  }
}
