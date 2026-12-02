import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { AdminInvitationsApi } from '../../api/admin-invitations.api';
import { AuthService } from '../../core/auth/auth.service';
import { OrgContext } from '../../core/auth/org-context';
import { TranslatePipe } from '../../core/i18n/i18n';
import { isPlausibleInviteToken } from './admin-page-support';

@Component({ selector: 'tf-admin-accept-invite', standalone: true, imports: [CommonModule, ReactiveFormsModule, TranslatePipe], template: `
  <main class="admin-page" aria-labelledby="accept-title"><h1 id="accept-title">{{ 'admin.inviteAccept.title' | t }}</h1>
    @if (loading()) { <p role="status" aria-live="polite">{{ 'common.loading' | t }}</p> }
    @if (error()) { <p role="alert">{{ 'admin.inviteAccept.invalid' | t }}</p> }
    @if (success()) { <p role="status">{{ 'admin.inviteAccept.success' | t }}</p> }
    @if (!authenticated() && hasToken() && !success()) { <form [formGroup]="loginForm" (ngSubmit)="loginAndAccept()" novalidate>
      <p>{{ 'admin.inviteAccept.loginRequired' | t }}</p><label for="invite-login-email">{{ 'auth.email' | t }}</label>
      <input id="invite-login-email" type="email" formControlName="email" autocomplete="username" required />
      <label for="invite-login-password">{{ 'auth.password' | t }}</label><input id="invite-login-password" type="password" formControlName="password" autocomplete="current-password" required />
      <button type="submit" [disabled]="loginForm.invalid || loading()">{{ 'auth.login.submit' | t }}</button>
    </form> }
    @if (!loading() && !success() && authenticated() && hasToken()) { <button type="button" (click)="accept()">{{ 'admin.inviteAccept.accept' | t }}</button> }
  </main>`, styles: `.admin-page { max-width:50rem; margin:0 auto; padding:var(--space-6); color:var(--color-text); }` })
export class AcceptInvitePage {
  private readonly api = inject(AdminInvitationsApi); private readonly auth = inject(AuthService); private readonly fb = inject(FormBuilder).nonNullable; private readonly orgContext = inject(OrgContext);
  readonly authenticated = this.auth.isAuthenticated; readonly loading = signal(false); readonly error = signal(false); readonly success = signal(false); readonly hasToken = signal(false);
  readonly loginForm = this.fb.group({ email: ['', [Validators.required, Validators.email]], password: ['', Validators.required] });
  private token = '';
  constructor() {
    const params = new URLSearchParams(globalThis.location.hash.slice(1));
    const token = params.get('token') ?? '';
    globalThis.history.replaceState(null, '', `${globalThis.location.pathname}${globalThis.location.search}`);
    if (isPlausibleInviteToken(token)) { this.token = token; this.hasToken.set(true); }
    else this.error.set(true);
    if (this.authenticated() && this.hasToken()) this.accept();
  }
  loginAndAccept(): void {
    this.loginForm.markAllAsTouched(); if (this.loginForm.invalid || !this.token) return;
    this.loading.set(true); this.error.set(false);
    const { email, password } = this.loginForm.getRawValue(); this.loginForm.controls.password.reset('');
    this.auth.login(email, password).subscribe({ next: () => { this.loading.set(false); this.accept(); }, error: () => { this.loading.set(false); this.error.set(true); } });
  }
  accept(): void {
    if (!this.authenticated() || !this.token || this.loading()) return;
    const bodyToken = this.token; this.token = ''; this.hasToken.set(false); this.loading.set(true); this.error.set(false);
    this.api.accept(bodyToken).subscribe({ next: () => { this.orgContext.reset(); this.loading.set(false); this.success.set(true); }, error: () => { this.loading.set(false); this.error.set(true); } });
  }
}
