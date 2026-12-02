import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import {
  authInterceptor,
  etagInterceptor,
  noStoreInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from '../http/http-interceptors';
import { AuthService } from './auth.service';

describe('M10 review F2 (BLOCKER): access and refresh tokens must never be persisted in localStorage or sessionStorage', () => {
  let ctrl: HttpTestingController;
  let auth: AuthService;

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
  });

  afterEach(() => {
    ctrl.verify();
    localStorage.clear();
    sessionStorage.clear();
  });

  it('login must not write accessToken or refreshToken to localStorage or sessionStorage', () => {
    const accessSecret = 'jwt-access-secret-value';
    const refreshSecret = 'opaque-refresh-secret-value';

    auth.login('alice@example.test', 'senha-forte-1234').subscribe();
    ctrl.expectOne('/api/auth/login').flush({
      tokens: {
        accessToken: accessSecret,
        refreshToken: refreshSecret,
        accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
      },
      user: { id: 'u-1', email: 'alice@example.test', displayName: 'Alice', globalRole: 'Candidate' },
    });

    const localValues = Array.from({ length: localStorage.length }, (_, i) => {
      const k = localStorage.key(i);
      return k ? `${k}=${localStorage.getItem(k)}` : '';
    }).join('|');

    const sessionValues = Array.from({ length: sessionStorage.length }, (_, i) => {
      const k = sessionStorage.key(i);
      return k ? `${k}=${sessionStorage.getItem(k)}` : '';
    }).join('|');

    expect(localValues).not.toContain(accessSecret);
    expect(localValues).not.toContain(refreshSecret);
    expect(sessionValues).not.toContain(accessSecret);
    expect(sessionValues).not.toContain(refreshSecret);
  });
});
