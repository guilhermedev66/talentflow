import { Component, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { OrgContext } from '../../core/auth/org-context';
import { TranslatePipe } from '../../core/i18n/i18n';

/**
 * Navegacao unica do portal da organizacao. Itens de admin so APARECEM para OrganizationAdmin (UX);
 * a autorizacao real e sempre do servidor (e do orgGuard nas rotas).
 */
@Component({
  selector: 'tf-org-shell',
  imports: [RouterLink, RouterLinkActive, RouterOutlet, TranslatePipe],
  template: `
    <nav class="tf-org-nav" [attr.aria-label]="'org.nav.aria' | t">
      <a routerLink="/org">{{ 'org.nav.orgs' | t }}</a>
      <a [routerLink]="['/org', orgId, 'vagas']" routerLinkActive="tf-org-nav--active">{{ 'recruiter.nav.jobs' | t }}</a>
      <a [routerLink]="['/org', orgId, 'questionarios']" routerLinkActive="tf-org-nav--active">{{ 'recruiter.nav.questionnaires' | t }}</a>
      <a [routerLink]="['/org', orgId, 'entrevistas']" routerLinkActive="tf-org-nav--active">{{ 'recruiter.nav.interviews' | t }}</a>
      <a [routerLink]="['/org', orgId, 'analytics']" routerLinkActive="tf-org-nav--active">{{ 'admin.nav.analytics' | t }}</a>
      @if (isAdmin()) {
        <a [routerLink]="['/org', orgId, 'membros']" routerLinkActive="tf-org-nav--active">{{ 'admin.nav.members' | t }}</a>
        <a [routerLink]="['/org', orgId, 'convites']" routerLinkActive="tf-org-nav--active">{{ 'admin.nav.invitations' | t }}</a>
        <a [routerLink]="['/org', orgId, 'auditoria']" routerLinkActive="tf-org-nav--active">{{ 'admin.nav.audit' | t }}</a>
      }
    </nav>
    <router-outlet />
  `,
  styles: `
    .tf-org-nav { display: flex; flex-wrap: wrap; gap: var(--space-3); align-items: center;
      padding: var(--space-2) var(--space-3); margin-bottom: var(--space-4);
      background: var(--color-surface-alt); border: 1px solid var(--color-border); border-radius: var(--radius-md); }
    .tf-org-nav a { text-decoration: none; font-weight: 500; }
    .tf-org-nav a.tf-org-nav--active { text-decoration: underline; font-weight: 700; }
  `,
})
export class OrgShell {
  protected readonly orgId = inject(ActivatedRoute).snapshot.paramMap.get('orgId') ?? '';
  protected readonly isAdmin = signal(false);

  constructor() {
    void inject(OrgContext)
      .roleIn(this.orgId)
      .then((role) => this.isAdmin.set(role === 'OrganizationAdmin'));
  }
}
