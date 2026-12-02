import { FormControl, FormGroup } from '@angular/forms';
import { ApiError } from '../../core/http/api-error';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from './recruiter-errors';
import {
  httpsMeetingUrlValidator,
  localDatetimeToIsoWithOffset,
  safeHttpUrl,
  salaryRangeValidator,
} from './recruiter-validators';

describe('recruiter validators & errors', () => {
  it('httpsMeetingUrlValidator aceita https valido e rejeita http, barra invertida, @ e porta', () => {
    expect(httpsMeetingUrlValidator(new FormControl('https://meet.example.test/sala-1', { nonNullable: true }))).toBeNull();
    expect(httpsMeetingUrlValidator(new FormControl('http://meet.example.test/sala-1', { nonNullable: true }))).toEqual({
      meetingUrl: true,
    });
    expect(httpsMeetingUrlValidator(new FormControl('https://evil.com\\@meet.example.test', { nonNullable: true }))).toEqual({
      meetingUrl: true,
    });
    expect(httpsMeetingUrlValidator(new FormControl('https://@meet.example.test/sala', { nonNullable: true }))).toEqual({
      meetingUrl: true,
    });
    expect(httpsMeetingUrlValidator(new FormControl('https://meet.example.test:8443/sala', { nonNullable: true }))).toEqual({
      meetingUrl: true,
    });
  });

  it('safeHttpUrl bloqueia javascript:, data: e barra invertida', () => {
    expect(safeHttpUrl('https://github.com/org')).toBe('https://github.com/org');
    expect(safeHttpUrl('javascript:alert(1)')).toBeNull();
    expect(safeHttpUrl('data:text/html,<script>1</script>')).toBeNull();
    expect(safeHttpUrl('https://evil.com\\path')).toBeNull();
  });

  it('localDatetimeToIsoWithOffset gera formato ISO-8601 aceito pelo regex do backend', () => {
    const backendOffsetRegex = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})$/;
    const utc = localDatetimeToIsoWithOffset('2026-12-10T14:30', 0);
    const brt = localDatetimeToIsoWithOffset('2026-12-10T14:30', 180);
    expect(utc).toBe('2026-12-10T14:30:00Z');
    expect(brt).toBe('2026-12-10T14:30:00-03:00');
    expect(backendOffsetRegex.test(utc!)).toBe(true);
    expect(backendOffsetRegex.test(brt!)).toBe(true);
    expect(localDatetimeToIsoWithOffset('invalido')).toBeNull();
  });

  it('salaryRangeValidator exige salario maximo >= minimo e moeda de 3 letras', () => {
    const valid = new FormGroup(
      {
        salaryMin: new FormControl(5000),
        salaryMax: new FormControl(8000),
        currency: new FormControl('BRL'),
      },
      { validators: [salaryRangeValidator] },
    );
    expect(valid.valid).toBe(true);

    const inverted = new FormGroup(
      {
        salaryMin: new FormControl(9000),
        salaryMax: new FormControl(5000),
        currency: new FormControl('BRL'),
      },
      { validators: [salaryRangeValidator] },
    );
    expect(inverted.errors).toEqual({ salaryRange: true });

    const noCurrency = new FormGroup(
      {
        salaryMin: new FormControl(5000),
        salaryMax: new FormControl(''),
        currency: new FormControl(''),
      },
      { validators: [salaryRangeValidator] },
    );
    expect(noCurrency.errors).toEqual({ salaryRange: true });
  });

  it('recruiterErrorMessage traduz codigos estaveis, detecta 412/428 e normaliza fieldErrors', () => {
    const conflict = new ApiError('conflict', 409, 'stage_in_use', 'raw server title');
    expect(recruiterErrorMessage(conflict)).toContain('etapa');
    expect(recruiterErrorMessage(conflict)).not.toContain('raw server title');

    const stale = new ApiError('precondition_failed', 412, null, null);
    expect(isPreconditionError(stale)).toBe(true);

    const validation = new ApiError('validation', 400, null, null, { Title: ['Obrigatorio'], StartsAt: ['Invalido'] });
    expect(normalizeFieldErrors(validation)).toEqual({ title: ['Obrigatorio'], startsAt: ['Invalido'] });
  });
});
