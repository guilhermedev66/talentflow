import { HttpErrorResponse } from '@angular/common/http';

export type ApiErrorKind =
  | 'validation' // 400
  | 'unauthorized' // 401
  | 'forbidden' // 403
  | 'not_found' // 404 (tambem "sem permissao" uniforme do backend)
  | 'conflict' // 409
  | 'precondition_failed' // 412 (ETag velho)
  | 'precondition_required' // 428 (faltou If-Match)
  | 'payload_too_large' // 413
  | 'unprocessable' // 422
  | 'rate_limited' // 429
  | 'server' // 5xx
  | 'network' // status 0
  | 'unknown';

/** Erro tipado construido a partir de application/problem+json. Nunca carrega o corpo bruto. */
export class ApiError extends Error {
  constructor(
    readonly kind: ApiErrorKind,
    readonly status: number,
    /** `code` estavel do backend (ex.: self_application, stage_in_use). */
    readonly code: string | null,
    readonly title: string | null,
    /** Campo -> mensagens genericas (ValidationProblemDetails). */
    readonly fieldErrors: Readonly<Record<string, readonly string[]>> = {},
    /** Segundos de espera indicados por Retry-After (429). */
    readonly retryAfterSeconds: number | null = null,
  ) {
    super(title ?? `HTTP ${status}`);
    this.name = 'ApiError';
  }

  is(code: string): boolean {
    return this.code === code;
  }
}

export function kindFromStatus(status: number): ApiErrorKind {
  switch (status) {
    case 0:
      return 'network';
    case 400:
      return 'validation';
    case 401:
      return 'unauthorized';
    case 403:
      return 'forbidden';
    case 404:
      return 'not_found';
    case 409:
      return 'conflict';
    case 412:
      return 'precondition_failed';
    case 413:
      return 'payload_too_large';
    case 422:
      return 'unprocessable';
    case 428:
      return 'precondition_required';
    case 429:
      return 'rate_limited';
    default:
      return status >= 500 ? 'server' : 'unknown';
  }
}

export function parseRetryAfter(value: string | null, now = Date.now()): number | null {
  if (!value) return null;
  const seconds = Number(value);
  if (Number.isFinite(seconds) && seconds >= 0) return Math.ceil(seconds);
  const date = Date.parse(value);
  return Number.isNaN(date) ? null : Math.max(0, Math.ceil((date - now) / 1000));
}

export function toApiError(response: HttpErrorResponse): ApiError {
  const body: unknown = response.error;
  let code: string | null = null;
  let title: string | null = null;
  const fieldErrors: Record<string, string[]> = {};
  if (body && typeof body === 'object') {
    const problem = body as Record<string, unknown>;
    if (typeof problem['code'] === 'string') code = problem['code'];
    if (typeof problem['title'] === 'string') title = problem['title'];
    const errors = problem['errors'];
    if (errors && typeof errors === 'object') {
      for (const [field, messages] of Object.entries(errors as Record<string, unknown>)) {
        if (Array.isArray(messages)) fieldErrors[field] = messages.filter((m): m is string => typeof m === 'string');
      }
    }
  }
  return new ApiError(
    kindFromStatus(response.status),
    response.status,
    code,
    title,
    fieldErrors,
    parseRetryAfter(response.headers?.get('Retry-After') ?? null),
  );
}
