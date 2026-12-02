import { FormControl, FormGroup } from '@angular/forms';
import { ApiError } from '../../core/http/api-error';
import { dateOrderValidator, describeError, emptyToNull, httpUrlValidator, isStale, notFutureValidator, serverFieldErrors } from './candidate-util';
import { AnswerMap, emptyAnswers, missingRequired, remainingSeconds, textProblem, toPayload } from './assessments/answers';
import { validateResumeFile } from './profile/resumes-section';
import { AssessmentQuestion } from '../../api/candidate-types';

describe('candidate-util', () => {
  it('traduz codigos estaveis do backend e cai no generico sem vazar detalhe', () => {
    const known = new ApiError('conflict', 409, 'self_application', 'x');
    expect(describeError(known)).toContain('nao pode se candidatar');
    const unknown = new ApiError('conflict', 409, 'novo_codigo', 'detalhe interno');
    expect(describeError(unknown)).not.toContain('detalhe interno');
    expect(describeError(new Error('stack'))).toBe('Erro inesperado.');
  });

  it('412/428 sao "stale"; 409 nao', () => {
    expect(isStale(new ApiError('precondition_failed', 412, null, null))).toBe(true);
    expect(isStale(new ApiError('precondition_required', 428, null, null))).toBe(true);
    expect(isStale(new ApiError('conflict', 409, null, null))).toBe(false);
  });

  it('normaliza chaves de erro de campo para camelCase', () => {
    const error = new ApiError('validation', 400, null, null, { FullName: ['x'], city: ['y'] });
    expect(serverFieldErrors(error)).toEqual({ fullName: ['x'], city: ['y'] });
  });

  it('emptyToNull', () => {
    expect(emptyToNull('  ')).toBeNull();
    expect(emptyToNull(' a ')).toBe('a');
  });

  it('valida URL somente http/https, sem user-info', () => {
    const v = httpUrlValidator();
    expect(v(new FormControl('https://exemplo.com/p'))).toBeNull();
    expect(v(new FormControl(''))).toBeNull();
    expect(v(new FormControl('javascript:alert(1)'))).toEqual({ url: true });
    expect(v(new FormControl('https://user:pw@exemplo.com'))).toEqual({ url: true });
    expect(v(new FormControl('ftp://exemplo.com'))).toEqual({ url: true });
    expect(v(new FormControl('https://exemplo.com/a b'))).toEqual({ url: true });
  });

  it('datas: futuro e ordem', () => {
    const future = notFutureValidator(() => '2026-12-02');
    expect(future(new FormControl('2026-12-03'))).toEqual({ future: true });
    expect(future(new FormControl('2026-12-02'))).toBeNull();
    const group = new FormGroup({ a: new FormControl('2026-05-01'), b: new FormControl('2026-04-01') });
    expect(dateOrderValidator('a', 'b')(group)).toEqual({ dateOrder: true });
    group.patchValue({ b: '2026-06-01' });
    expect(dateOrderValidator('a', 'b')(group)).toBeNull();
  });

  it('curriculo: so PDF/DOCX ate 5 MB e nao vazio', () => {
    expect(validateResumeFile({ name: 'cv.PDF', size: 10 })).toBe('ok');
    expect(validateResumeFile({ name: 'cv.docx', size: 5 * 1024 * 1024 })).toBe('ok');
    expect(validateResumeFile({ name: 'cv.docx', size: 5 * 1024 * 1024 + 1 })).toBe('size');
    expect(validateResumeFile({ name: 'cv.exe', size: 10 })).toBe('type');
    expect(validateResumeFile({ name: 'cv.pdf', size: 0 })).toBe('empty');
  });
});

describe('assessment answers', () => {
  const q = (id: string, kind: string, required = true): AssessmentQuestion => ({ id, order: 1, kind, prompt: 'p', required, options: [] });
  const questions = [q('c', 'SingleChoice'), q('m', 'MultiChoice', false), q('s', 'ShortText'), q('l', 'LongText', false)];

  it('payload: opcoes so em escolha, texto so em texto, vazios omitidos', () => {
    const map: AnswerMap = {
      c: { selected: ['o1'], text: 'lixo' },
      m: { selected: [], text: '' },
      s: { selected: ['x'], text: 'curta' },
      l: { selected: [], text: '   ' },
    };
    expect(toPayload(questions, map)).toEqual([
      { questionId: 'c', selectedOptionIds: ['o1'] },
      { questionId: 's', text: 'curta' },
    ]);
  });

  it('obrigatorias pendentes', () => {
    const map = emptyAnswers(questions, [{ questionId: 'c', selectedOptionIds: ['o1'] }]);
    expect(missingRequired(questions, map)).toEqual(['s']);
  });

  it('limites de texto e quebra de linha em resposta curta', () => {
    expect(textProblem(q('s', 'ShortText'), 'a\nb')).toBe('newline');
    expect(textProblem(q('s', 'ShortText'), 'a'.repeat(501))).toBe('length');
    expect(textProblem(q('l', 'LongText'), 'a\nb')).toBeNull();
    expect(textProblem(q('l', 'LongText'), 'a'.repeat(4001))).toBe('length');
  });

  it('cronometro informativo nunca fica negativo', () => {
    const now = Date.parse('2026-01-01T00:00:10Z');
    expect(remainingSeconds('2026-01-01T00:01:00Z', now)).toBe(50);
    expect(remainingSeconds('2026-01-01T00:00:00Z', now)).toBe(0);
    expect(remainingSeconds(null, now)).toBeNull();
  });
});
