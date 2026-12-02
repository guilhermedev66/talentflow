import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { errorMessage } from '../../core/http/error-message';
import { TranslatePipe, t } from '../../core/i18n/i18n';
import { emailValidators } from '../../shared/validators';
import { AlertComponent } from '../../shared/ui/alert';
import { FieldComponent } from '../../shared/ui/field';

@Component({
  selector: 'tf-login',
  imports: [ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent, FieldComponent],
  template: `
    <h1>{{ 'auth.login.title' | t }}</h1>
    @if (expired) {
      <tf-alert kind="info">{{ 'auth.sessionExpired' | t }}</tf-alert>
    }
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    <form [formGroup]="form" (ngSubmit)="submit()" novalidate>
      <tf-field [label]="'auth.email' | t" [control]="form.controls.email" forId="email">
        <input id="email" type="email" autocomplete="username" formControlName="email" />
      </tf-field>
      <tf-field [label]="'auth.password' | t" [control]="form.controls.password" forId="password">
        <input id="password" type="password" autocomplete="current-password" formControlName="password" />
      </tf-field>
      <button type="submit" [disabled]="busy()">{{ 'auth.login.submit' | t }}</button>
    </form>
    <p><a routerLink="/cadastro">{{ 'nav.register' | t }}</a></p>
  `,
})
export class LoginPage {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  protected readonly expired = this.route.snapshot.queryParamMap.get('motivo') === 'sessao-expirada';
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly form = inject(FormBuilder).nonNullable.group({
    email: ['', emailValidators],
    password: ['', [Validators.required]],
  });

  protected submit(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    const { email, password } = this.form.getRawValue();
    this.auth.login(email, password).subscribe({
      next: () => void this.router.navigateByUrl(this.safeReturnUrl()),
      error: (error: unknown) => {
        // Login e uniforme no backend (401 generico): mensagem unica, sem oraculo de conta.
        this.error.set(errorMessage(error) || t('error.unauthorized'));
        this.busy.set(false);
      },
    });
  }

  /** Somente caminhos internos: evita open redirect via ?retorno=//evil.com. */
  private safeReturnUrl(): string {
    const target = this.route.snapshot.queryParamMap.get('retorno');
    return target && target.startsWith('/') && !target.startsWith('//') && !target.includes('\\') ? target : '/';
  }
}
