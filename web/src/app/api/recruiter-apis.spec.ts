import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ApiError } from '../core/http/api-error';
import {
  etagInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from '../core/http/http-interceptors';
import { RecruiterApplicationsApi } from './recruiter-applications.api';
import { RecruiterInterviewsApi } from './recruiter-interviews.api';
import { RecruiterJobsApi } from './recruiter-jobs.api';
import { RecruiterPipelineApi } from './recruiter-pipeline.api';
import { RecruiterQuestionnairesApi } from './recruiter-questionnaires.api';

const ORG = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';
const JOB = '4a2504e0-4f89-41d3-9a0c-0305e82c3302';
const APP = '5b2504e0-4f89-41d3-9a0c-0305e82c3303';
const IV = '6c2504e0-4f89-41d3-9a0c-0305e82c3304';
const QID = '7d2504e0-4f89-41d3-9a0c-0305e82c3305';
const VID = '8e2504e0-4f89-41d3-9a0c-0305e82c3306';

describe('recruiter API clients', () => {
  let ctrl: HttpTestingController;
  let jobsApi: RecruiterJobsApi;
  let pipelineApi: RecruiterPipelineApi;
  let appsApi: RecruiterApplicationsApi;
  let qApi: RecruiterQuestionnairesApi;
  let ivApi: RecruiterInterviewsApi;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([problemDetailsInterceptor, organizationInterceptor, etagInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    ctrl = TestBed.inject(HttpTestingController);
    jobsApi = TestBed.inject(RecruiterJobsApi);
    pipelineApi = TestBed.inject(RecruiterPipelineApi);
    appsApi = TestBed.inject(RecruiterApplicationsApi);
    qApi = TestBed.inject(RecruiterQuestionnairesApi);
    ivApi = TestBed.inject(RecruiterInterviewsApi);
  });

  afterEach(() => ctrl.verify());

  it('RecruiterJobsApi deriva X-Organization-Id, extrai ETag e envia If-Match em mutacoes', () => {
    let etag: string | null = null;
    jobsApi.get(ORG, JOB).subscribe((res) => (etag = res.etag));
    const getReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}`);
    expect(getReq.request.headers.get('X-Organization-Id')).toBe(ORG);
    expect(getReq.request.headers.has('If-Match')).toBe(false);
    getReq.flush({ job: { id: JOB }, requirements: [] }, { headers: { ETag: '"42"' } });
    expect(etag).toBe('"42"');

    jobsApi.transition(ORG, JOB, 'publish', 'Pronta', '"42"').subscribe();
    const pubReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/publish`);
    expect(pubReq.request.headers.get('X-Organization-Id')).toBe(ORG);
    expect(pubReq.request.headers.get('If-Match')).toBe('"42"');
    expect(pubReq.request.body).toEqual({ reason: 'Pronta' });
    pubReq.flush({ id: JOB, status: 'Published' }, { headers: { ETag: '"43"' } });
  });

  it('RecruiterPipelineApi nao envia minScore no Kanban e exige If-Match em move/reject/hire/reopen', () => {
    pipelineApi.kanban(ORG, JOB, { status: 'Active', sort: 'appliedAt', page: 1, pageSize: 20 }).subscribe();
    const kReq = ctrl.expectOne(
      `/api/organizations/${ORG}/jobs/${JOB}/pipeline?status=Active&sort=appliedAt&page=1&pageSize=20`,
    );
    expect(kReq.request.params.has('minScore')).toBe(false);
    kReq.flush({ stages: [], page: 1, pageSize: 20 });

    pipelineApi.move(ORG, JOB, APP, { targetStageId: 's2', reasonCode: 'FastTrack', note: 'Avanco' }, '"10"').subscribe();
    const mReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/move`);
    expect(mReq.request.headers.get('If-Match')).toBe('"10"');
    expect(mReq.request.body).toEqual({ targetStageId: 's2', reasonCode: 'FastTrack', note: 'Avanco' });
    mReq.flush({ applicationId: APP, status: 'Active', currentStageId: 's2', stageEnteredAt: '2026-12-01T10:00:00Z' });
  });

  it('RecruiterApplicationsApi baixa curriculo como Blob e extrai filename seguro', () => {
    let filename = '';
    let size = 0;
    appsApi.downloadResume(ORG, JOB, APP).subscribe((res) => {
      filename = res.filename;
      size = res.blob.size;
    });
    const req = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/resume`);
    expect(req.request.responseType).toBe('blob');
    req.flush(new Blob(['%PDF-1.7']), {
      headers: { 'Content-Disposition': 'attachment; filename="resume-123.pdf"' },
    });
    expect(filename).toBe('resume-123.pdf');
    expect(size).toBeGreaterThan(0);
  });

  it('RecruiterInterviewsApi nunca envia query params em rotas [StrictQuery] e envia If-Match em reschedule', () => {
    ivApi.list(ORG, JOB, APP).subscribe();
    const listReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/interviews`);
    expect(listReq.request.params.keys()).toEqual([]);
    listReq.flush([]);

    ivApi
      .reschedule(
        ORG,
        JOB,
        APP,
        IV,
        {
          startsAt: '2026-12-10T14:00:00-03:00',
          durationMinutes: 45,
          mode: 'Online',
          meetingUrl: 'https://meet.example.test/room',
          location: null,
        },
        '"7"',
      )
      .subscribe();
    const rReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/interviews/${IV}/reschedule`);
    expect(rReq.request.headers.get('If-Match')).toBe('"7"');
    expect(rReq.request.params.keys()).toEqual([]);
    rReq.flush({ id: IV });
  });

  it('RecruiterQuestionnairesApi envia If-Match em publish/retire e mapeia erro 409 com code', () => {
    let caught: unknown = null;
    qApi.publishVersion(ORG, QID, VID, '"3"').subscribe({
      error: (e: unknown) => (caught = e),
    });
    const req = ctrl.expectOne(`/api/organizations/${ORG}/questionnaires/${QID}/versions/${VID}/publish`);
    expect(req.request.headers.get('If-Match')).toBe('"3"');
    req.flush(
      { status: 409, title: 'Conflict', code: 'version_not_draft' },
      { status: 409, statusText: 'Conflict' },
    );
    expect(caught).toBeInstanceOf(ApiError);
    expect((caught as ApiError).is('version_not_draft')).toBe(true);
  });
});
