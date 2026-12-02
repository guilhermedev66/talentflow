import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { AdminAnalyticsApi } from '../../api/admin-analytics.api';
import { AdminInvitationsApi } from '../../api/admin-invitations.api';
import { AdminOrganizationsApi } from '../../api/admin-organizations.api';
import { AdminAuditApi } from '../../api/admin-audit.api';
import { AnalyticsPage } from './analytics';
import { isPlausibleInviteToken } from './admin-page-support';
import { OrgPickerPage } from './org-picker';
import { orgGuard } from '../../core/auth/guards';
import { OrgContext } from '../../core/auth/org-context';

describe('admin API clients', () => {
  let http: HttpTestingController;
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  it('cria organizacao com os campos contratados', () => {
    TestBed.inject(AdminOrganizationsApi).create({ name: 'Equipe', slug: 'equipe' }).subscribe();
    const request = http.expectOne({ method: 'POST', url: '/api/organizations' });
    expect(request.request.body).toEqual({ name: 'Equipe', slug: 'equipe' });
    request.flush({ id: 'o1', name: 'Equipe', slug: 'equipe', role: 'OrganizationAdmin', createdAt: '2026-01-01T00:00:00Z' });
  });

  it('aceita convite envia token somente no body e nunca na URL', () => {
    const token = 'AbC_123-xyz';
    TestBed.inject(AdminInvitationsApi).accept(token).subscribe();
    const request = http.expectOne({ method: 'POST', url: '/api/invitations/accept' });
    expect(request.request.urlWithParams).not.toContain(token);
    expect(request.request.body).toEqual({ token });
    request.flush({ accepted: true });
  });

  it('constrange o cliente de auditoria a enviar janela, cursor opaco e tamanho da pagina', () => {
    TestBed.inject(AdminAuditApi).list('o1', { from: '2026-01-01T00:00:00Z', to: '2026-02-01T00:00:00Z', cursor: 'opaque', pageSize: 25 }).subscribe();
    const request = http.expectOne(r => r.url === '/api/organizations/o1/audit-events');
    expect(request.request.params.get('cursor')).toBe('opaque');
    expect(request.request.params.get('pageSize')).toBe('25');
    request.flush({ from: '', to: '', items: [], nextCursor: null });
  });
});

describe('admin forms, privacy rendering and route guards', () => {
  it('valida campos de organizacao antes de enviar', async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: AdminOrganizationsApi, useValue: { list: () => of([]) } }] });
    const fixture = TestBed.createComponent(OrgPickerPage);
    fixture.componentInstance.form.setValue({ name: 'Equipe', slug: 'Equipe!' });
    expect(fixture.componentInstance.form.invalid).toBe(true);
    fixture.componentInstance.form.setValue({ name: 'Equipe', slug: 'equipe-time' });
    expect(fixture.componentInstance.form.valid).toBe(true);
    await fixture.whenStable();
  });

  it('suprime metricas ocultas e ausentes sem computar valor', async () => {
    const empty = { window: { period: '30d', from: '', to: '' }, applications: { suppressed: true }, hires: { suppressed: false, count: 7 }, interviews: { suppressed: false, count: 0 } };
    const api = { jobs: () => of({ items: [], page: 1, pageSize: 50, total: 0 }), overview: () => of(empty), interviews: () => of({ window: empty.window, total: { suppressed: true }, byStatus: [] }) };
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: AdminAnalyticsApi, useValue: api }] });
    const fixture = TestBed.createComponent(AnalyticsPage);
    expect(fixture.componentInstance.metric({ suppressed: true })).toContain('insuficientes');
    expect(fixture.componentInstance.metric({ suppressed: false })).toContain('insuficientes');
    expect(fixture.componentInstance.metric({ suppressed: false, count: 7 })).toBe('7');
    await fixture.whenStable();
  });

  it('orgGuard permite membro ativo e nega papel fora do allowlist da pagina', async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: OrgContext, useValue: { roleIn: async () => 'Recruiter' } }] });
    const route = { paramMap: convertToParamMap({ orgId: 'o1' }), data: { orgRoles: ['OrganizationAdmin'] } };
    const state = { url: '/org/o1/membros' };
    const result = await TestBed.runInInjectionContext(() => orgGuard(route as never, state as never));
    expect(result).not.toBe(true);
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: OrgContext, useValue: { roleIn: async () => 'OrganizationAdmin' } }] });
    const allowed = await TestBed.runInInjectionContext(() => orgGuard(route as never, state as never));
    expect(allowed).toBe(true);
  });

  it('valida o formato do token sem guardar valores malformados', () => {
    expect(isPlausibleInviteToken('A_b-123')).toBe(true);
    expect(isPlausibleInviteToken('bad/token')).toBe(false);
    expect(isPlausibleInviteToken('x'.repeat(129))).toBe(false);
  });
});
