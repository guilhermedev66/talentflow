import { HttpClient, HttpContext, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth.service';
import { TokenStore } from '../auth/token-store';
import { ApiError } from './api-error';
import {
  authInterceptor,
  etagInterceptor,
  noStoreInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from './http-interceptors';
import { IF_MATCH } from './http-tokens';

const ORG = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';
const tokens = (access: string, refresh: string, ttlMs = 600_000) => ({
  tokens: { accessToken: access, refreshToken: refresh, accessTokenExpiresAt: new Date(Date.now() + ttlMs).toISOString() },
  user: { id: 'u', email: 'a@b.c', displayName: 'A', globalRole: 'Candidate' },
});

describe('http interceptors', () => {
  let http: HttpClient;
  let ctrl: HttpTestingController;
  let auth: AuthService;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: '**', children: [] }]),
        provideHttpClient(
          withInterceptors([problemDetailsInterceptor, noStoreInterceptor, organizationInterceptor, etagInterceptor, authInterceptor]),
        ),
        provideHttpClientTesting(),
      ],
    });
    http = TestBed.inject(HttpClient);
    ctrl = TestBed.inject(HttpTestingController);
    auth = TestBed.inject(AuthService);
  });

  afterEach(() => ctrl.verify());

  function signIn(): void {
    auth.login('a@b.c', 'senha-longa-123').subscribe();
    ctrl.expectOne('/api/auth/login').flush(tokens('access-1', 'refresh-1'));
  }

  it('X-Organization-Id vem da URL da organizacao, e so dela', () => {
    http.get(`/api/organizations/${ORG}/jobs`).subscribe();
    expect(ctrl.expectOne(`/api/organizations/${ORG}/jobs`).request.headers.get('X-Organization-Id')).toBe(ORG);

    http.get('/api/organizations').subscribe();
    expect(ctrl.expectOne('/api/organizations').request.headers.has('X-Organization-Id')).toBe(false);

    http.get('/api/jobs').subscribe();
    expect(ctrl.expectOne('/api/jobs').request.headers.has('X-Organization-Id')).toBe(false);
  });

  it('If-Match so quando informado via contexto, e nunca em GET', () => {
    http.post('/api/organizations/x', {}, { context: new HttpContext().set(IF_MATCH, '"123"') }).subscribe();
    expect(ctrl.expectOne('/api/organizations/x').request.headers.get('If-Match')).toBe('"123"');

    http.post('/api/other', {}).subscribe();
    expect(ctrl.expectOne('/api/other').request.headers.has('If-Match')).toBe(false);
  });

  it('nao envia Bearer a hosts externos', () => {
    signIn();
    http.get('https://example.com/x').subscribe();
    expect(ctrl.expectOne('https://example.com/x').request.headers.has('Authorization')).toBe(false);
  });

  it('access token fica so em memoria; refresh no TokenStore', () => {
    signIn();
    expect(auth.accessToken()).toBe('access-1');
    expect(TestBed.inject(TokenStore).read()).toBe('refresh-1');
    expect(Object.values(localStorage).join('|')).not.toContain('access-1');
  });

  it('401 concorrentes disparam UM refresh e cada requisicao e reenviada uma vez', () => {
    signIn();
    const results: string[] = [];
    http.get('/api/a').subscribe({ next: () => results.push('a') });
    http.get('/api/b').subscribe({ next: () => results.push('b') });
    const a = ctrl.expectOne('/api/a');
    const b = ctrl.expectOne('/api/b');
    expect(a.request.headers.get('Authorization')).toBe('Bearer access-1');
    a.flush(null, { status: 401, statusText: 'Unauthorized' });
    b.flush(null, { status: 401, statusText: 'Unauthorized' });

    const refresh = ctrl.expectOne('/api/auth/refresh');
    expect(refresh.request.body).toEqual({ refreshToken: 'refresh-1' });
    expect(refresh.request.headers.has('Authorization')).toBe(false);
    refresh.flush(tokens('access-2', 'refresh-2'));

    const retryA = ctrl.expectOne('/api/a');
    const retryB = ctrl.expectOne('/api/b');
    expect(retryA.request.headers.get('Authorization')).toBe('Bearer access-2');
    retryA.flush({});
    retryB.flush({});
    expect(results.sort()).toEqual(['a', 'b']);
    expect(TestBed.inject(TokenStore).read()).toBe('refresh-2');
  });

  it('um segundo 401 apos o reenvio nao entra em laco e vira ApiError unauthorized', () => {
    signIn();
    let error: unknown;
    http.get('/api/a').subscribe({ error: (e) => (error = e) });
    ctrl.expectOne('/api/a').flush(null, { status: 401, statusText: 'x' });
    ctrl.expectOne('/api/auth/refresh').flush(tokens('access-2', 'refresh-2'));
    ctrl.expectOne('/api/a').flush(null, { status: 401, statusText: 'x' });
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).kind).toBe('unauthorized');
  });

  it('falha no refresh limpa a sessao', () => {
    signIn();
    let error: unknown;
    http.get('/api/a').subscribe({ error: (e) => (error = e) });
    ctrl.expectOne('/api/a').flush(null, { status: 401, statusText: 'x' });
    ctrl.expectOne('/api/auth/refresh').flush(null, { status: 401, statusText: 'x' });
    expect(error).toBeInstanceOf(ApiError);
    expect(auth.isAuthenticated()).toBe(false);
    expect(auth.accessToken()).toBeNull();
    expect(TestBed.inject(TokenStore).read()).toBeNull();
  });

  it('renova antes de expirar (token a menos de 15s do fim)', () => {
    auth.login('a@b.c', 'senha-longa-123').subscribe();
    ctrl.expectOne('/api/auth/login').flush(tokens('access-1', 'refresh-1', 5_000));
    http.get('/api/a').subscribe();
    ctrl.expectOne('/api/auth/refresh').flush(tokens('access-2', 'refresh-2'));
    expect(ctrl.expectOne('/api/a').request.headers.get('Authorization')).toBe('Bearer access-2');
  });

  it('412 e 429 viram erros tipados', () => {
    let e412: ApiError | undefined;
    let e429: ApiError | undefined;
    http.put('/api/x', {}).subscribe({ error: (e) => (e412 = e) });
    ctrl.expectOne('/api/x').flush({ title: 'Precondition Failed' }, { status: 412, statusText: 'x' });
    http.post('/api/y', {}).subscribe({ error: (e) => (e429 = e) });
    ctrl.expectOne('/api/y').flush({}, { status: 429, statusText: 'x', headers: { 'Retry-After': '7' } });
    expect(e412?.kind).toBe('precondition_failed');
    expect(e429?.retryAfterSeconds).toBe(7);
  });
});
