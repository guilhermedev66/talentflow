import { registerLocaleData } from '@angular/common';
import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import localePt from '@angular/common/locales/pt';
import {
  ApplicationConfig,
  LOCALE_ID,
  inject,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import { provideRouter, withComponentInputBinding, withRouterConfig } from '@angular/router';
import { routes } from './app.routes';
import { AuthService } from './core/auth/auth.service';
import {
  authInterceptor,
  etagInterceptor,
  noStoreInterceptor,
  organizationInterceptor,
  problemDetailsInterceptor,
} from './core/http/http-interceptors';

registerLocaleData(localePt);

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes, withComponentInputBinding(), withRouterConfig({ paramsInheritanceStrategy: 'always' })),
    // Ordem: o primeiro e o mais externo. problemDetails fica por fora para o auth ver o 401 cru.
    provideHttpClient(
      withFetch(),
      withInterceptors([problemDetailsInterceptor, noStoreInterceptor, organizationInterceptor, etagInterceptor, authInterceptor]),
    ),
    { provide: LOCALE_ID, useValue: 'pt-BR' },
    provideAppInitializer(() => inject(AuthService).restore()),
  ],
};
