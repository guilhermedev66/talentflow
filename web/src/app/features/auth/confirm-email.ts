import { Component, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthApi } from '../../api/auth.api';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AlertComponent } from '../../shared/ui/alert';
import { ResendConfirmationComponent } from './resend-confirmation';

/** O token chega no FRAGMENT (#token=...): nao vai a logs de servidor nem Referer. Vai ao backend no corpo JSON. */
@Component({
  selector: 'tf-confirm-email',
  imports: [RouterLink, TranslatePipe, AlertComponent, ResendConfirmationComponent],
  template: `
    <h1>{{ 'auth.confirm.title' | t }}</h1>
    @switch (state()) {
      @case ('pending') { <p aria-live="polite">{{ 'common.loading' | t }}</p> }
      @case ('ok') {
        <tf-alert kind="info">{{ 'auth.confirm.ok' | t }}</tf-alert>
        <a routerLink="/entrar">{{ 'nav.login' | t }}</a>
      }
      @default {
        <tf-alert>{{ 'auth.confirm.fail' | t }}</tf-alert>
        <tf-resend-confirmation />
      }
    }
  `,
})
export class ConfirmEmailPage {
  private readonly api = inject(AuthApi);
  protected readonly state = signal<'pending' | 'ok' | 'fail'>('pending');

  constructor() {
    const token = new URLSearchParams(window.location.hash.replace(/^#/, '')).get('token');
    // Remove o token da barra de enderecos/historico imediatamente.
    history.replaceState(null, '', window.location.pathname);
    if (!token || token.length > 128) {
      this.state.set('fail');
      return;
    }
    this.api.confirmEmail(token).subscribe({
      next: () => this.state.set('ok'),
      error: () => this.state.set('fail'),
    });
  }
}
