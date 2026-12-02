import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRouteSnapshot, Router, RouterStateSnapshot, UrlTree, provideRouter } from '@angular/router';
import { routes } from '../../app.routes';
import { authGuard } from './guards';

describe('M10 review F1 (BLOCKER): invitation #token fragment must never leak into ?retorno query string', () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    });
  });

  it('unauthenticated navigation to /aceitar-convite#token=... must not redirect with the raw token in ?retorno=', async () => {
    const secret = 'invite-secret-token-256bit-demo-value';
    const router = TestBed.inject(Router);

    await router.navigateByUrl(`/aceitar-convite#token=${secret}`);

    const parsed = router.parseUrl(router.url);
    const retorno = parsed.queryParams['retorno'] as string | undefined;

    expect(router.url).not.toContain(`retorno=`);
    expect(retorno ?? '').not.toContain(secret);
    expect(router.url.split('#')[0]).toBe('/aceitar-convite');
  });

  it('authGuard must strip #fragment from state.url before placing it in ?retorno=', () => {
    const result = TestBed.runInInjectionContext(() =>
      authGuard(
        {} as ActivatedRouteSnapshot,
        { url: '/org/3f2504e0-4f89-41d3-9a0c-0305e82c3301#token=sensitive-fragment' } as RouterStateSnapshot,
      ),
    );

    expect(result).toBeInstanceOf(UrlTree);
    const tree = result as UrlTree;
    const retorno = String(tree.queryParams['retorno'] ?? '');

    expect(retorno).not.toContain('#');
    expect(retorno).not.toContain('sensitive-fragment');
  });
});
