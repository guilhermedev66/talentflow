import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { kindFromStatus, parseRetryAfter, toApiError } from './api-error';
import { errorMessage } from './error-message';

describe('toApiError', () => {
  it('mapeia Problem Details com code e erros de campo, sem expor o corpo bruto', () => {
    const response = new HttpErrorResponse({
      status: 400,
      error: { title: 'Validation', code: 'x', errors: { Email: ['invalido'], Bad: 'nope' }, detail: 'segredo' },
    });
    const error = toApiError(response);
    expect(error.kind).toBe('validation');
    expect(error.fieldErrors).toEqual({ Email: ['invalido'] });
    expect(error.is('x')).toBe(true);
    expect(JSON.stringify(error)).not.toContain('segredo');
  });

  it('429 carrega Retry-After e gera mensagem com segundos', () => {
    const response = new HttpErrorResponse({ status: 429, headers: new HttpHeaders({ 'Retry-After': '42' }), error: null });
    const error = toApiError(response);
    expect(error.kind).toBe('rate_limited');
    expect(error.retryAfterSeconds).toBe(42);
    expect(errorMessage(error)).toContain('42s');
  });

  it('classifica status relevantes', () => {
    expect(kindFromStatus(0)).toBe('network');
    expect(kindFromStatus(412)).toBe('precondition_failed');
    expect(kindFromStatus(428)).toBe('precondition_required');
    expect(kindFromStatus(503)).toBe('server');
  });

  it('interpreta Retry-After como data HTTP e rejeita lixo', () => {
    const now = Date.parse('2026-01-01T00:00:00Z');
    expect(parseRetryAfter('Thu, 01 Jan 2026 00:00:30 GMT', now)).toBe(30);
    expect(parseRetryAfter('abc', now)).toBeNull();
    expect(parseRetryAfter(null, now)).toBeNull();
  });

  it('erro nao tipado vira mensagem generica', () => {
    expect(errorMessage(new Error('stack secreto'))).toBe('Erro inesperado.');
  });
});
