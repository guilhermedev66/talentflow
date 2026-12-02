import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { CandidateApplicationsApi } from '../../api/candidate-applications.api';
import { CandidateProfileApi } from '../../api/candidate-profile.api';
import { CandidateAssessmentsApi, CandidateInterviewsApi } from '../../api/candidate-engagement.api';
import { ProfileInput } from '../../api/candidate-types';
import { etagInterceptor } from '../../core/http/http-interceptors';

const INPUT: ProfileInput = { fullName: 'A', headline: '', summary: '', phone: null, city: null, state: null, country: null, visibility: 'Private' };

describe('candidate APIs (ETag / If-Match / Idempotency-Key)', () => {
  let ctrl: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(withInterceptors([etagInterceptor])), provideHttpClientTesting()] });
    ctrl = TestBed.inject(HttpTestingController);
  });
  afterEach(() => ctrl.verify());

  it('perfil: GET expoe o ETag; PUT de edicao envia If-Match; criacao nao envia', () => {
    const api = TestBed.inject(CandidateProfileApi);
    let etag: string | null = null;
    api.getProfile().subscribe((r) => (etag = r.etag));
    ctrl.expectOne('/api/candidates/me/profile').flush({ id: '1' }, { headers: { ETag: '"42"' } });
    expect(etag).toBe('"42"');

    api.saveProfile(INPUT, etag).subscribe();
    expect(ctrl.expectOne({ method: 'PUT', url: '/api/candidates/me/profile' }).request.headers.get('If-Match')).toBe('"42"');

    api.saveProfile(INPUT, null).subscribe();
    expect(ctrl.expectOne({ method: 'PUT', url: '/api/candidates/me/profile' }).request.headers.has('If-Match')).toBe(false);
  });

  it('curriculo: upload multipart com o campo "file"', () => {
    const api = TestBed.inject(CandidateProfileApi);
    api.uploadResume(new File(['x'], 'cv.pdf', { type: 'application/pdf' })).subscribe();
    const req = ctrl.expectOne('/api/candidates/me/resumes');
    expect(req.request.body instanceof FormData).toBe(true);
    expect((req.request.body as FormData).get('file')).toBeInstanceOf(File);
    req.flush({});
  });

  it('privacidade: senha so no corpo do POST', () => {
    const api = TestBed.inject(CandidateProfileApi);
    api.exportData('segredo-123').subscribe();
    const req = ctrl.expectOne('/api/candidates/me/data-export');
    expect(req.request.body).toEqual({ password: 'segredo-123' });
    expect(req.request.url).not.toContain('segredo');
    req.flush({});
  });

  it('candidatar: Idempotency-Key no cabecalho; retirar: If-Match', () => {
    const api = TestBed.inject(CandidateApplicationsApi);
    api.apply('job-1', { coverLetter: null, shareContactInfo: false, shareProfileDetails: false }, 'key-1').subscribe();
    expect(ctrl.expectOne('/api/jobs/job-1/applications').request.headers.get('Idempotency-Key')).toBe('key-1');

    api.withdraw('a1', '"7"', 'motivo').subscribe();
    const req = ctrl.expectOne('/api/candidates/me/applications/a1/withdraw');
    expect(req.request.headers.get('If-Match')).toBe('"7"');
    expect(req.request.body).toEqual({ reason: 'motivo' });
  });

  it('avaliacao: rascunho com If-Match, envio com Idempotency-Key, inicio aceita o aviso', () => {
    const api = TestBed.inject(CandidateAssessmentsApi);
    api.saveDraft('x', [], '"3"').subscribe();
    expect(ctrl.expectOne({ method: 'PUT', url: '/api/candidates/me/assessments/x/answers' }).request.headers.get('If-Match')).toBe('"3"');
    api.submit('x', [], 'k').subscribe();
    expect(ctrl.expectOne('/api/candidates/me/assessments/x/submit').request.headers.get('Idempotency-Key')).toBe('k');
    api.start('x').subscribe();
    expect(ctrl.expectOne('/api/candidates/me/assessments/x/start').request.body).toEqual({ acceptNotice: true });
  });

  it('entrevista: confirmar exige If-Match', () => {
    TestBed.inject(CandidateInterviewsApi).respond('i1', 'confirm', '"9"').subscribe();
    expect(ctrl.expectOne('/api/candidates/me/interviews/i1/confirm').request.headers.get('If-Match')).toBe('"9"');
  });
});
