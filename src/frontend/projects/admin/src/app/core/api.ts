import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { BusinessStore } from './business';
import { WITHOUT_BUSINESS } from './http-context';
import { Session } from './session';

/** Header that selects the business for tenant-scoped API calls (doc 09 §2; verified by the API against the membership). */
export const TENANT_HEADER = 'X-Tenant-Id';

/**
 * Adds `X-Tenant-Id` to `/api` calls when a business is selected, and treats `401` from the API as an
 * ended session. The tenant is never put in a request body or URL (tenant context comes from the
 * verified membership only).
 */
export const apiInterceptor: HttpInterceptorFn = (request, next) => {
  const businesses = inject(BusinessStore);
  const session = inject(Session);
  const isApi = request.url.startsWith('/api/');
  const businessId = businesses.selectedId();
  if (isApi && businessId && !request.context.get(WITHOUT_BUSINESS)) {
    request = request.clone({ setHeaders: { [TENANT_HEADER]: businessId } });
  }

  return next(request).pipe(
    catchError((error: unknown) => {
      if (isApi && error instanceof HttpErrorResponse && error.status === 401) {
        session.ended();
      }

      return throwError(() => error);
    }),
  );
};
