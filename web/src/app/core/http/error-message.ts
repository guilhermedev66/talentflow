import { t } from '../i18n/i18n';
import { ApiError } from './api-error';

/** Mensagem pt-BR segura para exibir. Nunca expoe detalhe de servidor. */
export function errorMessage(error: unknown): string {
  if (!(error instanceof ApiError)) return t('error.unknown');
  switch (error.kind) {
    case 'rate_limited':
      return error.retryAfterSeconds !== null
        ? t('error.rate_limited', { seconds: error.retryAfterSeconds })
        : t('error.rate_limited_generic');
    case 'network':
    case 'server':
    case 'forbidden':
    case 'not_found':
    case 'conflict':
    case 'precondition_failed':
    case 'precondition_required':
    case 'payload_too_large':
    case 'validation':
    case 'unauthorized':
      return t(`error.${error.kind}`);
    default:
      return t('error.unknown');
  }
}
