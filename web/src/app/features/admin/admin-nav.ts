import { Component, inject, signal } from '@angular/core';
import { RouterLink, RouterLinkActive } from '@angular/router';
import { OrgContext } from '../../core/auth/org-context';
import { TranslatePipe } from '../../core/i18n/i18n';
import { organizationRouteId } from './admin-page-support';
import { ActivatedRoute } from '@angular/router';

@Component({
  selector: 'tf-admin-nav', standalone: true, imports: [RouterLink, RouterLinkActive, TranslatePipe],
  template: `<nav class="admin-nav" [attr.aria-label]="'admin.nav.aria' | t">
    <a [routerLink]="['/org', orgId, 'analytics']" routerLinkActive="active">{{ 'admin.nav.analytics' | t }}</a>
    @if (isAdmin()) {
      <a [routerLink]="['/org', orgId, 'membros']" routerLinkActive="active">{{ 'admin.nav.members' | t }}</a>
      <a [routerLink]="['/org', orgId, 'convites']" routerLinkActive="active">{{ 'admin.nav.invitations' | t }}</a>
      <a [routerLink]="['/org', orgId, 'auditoria']" routerLinkActive="active">{{ 'admin.nav.audit' | t }}</a>
    }
  </nav>`,
  styles: `.admin-nav { display:flex; flex-wrap:wrap; gap:var(--space-3); margin-bottom:var(--space-4); padding:var(--space-2) var(--space-3); border:1px solid var(--color-border); border-radius:var(--radius-md); background:var(--color-surface-alt); } .admin-nav a { text-decoration:none; } .admin-nav a.active { text-decoration:underline; font-weight:700; }`,
})
export class AdminNavComponent {
  private readonly context = inject(OrgContext);
  readonly orgId = organizationRouteId(inject(ActivatedRoute));
  readonly isAdmin = signal(false);
  constructor() { void this.context.roleIn(this.orgId).then(role => this.isAdmin.set(role === 'OrganizationAdmin')); }
}
