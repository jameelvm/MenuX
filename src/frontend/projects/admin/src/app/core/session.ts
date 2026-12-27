import { DOCUMENT } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { withoutBusiness } from './http-context';

export interface Me {
  readonly id: string;
  readonly email: string;
  readonly displayName: string;
  /** Only for display; the API checks every Super Admin address itself. */
  readonly superAdmin?: boolean;
}

/** `signed-in`; `signed-out`; `no-account` (signed in at the identity provider, no active MenuX user); `unavailable` (API down). */
export type SessionState = 'unknown' | 'signed-in' | 'signed-out' | 'no-account' | 'unavailable';

/** Cookie with the anti-forgery request token, issued by `GET /bff/session` (doc 09 §5). */
export const XSRF_COOKIE = '__Host-XSRF-TOKEN';
export const XSRF_HEADER = 'X-XSRF-TOKEN';

/**
 * The BFF session (ADR: admin and API on one hostname, HttpOnly cookie session). The app never sees a
 * token: sign-in and sign-out are full-page navigations to the BFF, which talks to the identity provider.
 */
@Injectable({ providedIn: 'root' })
export class Session {
  private readonly http = inject(HttpClient);
  private readonly document = inject(DOCUMENT);
  private loading: Promise<SessionState> | null = null;

  readonly state = signal<SessionState>('unknown');
  readonly me = signal<Me | null>(null);

  /** Loads the session once (also issues a fresh anti-forgery token); `refresh` forces a reload. */
  load(refresh = false): Promise<SessionState> {
    if (!this.loading || refresh) {
      this.loading = this.fetch();
    }

    return this.loading;
  }

  /** Full-page navigation to the BFF login; only local return URLs are accepted by the BFF. */
  signIn(returnUrl = '/'): void {
    this.document.location.assign(`/bff/login?returnUrl=${encodeURIComponent(returnUrl)}`);
  }

  /**
   * `POST /bff/logout` as a top-level form submit (the response redirects to the identity provider, which
   * an XHR can't follow), with the anti-forgery token in the standard form field.
   */
  signOut(): void {
    const form = this.document.createElement('form');
    form.method = 'POST';
    form.action = '/bff/logout';
    const token = this.document.createElement('input');
    token.type = 'hidden';
    token.name = '__RequestVerificationToken';
    token.value = readCookie(this.document, XSRF_COOKIE) ?? '';
    form.appendChild(token);
    this.document.body.appendChild(form);
    form.submit();
  }

  /** Called when the API answers 401: the session expired or was ended elsewhere. */
  ended(): void {
    this.me.set(null);
    this.state.set('signed-out');
    this.loading = Promise.resolve('signed-out');
  }

  private async fetch(): Promise<SessionState> {
    try {
      await firstValueFrom(this.http.get('/bff/session'));
      this.me.set(
        await firstValueFrom(this.http.get<Me>('/api/me', { context: withoutBusiness() })),
      );
      this.state.set('signed-in');
    } catch (error: unknown) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      this.me.set(null);
      this.state.set(status === 401 ? 'signed-out' : status === 403 ? 'no-account' : 'unavailable');
    }

    return this.state();
  }
}

export function readCookie(document: Document, name: string): string | null {
  const prefix = `${name}=`;
  const found = document.cookie
    .split(';')
    .map((c) => c.trim())
    .find((c) => c.startsWith(prefix));
  return found ? decodeURIComponent(found.slice(prefix.length)) : null;
}
