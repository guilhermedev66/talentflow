import { ApiError } from '../../core/http/api-error';
import { ActivatedRoute } from '@angular/router';
import { t } from '../../core/i18n/i18n';
import { MessageKey } from '../../core/i18n/pt-br';

export function adminErrorMessage(error: unknown, messages: Record<string, string>): string {
  if (error instanceof ApiError) {
    if (error.kind === 'unauthorized') return adminText(messages['unauthorized']);
    if (error.kind === 'not_found' || error.kind === 'forbidden') return adminText(messages['notFound']);
    if (error.kind === 'conflict') return adminText(messages[error.code ?? ''] ?? messages['conflict']);
    if (error.kind === 'precondition_failed') return adminText('error.precondition_failed');
    if (error.kind === 'precondition_required') return adminText('error.precondition_required');
    if (error.kind === 'rate_limited') return error.retryAfterSeconds === null
      ? adminText(messages['rateLimited']) : adminText(messages['rateLimited'], { seconds: error.retryAfterSeconds });
    if (error.kind === 'validation') return adminText(messages['validation']);
    if (error.kind === 'network') return adminText(messages['network']);
  }
  return adminText(messages['generic']);
}

export function adminText(key: string, params: Record<string, string | number> = {}): string { return t(key as MessageKey, params); }

export function isPlausibleInviteToken(token: string): boolean { return token.length > 0 && token.length <= 128 && /^[A-Za-z0-9_-]+$/.test(token); }

export function explicitUtcInstant(localDateTime: string): string { return new Date(localDateTime).toISOString(); }

export function organizationRouteId(route: ActivatedRoute): string {
  return route.pathFromRoot.find(part => part.snapshot.paramMap.has('orgId'))?.snapshot.paramMap.get('orgId') ?? '';
}
