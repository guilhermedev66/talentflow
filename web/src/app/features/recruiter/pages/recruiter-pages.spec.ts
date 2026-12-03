import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { OrgContext } from '../../../core/auth/org-context';
import {
  etagInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from '../../../core/http/http-interceptors';
import { RecruiterInterviewsPanelComponent } from '../recruiter-interviews-panel';
import { RecruiterApplicationDetailPage } from './recruiter-application-detail.page';
import { RecruiterJobsPage } from './recruiter-jobs.page';
import { RecruiterPipelinePage } from './recruiter-pipeline.page';
import { RecruiterQuestionnairesPage } from './recruiter-questionnaires.page';

const ORG = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';
const JOB = '4a2504e0-4f89-41d3-9a0c-0305e82c3302';
const APP = '5b2504e0-4f89-41d3-9a0c-0305e82c3303';

function configure(params: Record<string, string>) {
  const orgContextStub = {
    roleIn: () => Promise.resolve('OrganizationAdmin'),
  };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(withInterceptors([problemDetailsInterceptor, organizationInterceptor, etagInterceptor])),
      provideHttpClientTesting(),
      { provide: OrgContext, useValue: orgContextStub },
      { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap(params) } } },
    ],
  });
}

describe('recruiter portal pages', () => {
  let ctrl: HttpTestingController;

  afterEach(() => ctrl?.verify());

  it('RecruiterJobsPage lista vagas, seleciona com ETag e exibe alerta em 412', () => {
    configure({ orgId: ORG });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RecruiterJobsPage);
    fixture.detectChanges();

    ctrl.expectOne(`/api/organizations/${ORG}/jobs?page=1&pageSize=20`).flush({
      items: [
        {
          id: JOB,
          title: 'Backend .NET',
          description: 'Desc',
          location: 'SP',
          workMode: 'Remote',
          employmentType: 'FullTime',
          seniority: 'Senior',
          salaryMin: null,
          salaryMax: null,
          currency: null,
          showSalary: false,
          status: 'Draft',
          createdAt: '2026-12-01T10:00:00Z',
          updatedAt: '2026-12-01T10:00:00Z',
          publishedAt: null,
          closedAt: null,
          closesAt: null,
        },
      ],
      page: 1,
      pageSize: 20,
      total: 1,
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Backend .NET');

    // Seleciona vaga para editar
    const editBtn = fixture.nativeElement.querySelector('ul.tf-list button') as HTMLButtonElement;
    editBtn.click();
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}`).flush(
      {
        job: {
          id: JOB,
          title: 'Backend .NET',
          description: 'Desc',
          location: 'SP',
          workMode: 'Remote',
          employmentType: 'FullTime',
          seniority: 'Senior',
          salaryMin: null,
          salaryMax: null,
          currency: null,
          showSalary: false,
          status: 'Draft',
          createdAt: '2026-12-01T10:00:00Z',
          updatedAt: '2026-12-01T10:00:00Z',
          publishedAt: null,
          closedAt: null,
          closesAt: null,
        },
        requirements: [],
      },
      { headers: { ETag: '"11"' } },
    );
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/history?page=1&pageSize=20`).flush({
      items: [],
      page: 1,
      pageSize: 20,
      total: 0,
    });
    fixture.detectChanges();

    // Tenta publicar e simula 412 (ETag obsoleto)
    const buttons = Array.from(fixture.nativeElement.querySelectorAll('button')) as HTMLButtonElement[];
    const publishBtn = buttons.find((b) => b.textContent?.includes('Publicar'))!;
    publishBtn.click();
    const pubReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/publish`);
    expect(pubReq.request.headers.get('If-Match')).toBe('"11"');
    pubReq.flush({ status: 412, title: 'Modified' }, { status: 412, statusText: 'Precondition Failed' });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Recarregue');
  });

  it('RecruiterPipelinePage renderiza colunas sem ranking e move candidatura com If-Match', () => {
    configure({ orgId: ORG, jobId: JOB });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RecruiterPipelinePage);
    fixture.detectChanges();

    ctrl
      .expectOne(`/api/organizations/${ORG}/jobs/${JOB}/pipeline?status=Active&sort=stageEnteredAt&page=1&pageSize=20`)
      .flush({
        stages: [
          {
            id: 's1',
            name: 'Inscricao',
            order: 1,
            kind: 'Application',
            visibleToCandidate: true,
            count: 1,
            countCapped: false,
            hasMore: false,
            cards: [
              {
                applicationId: APP,
                fullName: 'Maria Silva',
                headline: 'Engenheira',
                city: 'SP',
                state: 'SP',
                country: 'BR',
                appliedAt: '2026-12-01T10:00:00Z',
                stageEnteredAt: '2026-12-01T10:00:00Z',
                status: 'Active',
              },
            ],
          },
          {
            id: 's2',
            name: 'Entrevista',
            order: 2,
            kind: 'Interview',
            visibleToCandidate: true,
            count: 0,
            countCapped: false,
            hasMore: false,
            cards: [],
          },
        ],
        page: 1,
        pageSize: 20,
      });
    fixture.detectChanges();
    const html = fixture.nativeElement.textContent as string;
    expect(html).toContain('Maria Silva');
    expect(html).toContain('Nao ha ranking');

    // Abre painel de acoes -> busca ETag da candidatura
    const actionBtn = Array.from(fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>).find(
      (b) => b.textContent?.trim() === 'Acoes',
    )!;
    actionBtn.click();
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}`).flush(
      { id: APP, status: 'Active' },
      { headers: { ETag: '"99"' } },
    );
    fixture.detectChanges();

    // Confirma movimentacao -> deve enviar If-Match "99"
    const confirmBtn = Array.from(
      fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>,
    ).find((b) => b.textContent?.includes('Confirmar acao'))!;
    confirmBtn.click();
    const moveReq = ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/move`);
    expect(moveReq.request.headers.get('If-Match')).toBe('"99"');
    expect(moveReq.request.body.targetStageId).toBe('s2');
    moveReq.flush({ applicationId: APP, status: 'Active', currentStageId: 's2', stageEnteredAt: '2026-12-01T11:00:00Z' });
    ctrl
      .expectOne(`/api/organizations/${ORG}/jobs/${JOB}/pipeline?status=Active&sort=stageEnteredAt&page=1&pageSize=20`)
      .flush({ stages: [], page: 1, pageSize: 20 });
  });

  it('RecruiterApplicationDetailPage respeita RevealTo (oculta Details/Contact quando null) e exibe anti-ancoragem', () => {
    configure({ orgId: ORG, jobId: JOB, applicationId: APP });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RecruiterApplicationDetailPage);
    fixture.detectChanges();

    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}`).flush(
      {
        id: APP,
        status: 'Active',
        appliedAt: '2026-12-01T10:00:00Z',
        withdrawnAt: null,
        jobTitle: 'Backend .NET',
        coverLetter: 'Ola equipe',
        core: { fullName: 'Joao Pereira', headline: 'Dev' },
        details: null,
        contact: null,
        resume: { contentType: 'application/pdf', sizeBytes: 12000, sha256: 'a'.repeat(64), downloadable: false },
        events: [],
        consent: { shareContactInfo: false, shareProfileDetails: false, consentAt: '2026-12-01T10:00:00Z' },
        currentStage: { id: 's1', name: 'Triagem', order: 2, kind: 'ResumeScreening' },
        stageEnteredAt: '2026-12-01T10:00:00Z',
        reopenCount: 0,
        movements: [],
      },
      { headers: { ETag: '"5"' } },
    );
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/stages`).flush([]);
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/notes`).flush([]);
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/evaluations`).flush({ items: [], summary: [] });
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/assessments`).flush([]);
    ctrl.expectOne(`/api/organizations/${ORG}/questionnaires?page=1&pageSize=50`).flush({
      items: [],
      page: 1,
      pageSize: 50,
      hasMore: false,
    });
    fixture.detectChanges();

    // Child interviews panel loads after detail() becomes truthy
    ctrl.expectOne(`/api/organizations/${ORG}/interviewers?page=1&pageSize=50`).flush({
      items: [],
      page: 1,
      pageSize: 50,
      hasMore: false,
    });
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/interviews`).flush([]);
    fixture.detectChanges();

    const text = fixture.nativeElement.textContent as string;
    expect(text).toContain('Joao Pereira');
    expect(text).toContain('Detalhes do perfil nao exibidos');
    expect(text).toContain('Dados de contato nao exibidos');
    expect(text).toContain('Regra anti-ancoragem');
    expect(text).toContain('Curriculo indisponivel');
  });

  it('RecruiterQuestionnairesPage limpa opcoes ocultas ao trocar questao para texto e permite criar', () => {
    configure({ orgId: ORG });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RecruiterQuestionnairesPage);
    fixture.detectChanges();

    ctrl.expectOne(`/api/organizations/${ORG}/questionnaires?page=1&pageSize=20`).flush({
      items: [],
      page: 1,
      pageSize: 20,
      hasMore: false,
    });
    fixture.detectChanges();

    const newBtn = Array.from(fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>).find(
      (b) => b.textContent?.includes('Novo questionario'),
    )!;
    newBtn.click();
    fixture.detectChanges();

    const titleInput = fixture.nativeElement.querySelector('#q-title') as HTMLInputElement;
    titleInput.value = 'Questionario Discursivo';
    titleInput.dispatchEvent(new Event('input'));

    const kindSelect = fixture.nativeElement.querySelector('#q-kind-0') as HTMLSelectElement;
    kindSelect.value = 'ShortText';
    kindSelect.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    const promptInput = fixture.nativeElement.querySelector('#q-prompt-0') as HTMLTextAreaElement;
    promptInput.value = 'Explique o que e idempotencia.';
    promptInput.dispatchEvent(new Event('input'));
    fixture.detectChanges();

    const form = fixture.nativeElement.querySelector('form') as HTMLFormElement;
    form.dispatchEvent(new Event('submit'));

    const createReq = ctrl.expectOne(`/api/organizations/${ORG}/questionnaires`);
    expect(createReq.request.method).toBe('POST');
    expect(createReq.request.body.questions).toEqual([
      { kind: 'ShortText', prompt: 'Explique o que e idempotencia.', required: true, points: null, options: [] },
    ]);
    createReq.flush(
      {
        id: 'q1',
        title: 'Questionario Discursivo',
        version: {
          id: 'v1',
          questionnaireId: 'q1',
          number: 1,
          status: 'Draft',
          title: 'Questionario Discursivo',
          timeLimitMinutes: null,
          createdAt: '2026-12-01T10:00:00Z',
          updatedAt: '2026-12-01T10:00:00Z',
          publishedAt: null,
          retiredAt: null,
          questions: [],
        },
      },
      { status: 201, statusText: 'Created', headers: { ETag: '"1"' } },
    );
    ctrl.expectOne(`/api/organizations/${ORG}/questionnaires?page=1&pageSize=20`).flush({
      items: [],
      page: 1,
      pageSize: 20,
      hasMore: false,
    });
    ctrl.expectOne(`/api/organizations/${ORG}/questionnaires/q1`).flush({
      id: 'q1',
      title: 'Questionario Discursivo',
      createdAt: '2026-12-01T10:00:00Z',
      archivedAt: null,
      versions: [],
    });
  });

  it('RecruiterInterviewsPanelComponent renderiza apenas meetingUrl HTTPS sem credenciais', () => {
    configure({ orgId: ORG, jobId: JOB, applicationId: APP });
    ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RecruiterInterviewsPanelComponent);
    fixture.componentRef.setInput('orgId', ORG);
    fixture.componentRef.setInput('jobId', JOB);
    fixture.componentRef.setInput('applicationId', APP);
    fixture.detectChanges();

    ctrl.expectOne(`/api/organizations/${ORG}/interviewers?page=1&pageSize=50`).flush({
      items: [],
      page: 1,
      pageSize: 50,
      hasMore: false,
    });
    ctrl.expectOne(`/api/organizations/${ORG}/jobs/${JOB}/applications/${APP}/interviews`).flush([
      {
        id: 'iv-http',
        applicationId: APP,
        startsAt: '2026-12-20T14:00:00Z',
        endsAt: '2026-12-20T15:00:00Z',
        durationMinutes: 60,
        mode: 'Online',
        location: null,
        meetingUrl: 'http://insecure.example.com/room',
        status: 'Proposed',
        version: 1,
        createdAt: '2026-12-01T10:00:00Z',
        participants: [],
      },
      {
        id: 'iv-creds',
        applicationId: APP,
        startsAt: '2026-12-21T14:00:00Z',
        endsAt: '2026-12-21T15:00:00Z',
        durationMinutes: 60,
        mode: 'Online',
        location: null,
        meetingUrl: 'https://user:pass@meet.example.com/room',
        status: 'Proposed',
        version: 1,
        createdAt: '2026-12-01T10:00:00Z',
        participants: [],
      },
      {
        id: 'iv-ok',
        applicationId: APP,
        startsAt: '2026-12-22T14:00:00Z',
        endsAt: '2026-12-22T15:00:00Z',
        durationMinutes: 60,
        mode: 'Online',
        location: null,
        meetingUrl: 'https://meet.example.com/valid-room',
        status: 'Proposed',
        version: 1,
        createdAt: '2026-12-01T10:00:00Z',
        participants: [],
      },
    ]);
    fixture.detectChanges();

    const links = Array.from(fixture.nativeElement.querySelectorAll('a') as NodeListOf<HTMLAnchorElement>);
    expect(links.map((a) => a.getAttribute('href'))).toEqual(['https://meet.example.com/valid-room']);
    expect(links[0].getAttribute('rel')).toBe('noopener noreferrer nofollow');
  });
});
