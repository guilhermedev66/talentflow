import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { AdminInvitationsApi, Invitation } from '../../api/admin-invitations.api';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AdminNavComponent } from './admin-nav';
import { adminErrorMessage, adminText, organizationRouteId } from './admin-page-support';

@Component({ selector: 'tf-admin-invitations', standalone: true, imports: [CommonModule, ReactiveFormsModule, TranslatePipe, AdminNavComponent], template: `
  <main class="admin-page" aria-labelledby="invite-title"><tf-admin-nav /><h1 id="invite-title">{{ 'admin.invitations.title' | t }}</h1>
    <p>{{ 'admin.invitations.tokenNotice' | t }}</p>@if (error()) { <p role="alert">{{ error() }}</p> } @if (notice()) { <p role="status">{{ notice() }}</p> }
    <form [formGroup]="form" (ngSubmit)="create()" novalidate><label for="invite-email">{{ 'admin.invitations.email' | t }}</label>
      <input id="invite-email" type="email" formControlName="email" autocomplete="email" maxlength="256" required />
      @if (form.controls.email.touched && form.controls.email.invalid) { <small role="alert">Informe um e-mail valido.</small> }
      <button type="submit" [disabled]="form.invalid || saving()">{{ saving() ? ('common.loading' | t) : ('admin.invitations.create' | t) }}</button>
    </form>
    <h2>Convites enviados</h2>@if (loading()) { <p role="status">{{ 'common.loading' | t }}</p> }
    @if (!loading() && invitations().length === 0) { <p>{{ 'admin.invitations.empty' | t }}</p> }
    <ul>@for (invitation of invitations(); track invitation.id) { <li><span>{{ invitation.email }} — {{ invitation.role }} — {{ invitation.status }} — vence {{ invitation.expiresAt | date:'short' }}</span>
      @if (invitation.status === 'Pending') { <button type="button" [disabled]="busyId() === invitation.id" (click)="revoke(invitation)">{{ 'admin.invitations.revoke' | t }}</button> }</li> }</ul>
    <nav aria-label="Paginas de convites"><button type="button" (click)="goPage(page() - 1)" [disabled]="page() <= 1 || loading()">{{ 'admin.invitations.previous' | t }}</button>
      <span>Pagina {{ page() }}</span><button type="button" (click)="goPage(page() + 1)" [disabled]="!hasMore() || loading()">{{ 'admin.invitations.next' | t }}</button></nav>
  </main>`, styles: `.admin-page { max-width:68rem; margin:0 auto; padding:var(--space-6); color:var(--color-text); } form { display:grid; gap:var(--space-2); max-width:32rem; } li { display:flex; gap:var(--space-3); align-items:center; margin-block:var(--space-2); }` })
export class InvitationsPage {
  private readonly api = inject(AdminInvitationsApi); private readonly orgId = organizationRouteId(inject(ActivatedRoute)); private readonly fb = inject(FormBuilder).nonNullable;
  readonly form = this.fb.group({ email: ['', [Validators.required, Validators.email, Validators.maxLength(256)]] });
  readonly invitations = signal<Invitation[]>([]); readonly page = signal(1); readonly hasMore = signal(false); readonly loading = signal(true); readonly saving = signal(false); readonly busyId = signal(''); readonly error = signal(''); readonly notice = signal('');
  private readonly messages = { unauthorized:'admin.error.unauthorized', notFound:'admin.error.notFound', conflict:'admin.error.conflict', invitation_pending:'admin.invitations.pendingExists', already_member:'admin.invitations.alreadyMember', limit_reached:'admin.invitations.pendingLimit', invitation_accepted:'admin.error.conflict', rateLimited:'admin.error.rateLimited', validation:'admin.error.validation', network:'admin.error.network', generic:'admin.error.generic' };
  constructor() { this.load(); }
  load(): void { this.loading.set(true); this.error.set(''); this.api.list(this.orgId, this.page()).subscribe({ next: result => { this.invitations.set(result.items); this.hasMore.set(result.hasMore); this.loading.set(false); }, error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.loading.set(false); } }); }
  goPage(value: number): void { if (value < 1) return; this.page.set(value); this.load(); }
  create(): void {
    this.form.markAllAsTouched(); if (this.form.invalid || this.saving()) return;
    this.saving.set(true); this.error.set(''); this.notice.set('');
    this.api.create(this.orgId, { email: this.form.controls.email.value.trim(), role: 'Recruiter' }).subscribe({
      next: () => { this.saving.set(false); this.form.reset(); this.notice.set(adminText('admin.invitations.created')); this.page.set(1); this.load(); },
      error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.saving.set(false); },
    });
  }
  revoke(invitation: Invitation): void {
    this.busyId.set(invitation.id); this.error.set(''); this.notice.set('');
    this.api.revoke(this.orgId, invitation.id).subscribe({ next: updated => { this.invitations.update(rows => rows.map(x => x.id === updated.id ? updated : x)); this.notice.set(adminText('admin.invitations.revoked')); this.busyId.set(''); }, error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.busyId.set(''); } });
  }
}
