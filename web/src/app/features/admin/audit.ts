import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { AdminAuditApi, AuditEventItem, AuditEventsPage } from '../../api/admin-audit.api';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AdminNavComponent } from './admin-nav';
import { adminErrorMessage, explicitUtcInstant, organizationRouteId } from './admin-page-support';

function localDateTime(value: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${value.getFullYear()}-${pad(value.getMonth() + 1)}-${pad(value.getDate())}T${pad(value.getHours())}:${pad(value.getMinutes())}`;
}

@Component({ selector: 'tf-admin-audit', standalone: true, imports: [CommonModule, ReactiveFormsModule, TranslatePipe, AdminNavComponent], template: `
  <main class="admin-page" aria-labelledby="audit-title"><tf-admin-nav /><h1 id="audit-title">{{ 'admin.audit.title' | t }}</h1>
    <form [formGroup]="form" (ngSubmit)="search()" novalidate><label for="audit-from">{{ 'admin.audit.from' | t }}</label><input id="audit-from" type="datetime-local" formControlName="from" required />
      <label for="audit-to">{{ 'admin.audit.to' | t }}</label><input id="audit-to" type="datetime-local" formControlName="to" required />
      <button type="submit" [disabled]="loading() || form.invalid">{{ 'admin.audit.load' | t }}</button></form>
    @if (windowError()) { <p role="alert">{{ 'admin.audit.maxWindow' | t }}</p> } @if (error()) { <p role="alert">{{ error() }}</p> } @if (loading()) { <p role="status">{{ 'common.loading' | t }}</p> }
    @if (!loading() && events().length === 0) { <p>{{ 'admin.audit.empty' | t }}</p> }
    @if (events().length) { <table><thead><tr><th scope="col">{{ 'admin.audit.at' | t }}</th><th scope="col">{{ 'admin.audit.action' | t }}</th><th scope="col">{{ 'admin.audit.target' | t }}</th><th scope="col">{{ 'admin.audit.actor' | t }}</th></tr></thead>
      <tbody>@for (event of events(); track event.at + event.action + event.targetId) { <tr><td>{{ event.at | date:'medium' }}</td><td>{{ event.action }}</td><td>{{ event.targetType }} {{ event.targetId }}</td><td>{{ event.actorUserId }}</td></tr> }</tbody></table> }
    @if (nextCursor()) { <button type="button" (click)="next()" [disabled]="loading()">{{ 'admin.audit.next' | t }}</button> }
  </main>`, styles: `.admin-page { max-width:68rem; margin:0 auto; padding:var(--space-6); color:var(--color-text); } form { display:grid; gap:var(--space-2); max-width:30rem; } table { border-collapse:collapse; width:100%; margin-block:var(--space-4); } th,td { text-align:left; padding:var(--space-2); border-bottom:1px solid var(--color-border); }` })
export class AuditPage {
  private readonly api = inject(AdminAuditApi); private readonly orgId = organizationRouteId(inject(ActivatedRoute)); private readonly fb = inject(FormBuilder).nonNullable;
  private from = ''; private to = ''; readonly events = signal<AuditEventItem[]>([]); readonly nextCursor = signal<string | null>(null); readonly loading = signal(false); readonly error = signal(''); readonly windowError = signal(false);
  readonly form = this.fb.group({ from: [localDateTime(new Date(Date.now() - 90 * 24 * 60 * 60 * 1000)), Validators.required], to: [localDateTime(new Date()), Validators.required] });
  private readonly messages = { unauthorized:'admin.error.unauthorized', notFound:'admin.error.notFound', conflict:'admin.error.conflict', rateLimited:'admin.error.rateLimited', validation:'admin.error.validation', network:'admin.error.network', generic:'admin.error.generic' };
  constructor() { this.search(); }
  search(): void {
    this.form.markAllAsTouched(); this.windowError.set(false); this.error.set(''); if (this.form.invalid) return;
    const values = this.form.getRawValue(); this.from = explicitUtcInstant(values.from); this.to = explicitUtcInstant(values.to);
    const duration = Date.parse(this.to) - Date.parse(this.from);
    if (!Number.isFinite(duration) || duration < 0 || duration > 90 * 24 * 60 * 60 * 1000) { this.windowError.set(true); return; }
    this.events.set([]); this.nextCursor.set(null); this.loadPage();
  }
  next(): void { if (this.nextCursor()) this.loadPage(this.nextCursor() ?? undefined); }
  private loadPage(cursor?: string): void {
    this.loading.set(true); this.error.set('');
    this.api.list(this.orgId, { from: this.from, to: this.to, pageSize: 25, ...(cursor ? { cursor } : {}) }).subscribe({
      next: (page: AuditEventsPage) => { this.events.set(page.items); this.nextCursor.set(page.nextCursor); this.loading.set(false); },
      error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.loading.set(false); },
    });
  }
}
