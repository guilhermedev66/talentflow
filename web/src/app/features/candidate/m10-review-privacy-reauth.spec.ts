import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { throwError } from 'rxjs';
import { CandidateProfileApi } from '../../api/candidate-profile.api';
import { AuthService } from '../../core/auth/auth.service';
import { ApiError } from '../../core/http/api-error';
import {
  authInterceptor,
  etagInterceptor,
  noStoreInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from '../../core/http/http-interceptors';
import { PrivacyPage } from './engagement.pages';

describe('M10 review F4 (IMPORTANT): password-reauthenticated LGPD endpoints must not auto-refresh/retry on 401 and must clear password on error', () => {
  afterEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });

  it('401 on /data-export and /deletion-request must not call /api/auth/refresh or retry the wrong password', () => {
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

    const ctrl = TestBed.inject(HttpTestingController);
    const auth = TestBed.inject(AuthService);
    const api = TestBed.inject(CandidateProfileApi);

    auth.login('cand@example.test', 'senha-correta-123').subscribe();
    ctrl.expectOne('/api/auth/login').flush({
      tokens: {
        accessToken: 'valid-access-token',
        refreshToken: 'valid-refresh-token',
        accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
      },
      user: { id: 'c1', email: 'cand@example.test', displayName: 'Cand', globalRole: 'Candidate' },
    });

    let exportErr: unknown;
    api.exportData('wrong-password').subscribe({ error: (e) => (exportErr = e) });
    ctrl.expectOne('/api/candidates/me/data-export').flush({ title: 'Unauthorized' }, { status: 401, statusText: 'Unauthorized' });

    expect(ctrl.match('/api/auth/refresh')).toHaveLength(0);
    expect(ctrl.match('/api/candidates/me/data-export')).toHaveLength(0);
    expect(exportErr).toBeInstanceOf(ApiError);
    expect((exportErr as ApiError).kind).toBe('unauthorized');

    let deleteErr: unknown;
    api.requestDeletion('wrong-password').subscribe({ error: (e) => (deleteErr = e) });
    ctrl.expectOne('/api/candidates/me/deletion-request').flush({ title: 'Unauthorized' }, { status: 401, statusText: 'Unauthorized' });

    expect(ctrl.match('/api/auth/refresh')).toHaveLength(0);
    expect(ctrl.match('/api/candidates/me/deletion-request')).toHaveLength(0);
    expect(deleteErr).toBeInstanceOf(ApiError);
    expect((deleteErr as ApiError).kind).toBe('unauthorized');

    ctrl.verify();
  });

  it('PrivacyPage must clear the password field immediately when exportData fails with 401', () => {
    TestBed.configureTestingModule({
      providers: [
        {
          provide: CandidateProfileApi,
          useValue: {
            exportData: () => throwError(() => new ApiError('unauthorized', 401, null, 'Unauthorized')),
          },
        },
      ],
    });

    const fixture = TestBed.createComponent(PrivacyPage);
    fixture.detectChanges();

    const page = fixture.componentInstance as unknown as {
      password: { setValue(v: string): void; value: string };
      exportData(): void;
    };

    page.password.setValue('wrong-secret-password');
    page.exportData();

    expect(page.password.value).toBe('');
  });
});
