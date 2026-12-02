import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router } from '@angular/router';
import { Organization } from '../../api/models';
import { AdminOrganizationsApi } from '../../api/admin-organizations.api';
import { OrgContext } from '../../core/auth/org-context';
import { TranslatePipe } from '../../core/i18n/i18n';
import { ApiError } from '../../core/http/api-error';
import { adminErrorMessage, adminText } from './admin-page-support';

@Component({
  selector: 'tf-admin-org-picker', standalone: true, imports: [CommonModule, ReactiveFormsModule, TranslatePipe],
  template: `
    <main class="admin-page" aria-labelledby="org-title">
      <h1 id="org-title">{{ 'admin.org.title' | t }}</h1>
      @if (loading()) { <p role="status" aria-live="polite">{{ 'common.loading' | t }}</p> }
      @if (error()) { <p role="alert">{{ error() }}</p> }
      @if (success()) { <p role="status">{{ success() }}</p> }
      @if (!loading() && organizations().length === 0) { <p>{{ 'admin.org.empty' | t }}</p> }
      <ul aria-label="Organizacoes">
        @for (org of organizations(); track org.id) { <li>
          <span>{{ org.name }} ({{ org.slug }}) — {{ org.role }}</span>
          <button type="button" (click)="open(org)">{{ 'admin.org.open' | t }}</button>
        </li> }
      </ul>
      <section aria-labelledby="create-title">
        <h2 id="create-title">{{ 'admin.org.create' | t }}</h2>
        <form [formGroup]="form" (ngSubmit)="create()" novalidate>
          <label for="org-name">{{ 'admin.org.name' | t }}</label>
          <input id="org-name" formControlName="name" maxlength="200" autocomplete="organization" required />
          @if (form.controls.name.touched && form.controls.name.invalid) { <small role="alert">Informe um nome de ate 200 caracteres.</small> }
          <label for="org-slug">{{ 'admin.org.slug' | t }}</label>
          <input id="org-slug" formControlName="slug" maxlength="80" autocomplete="off" required pattern="[A-Za-z0-9]+(-[A-Za-z0-9]+)*" />
          <small>{{ 'admin.org.slugHelp' | t }}</small>
          @if (form.controls.slug.touched && form.controls.slug.invalid) { <small role="alert">Slug invalido. Use 3 a 80 caracteres em minusculas com hifens internos.</small> }
          <button type="submit" [disabled]="form.invalid || saving()">{{ saving() ? ('common.loading' | t) : ('admin.org.create' | t) }}</button>
        </form>
      </section>
    </main>`,
  styles: `
    .admin-page { max-width: 68rem; margin: 0 auto; padding: var(--space-6); color: var(--color-text); }
    form { display: grid; gap: var(--space-2); max-width: 32rem; }
    li { display: flex; gap: var(--space-3); align-items: center; margin-block: var(--space-2); }
  `,
})
export class OrgPickerPage {
  private readonly api = inject(AdminOrganizationsApi);
  private readonly fb = inject(FormBuilder).nonNullable;
  private readonly router = inject(Router);
  private readonly orgContext = inject(OrgContext);
  readonly organizations = signal<Organization[]>([]);
  readonly loading = signal(true);
  readonly saving = signal(false);
  readonly error = signal('');
  readonly success = signal('');
  readonly form = this.fb.group({
    name: ['', [Validators.required, Validators.maxLength(200), Validators.pattern(/\S/)]],
    slug: ['', [Validators.required, Validators.minLength(3), Validators.maxLength(80), Validators.pattern(/^[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*$/)]],
  });
  private readonly messages = {
    unauthorized: 'admin.error.unauthorized', notFound: 'admin.error.notFound', conflict: 'admin.error.conflict',
    rateLimited: 'admin.error.rateLimited', validation: 'admin.error.validation', network: 'admin.error.network', generic: 'admin.error.generic',
  };

  constructor() { this.load(); }
  load(): void {
    this.loading.set(true); this.error.set('');
    this.api.list().subscribe({ next: rows => { this.organizations.set(rows); this.loading.set(false); }, error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.loading.set(false); } });
  }
  create(): void {
    this.form.markAllAsTouched(); if (this.form.invalid || this.saving()) return;
    const value = this.form.getRawValue(); this.saving.set(true); this.error.set(''); this.success.set('');
    this.api.create({ name: value.name.trim(), slug: value.slug.trim().toLowerCase() }).subscribe({
      next: org => { this.orgContext.reset(); this.organizations.update(rows => [...rows, org]); this.form.reset(); this.success.set(adminText('admin.org.createSuccess')); this.saving.set(false); },
      error: e => {
        const msg = adminErrorMessage(e, this.messages);
        const organizationCap = e instanceof ApiError && e.status === 429 && e.title === 'Organization creation limit reached.';
        this.error.set(organizationCap ? adminText('admin.org.limit') : msg); this.saving.set(false);
      },
    });
  }
  open(org: Organization): void { void this.router.navigate(['/org', org.id]); }
}
