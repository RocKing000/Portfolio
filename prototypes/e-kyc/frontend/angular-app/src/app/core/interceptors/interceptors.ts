import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';
import { AuthStore } from '../auth/auth.store';
import { ApiError } from '../models/api.models';
import { SessionTokenProvider } from '../session/session-token.provider';

const SKIP_AUTH = 'X-Skip-Auth';

/** Adds the staff bearer token to API calls (not to applicant session calls). */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  if (req.headers.has(SKIP_AUTH)) {
    return next(req.clone({ headers: req.headers.delete(SKIP_AUTH) }));
  }
  const auth = inject(AuthStore);
  const token = auth.token();
  const isStaffApi = /^\/api\/(admin|workflows|auth|reviews)/.test(req.url);
  if (!token || !isStaffApi) return next(req);

  const router = inject(Router);
  return next(req.clone({ setHeaders: { Authorization: `Bearer ${token}` } })).pipe(
    catchError((err: unknown) => {
      if (err instanceof HttpErrorResponse && err.status === 401 && !req.url.endsWith('/login')) {
        auth.clear();
        void router.navigate(['/admin/login'], { queryParams: { expired: 1 } });
      }
      return throwError(() => err);
    }),
  );
};

/** Adds the applicant's capability token to calls for that session only. */
export const sessionTokenInterceptor: HttpInterceptorFn = (req, next) => {
  const provider = inject(SessionTokenProvider);
  const match = /^\/api\/kyc\/sessions\/([0-9a-f-]{36})/i.exec(req.url);
  const token = match ? provider.tokenFor(match[1]) : null;
  return next(token ? req.clone({ setHeaders: { 'X-KYC-Session-Token': token } }) : req);
};

/** Converts HTTP failures into {@link ApiError} with the server's problem code. */
export const errorInterceptor: HttpInterceptorFn = (req, next) =>
  next(req).pipe(
    catchError((err: unknown) => {
      if (!(err instanceof HttpErrorResponse)) return throwError(() => err);
      if (err.status === 0) {
        return throwError(() => new ApiError(0, 'NETWORK_ERROR', 'The E-KYC service cannot be reached. Check that it is running.'));
      }
      const body = (err.error ?? {}) as { code?: string; title?: string; errors?: Record<string, string[]> };
      // Blob requests (evidence images) carry their problem body as a Blob, so fall back to the status.
      const fallback: Record<number, [string, string]> = {
        429: ['RATE_LIMITED', 'Too many requests. Please wait a moment.'],
        410: ['EVIDENCE_DELETED', 'This image has been deleted.'],
      };
      const code = body.code ?? fallback[err.status]?.[0] ?? `HTTP_${err.status}`;
      const message = body.title ?? fallback[err.status]?.[1] ?? err.message;
      return throwError(() => new ApiError(err.status, code, message, body.errors ?? {}));
    }),
  );
