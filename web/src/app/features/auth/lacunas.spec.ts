import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { routes } from '../../app.routes';
import { ConfirmEmailPage } from './confirm-email';
import { ResendConfirmationComponent } from './resend-confirmation';
import { NotFoundPage } from '../not-found';

describe('lacunas front', () => {
  beforeEach(() =>
    TestBed.configureTestingModule({ providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()] }),
  );

  it('/confirm-email usa a mesma pagina de /confirmar-email, sem guard e sem copiar o token para query', async () => {
    const a = routes.find((r) => r.path === 'confirm-email')!;
    const b = routes.find((r) => r.path === 'confirmar-email')!;
    expect(a.canActivate).toBeUndefined();
    expect(await (a.loadComponent as () => Promise<unknown>)()).toBe(await (b.loadComponent as () => Promise<unknown>)());

    const router = TestBed.inject(Router);
    await router.navigateByUrl('/confirm-email#token=segredo123');
    expect(router.url).not.toContain('retorno');
    expect(router.parseUrl(router.url).queryParams).toEqual({});
    expect(router.url.split('#')[0]).toBe('/confirm-email');
  });

  it('/accept-invitation usa a mesma pagina de /aceitar-convite, sem guard e sem copiar o token para query', async () => {
    const a = routes.find((r) => r.path === 'accept-invitation')!;
    const b = routes.find((r) => r.path === 'aceitar-convite')!;
    expect(a.canActivate).toBeUndefined();
    expect(await (a.loadComponent as () => Promise<unknown>)()).toBe(await (b.loadComponent as () => Promise<unknown>)());

    const router = TestBed.inject(Router);
    await router.navigateByUrl('/accept-invitation#token=conviteSegredo123');
    expect(router.url).not.toContain('retorno');
    expect(router.parseUrl(router.url).queryParams).toEqual({});
    expect(router.url.split('#')[0]).toBe('/accept-invitation');
  });

  it('a pagina le o token do fragment, envia no corpo e limpa a barra de enderecos', () => {
    history.replaceState(null, '', '/confirm-email#token=abc_123');
    const ctrl = TestBed.inject(HttpTestingController);
    TestBed.createComponent(ConfirmEmailPage);
    const req = ctrl.expectOne('/api/auth/confirm-email');
    expect(req.request.body).toEqual({ token: 'abc_123' });
    expect(window.location.hash).toBe('');
    expect(window.location.search).toBe('');
    req.flush({ confirmed: true });
  });

  it('rota ** mostra a pagina 404 dedicada', () => {
    expect(routes.at(-1)?.component).toBe(NotFoundPage);
  });

  it('reenvio de confirmacao mostra sempre a mesma mensagem apos 202', () => {
    const ctrl = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(ResendConfirmationComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const input = el.querySelector<HTMLInputElement>('#resend-email')!;
    input.value = 'qualquer@example.test';
    input.dispatchEvent(new Event('input'));
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    ctrl.expectOne('/api/auth/resend-confirmation').flush({ accepted: true }, { status: 202, statusText: 'Accepted' });
    fixture.detectChanges();
    expect(el.textContent).toContain('Se o e-mail estiver cadastrado');
  });
});
