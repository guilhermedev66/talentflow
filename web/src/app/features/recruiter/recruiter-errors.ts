import { ApiError } from '../../core/http/api-error';
import { errorMessage } from '../../core/http/error-message';
import { t } from '../../core/i18n/i18n';
import { MessageKey } from '../../core/i18n/pt-br';

const CODE_KEYS = new Set<string>([
  'stage_in_use',
  'job_not_configurable',
  'job_has_applications',
  'job_archived',
  'invalid_transition',
  'conflict_of_interest',
  'evaluation_exists',
  'resume_not_available',
  'draft_exists',
  'version_not_draft',
  'version_not_published',
  'questionnaire_archived',
  'version_invalid',
  'limit_reached',
  'interview_conflict',
  'invalid_state',
]);

/** Traduz ApiError do portal recrutador priorizando codigos estaveis do backend sem ecoar detalhes crus. */
export function recruiterErrorMessage(error: unknown): string {
  if (error instanceof ApiError && error.code && CODE_KEYS.has(error.code)) {
    return t(`recruiter.error.${error.code}` as MessageKey);
  }
  return errorMessage(error);
}

export function isPreconditionError(error: unknown): boolean {
  return error instanceof ApiError && (error.kind === 'precondition_failed' || error.kind === 'precondition_required');
}

/** Normaliza chaves PascalCase/camelCase de ValidationProblemDetails para camelCase. */
export function normalizeFieldErrors(error: unknown): Record<string, readonly string[]> {
  if (!(error instanceof ApiError)) return {};
  const result: Record<string, readonly string[]> = {};
  for (const [key, messages] of Object.entries(error.fieldErrors)) {
    if (!key) continue;
    const camel = key.charAt(0).toLowerCase() + key.slice(1);
    result[camel] = messages;
  }
  return result;
}
