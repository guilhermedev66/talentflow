import { AbstractControl, ValidationErrors, ValidatorFn } from '@angular/forms';
import { ApiError } from '../../core/http/api-error';
import { errorMessage } from '../../core/http/error-message';
import { PT_BR_CANDIDATE } from '../../core/i18n/pt-br.candidate';

/** Texto pt-BR do catalogo do portal por chave dinamica (opcoes de enum, codigos de erro). */
export function label(key: string, fallback = key): string {
  return (PT_BR_CANDIDATE as Record<string, string>)[key] ?? fallback;
}

/** Mensagem segura para um erro: prefere o `code` estavel do backend (409/400), senao a mensagem generica por tipo. */
export function describeError(error: unknown): string {
  if (error instanceof ApiError && error.code) {
    const specific = (PT_BR_CANDIDATE as Record<string, string>)[`candidate.code.${error.code}`];
    if (specific) return specific;
  }
  return errorMessage(error);
}

/** ETag velho/ausente: a tela deve oferecer "recarregar". */
export function isStale(error: unknown): boolean {
  return error instanceof ApiError && (error.kind === 'precondition_failed' || error.kind === 'precondition_required');
}

/** Erros de campo do servidor com chave normalizada para camelCase. */
export function serverFieldErrors(error: unknown): Record<string, readonly string[]> {
  const mapped: Record<string, readonly string[]> = {};
  if (error instanceof ApiError) {
    for (const [field, messages] of Object.entries(error.fieldErrors)) {
      mapped[field.charAt(0).toLowerCase() + field.slice(1)] = messages;
    }
  }
  return mapped;
}

/** Normaliza texto de formulario: vazio -> null (o backend trata null e vazio, mas null e mais limpo). */
export function emptyToNull(value: string | null | undefined): string | null {
  const trimmed = (value ?? '').trim();
  return trimmed === '' ? null : trimmed;
}

const URL_PATTERN = /^https?:\/\/[^\s/@]+(?:[/?#]\S*)?$/i;

/** http/https sem user-info nem espacos, <= 2048 (regra do backend). */
export function httpUrlValidator(): ValidatorFn {
  return (control: AbstractControl): ValidationErrors | null => {
    const value = (control.value as string | null) ?? '';
    if (value === '') return null;
    return value.length <= 2048 && URL_PATTERN.test(value) ? null : { url: true };
  };
}

/** Data (YYYY-MM-DD) nao pode estar no futuro. */
export function notFutureValidator(today: () => string = () => new Date().toISOString().slice(0, 10)): ValidatorFn {
  return (control) => {
    const value = (control.value as string | null) ?? '';
    return value !== '' && value > today() ? { future: true } : null;
  };
}

/** fim >= inicio (strings ISO comparam lexicograficamente). */
export function dateOrderValidator(startKey: string, endKey: string): ValidatorFn {
  return (group) => {
    const start = (group.get(startKey)?.value as string | null) ?? '';
    const end = (group.get(endKey)?.value as string | null) ?? '';
    return start !== '' && end !== '' && end < start ? { dateOrder: true } : null;
  };
}

export function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return '';
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? '' : date.toLocaleString('pt-BR');
}

export function formatDate(iso: string | null | undefined): string {
  if (!iso) return '';
  const date = new Date(iso.length === 10 ? `${iso}T00:00:00` : iso);
  return Number.isNaN(date.getTime()) ? '' : date.toLocaleDateString('pt-BR');
}
