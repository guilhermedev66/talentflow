import {
  HttpErrorResponse,
  HttpEvent,
  HttpHandlerFn,
  HttpInterceptorFn,
  HttpRequest,
} from '@angular/common/http';
import { inject } from '@angular/core';
import { Observable, catchError, switchMap, throwError } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthService } from '../auth/auth.service';
import { toApiError } from './api-error';
import { AUTH_RETRIED, IF_MATCH, SKIP_AUTH, SKIP_AUTH_RETRY } from './http-tokens';

const ORG_ROUTE = /^\/organizations\/([0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12})(?:\/|$|\?)/;

function isApiRequest(req: HttpRequest<unknown>): boolean {
  return req.url.startsWith(environment.apiBaseUrl + '/') || req.url === environment.apiBaseUrl;
}

/** Politica de cache: respostas autenticadas sao no-store no servidor; aqui impedimos cache do navegador. */
export const noStoreInterceptor: HttpInterceptorFn = (req, next) => {
  if (!isApiRequest(req) || req.method !== 'GET') return next(req);
  // Vagas publicas podem ser cacheadas pelo servidor (max-age=30); o navegador respeita o cabecalho dele.
  if (req.url.startsWith(environment.apiBaseUrl + '/jobs')) return next(req);
  return next(req.clone({ cache: 'no-store' }));
};

/** X-Organization-Id derivado da PROPRIA URL (/api/organizations/{id}/...): nunca de estado global. */
export const organizationInterceptor: HttpInterceptorFn = (req, next) => {
  if (!isApiRequest(req)) return next(req);
  const match = ORG_ROUTE.exec(req.url.slice(environment.apiBaseUrl.length));
  if (!match || req.headers.has('X-Organization-Id')) return next(req);
  return next(req.clone({ setHeaders: { 'X-Organization-Id': match[1] } }));
};

/** If-Match explicito via HttpContext (IF_MATCH). Nenhum ETag e inventado nem reaproveitado em silencio. */
export const etagInterceptor: HttpInterceptorFn = (req, next) => {
  const etag = req.context.get(IF_MATCH);
  if (!etag || !isApiRequest(req) || req.method === 'GET') return next(req);
  return next(req.clone({ setHeaders: { 'If-Match': etag } }));
};

/** Bearer em memoria + refresh unico em voo (single-flight no AuthService) + um unico reenvio. */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  if (!isApiRequest(req) || req.context.get(SKIP_AUTH)) return next(req);
  const auth = inject(AuthService);

  const send = (token: string | null): Observable<HttpEvent<unknown>> =>
    next(token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req);

  const withFreshToken$ = auth.isAccessTokenExpiring()
    ? auth.refresh().pipe(switchMap(() => send(auth.accessToken())))
    : send(auth.accessToken());

  return withFreshToken$.pipe(
    catchError((error: unknown) => {
      if (
        error instanceof HttpErrorResponse &&
        error.status === 401 &&
        auth.accessToken() !== null &&
        !req.context.get(AUTH_RETRIED) &&
        !req.context.get(SKIP_AUTH_RETRY)
      ) {
        return auth.refresh().pipe(
          switchMap(() => {
            const retry = req.clone({ context: req.context.set(AUTH_RETRIED, true) });
            return runWithToken(retry, next, auth.accessToken());
          }),
        );
      }
      return throwError(() => error);
    }),
  );
};

function runWithToken(req: HttpRequest<unknown>, next: HttpHandlerFn, token: string | null) {
  return next(token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req);
}

/**
 * Problem Details -> ApiError tipado. Deve ser o PRIMEIRO registrado (mais externo): o authInterceptor,
 * mais proximo da rede, ainda precisa enxergar o HttpErrorResponse 401 cru para fazer o refresh.
 */
export const problemDetailsInterceptor: HttpInterceptorFn = (req, next) =>
  next(req).pipe(
    catchError((error: unknown) =>
      throwError(() => (error instanceof HttpErrorResponse ? toApiError(error) : error)),
    ),
  );
