import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Observable } from 'rxjs';
import {
  authInterceptor,
  etagInterceptor,
  noStoreInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from '../http/http-interceptors';
import { AuthService } from './auth.service';
import { OrgContext } from './org-context';
import { TokenStore } from './token-store';

const ORG_A = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';

const authPayload = (userId: string, access: string, refresh: string, ttlMs = 600_000) => ({
  tokens: {
    accessToken: access,
    refreshToken: refresh,
    accessTokenExpiresAt: new Date(Date.now() + ttlMs).toISOString(),
  },
  user: { id: userId, email: `${userId}@example.test`, displayName: userId, globalRole: 'Candidate' },
});

describe('M10 review F3, F5, F6 (IMPORTANT): session lifecycle, OrgContext isolation, restore and logout', () => {
  let ctrl: HttpTestingController;
  let auth: AuthService;
  let orgContext: OrgContext;
  let store: TokenStore;
  let router: Router;

  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: '**', children: [] }]),
        provideHttpClient(
          withInterceptors([problemDetailsInterceptor, noStoreInterceptor, organizationInterceptor, etagInterceptor, authInterceptor]),
        ),
        provideHttpClientTesting(),
      ],
    });
    ctrl = TestBed.inject(HttpTestingController);
    auth = TestBed.inject(AuthService);
    orgContext = TestBed.inject(OrgContext);
    store = TestBed.inject(TokenStore);
    router = TestBed.inject(Router);
  });

  afterEach(() => {
    ctrl.verify();
    localStorage.clear();
    sessionStorage.clear();
  });

  it('F3: clearing session on refresh failure must reset OrgContext so User B never inherits User A roles', async () => {
    auth.login('user-a@example.test', 'senha-longa-1234').subscribe();
    ctrl.expectOne('/api/auth/login').flush(authPayload('user-a', 'access-a', 'refresh-a'));

    const loadPromise = orgContext.load();
    ctrl.expectOne('/api/organizations').flush([
      { id: ORG_A, name: 'Org A', slug: 'org-a', role: 'OrganizationAdmin', createdAt: '2026-01-01T00:00:00Z' },
    ]);
    await loadPromise;
    expect(orgContext.organizations()?.length).toBe(1);

    // Session expires on refresh failure -> clearSession()
    auth.refresh().subscribe({ error: () => undefined });
    ctrl.expectOne('/api/auth/refresh').flush(null, { status: 401, statusText: 'Unauthorized' });

    expect(orgContext.organizations()).toBeNull();

    // User B signs in and checks roleIn(ORG_A): must query server for User B, never return User A's cached admin role
    auth.login('user-b@example.test', 'senha-longa-1234').subscribe();
    ctrl.expectOne('/api/auth/login').flush(authPayload('user-b', 'access-b', 'refresh-b'));

    const rolePromise = orgContext.roleIn(ORG_A);
    ctrl.expectOne('/api/organizations').flush([]);
    expect(await rolePromise).toBeNull();
  });

  it('F5: restore() on bootstrap must fail silently to anonymous without redirecting to /entrar', async () => {
    store.write('expired-refresh-token');
    const navSpy = vi.spyOn(router, 'navigate');

    const restorePromise = auth.restore();
    ctrl.expectOne('/api/auth/refresh').flush(null, { status: 401, statusText: 'Unauthorized' });
    await restorePromise;

    expect(auth.isAuthenticated()).toBe(false);
    expect(store.read()).toBeNull();
    expect(navSpy).not.toHaveBeenCalled();
  });

  it('F6a: logout() with expiring access token must clear local tokens immediately and not trigger /api/auth/refresh', () => {
    auth.login('user-a@example.test', 'senha-longa-1234').subscribe();
    ctrl.expectOne('/api/auth/login').flush(authPayload('user-a', 'access-expiring', 'refresh-1', 5_000));

    auth.logout().subscribe();

    // Local session must already be cleared before the network call completes
    expect(auth.accessToken()).toBeNull();
    expect(store.read()).toBeNull();

    // Must never fire a spurious /api/auth/refresh during logout
    expect(ctrl.match('/api/auth/refresh')).toHaveLength(0);

    const logoutReq = ctrl.expectOne('/api/auth/logout');
    expect(logoutReq.request.body).toEqual({ refreshToken: 'refresh-1' });
    logoutReq.flush(null, { status: 204, statusText: 'No Content' });
  });

  it('F6b: AuthService must expose logoutAll() calling POST /api/auth/logout-all and clearing session', () => {
    auth.login('user-a@example.test', 'senha-longa-1234').subscribe();
    ctrl.expectOne('/api/auth/login').flush(authPayload('user-a', 'access-1', 'refresh-1'));

    const candidate = auth as unknown as { logoutAll?: () => Observable<void> };
    expect(typeof candidate.logoutAll).toBe('function');

    candidate.logoutAll?.().subscribe();
    const req = ctrl.expectOne('/api/auth/logout-all');
    expect(req.request.method).toBe('POST');
    req.flush(null, { status: 204, statusText: 'No Content' });

    expect(auth.isAuthenticated()).toBe(false);
    expect(auth.accessToken()).toBeNull();
  });
});
