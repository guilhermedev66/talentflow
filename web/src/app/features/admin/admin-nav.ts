import { Component, inject, signal } from '@angular/core';
import { OrgContext } from '../../core/auth/org-context';
import { organizationRouteId } from './admin-page-support';
import { ActivatedRoute } from '@angular/router';

@Component({
  selector: 'tf-admin-nav', standalone: true, imports: [],
  // Navegacao agora e unica no OrgShell (features/recruiter/org-shell.ts); este componente fica vazio para nao duplicar links.
  template: ``,
  styles: `.admin-nav { display:flex; flex-wrap:wrap; gap:var(--space-3); margin-bottom:var(--space-4); padding:var(--space-2) var(--space-3); border:1px solid var(--color-border); border-radius:var(--radius-md); background:var(--color-surface-alt); } .admin-nav a { text-decoration:none; } .admin-nav a.active { text-decoration:underline; font-weight:700; }`,
})
export class AdminNavComponent {
  private readonly context = inject(OrgContext);
  readonly orgId = organizationRouteId(inject(ActivatedRoute));
  readonly isAdmin = signal(false);
  constructor() { void this.context.roleIn(this.orgId).then(role => this.isAdmin.set(role === 'OrganizationAdmin')); }
}
