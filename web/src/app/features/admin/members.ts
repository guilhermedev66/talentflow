import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { AdminMembersApi, OrganizationMember } from '../../api/admin-members.api';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AdminNavComponent } from './admin-nav';
import { adminErrorMessage, adminText, organizationRouteId } from './admin-page-support';

@Component({ selector: 'tf-admin-members', standalone: true, imports: [CommonModule, TranslatePipe, AdminNavComponent], template: `
  <main class="admin-page" aria-labelledby="members-title"><tf-admin-nav /><h1 id="members-title">{{ 'admin.members.title' | t }}</h1>
    @if (loading()) { <p role="status">{{ 'common.loading' | t }}</p> } @if (error()) { <p role="alert">{{ error() }}</p> } @if (notice()) { <p role="status">{{ notice() }}</p> }
    @if (!loading() && members().length === 0) { <p>{{ 'admin.members.empty' | t }}</p> }
    <ul>@for (member of members(); track member.id) { <li><span>{{ member.displayName }} — {{ member.email }} — {{ member.role }}</span>
      @if (removingId() !== member.id) { <button type="button" (click)="askRemove(member)">{{ 'admin.members.remove' | t }}</button> }
      @if (removingId() === member.id) { <span><button type="button" (click)="remove(member)">{{ 'admin.members.confirmRemove' | t }}</button>
        <button type="button" (click)="removingId.set('')">{{ 'admin.members.cancel' | t }}</button></span> }
    </li> }</ul>
  </main>`, styles: `.admin-page { max-width: 68rem; margin: 0 auto; padding: var(--space-6); color: var(--color-text); } li { display:flex; gap:var(--space-3); margin-block:var(--space-2); }` })
export class MembersPage {
  private readonly api = inject(AdminMembersApi); private readonly orgId = organizationRouteId(inject(ActivatedRoute));
  readonly members = signal<OrganizationMember[]>([]); readonly loading = signal(true); readonly removingId = signal(''); readonly error = signal(''); readonly notice = signal('');
  private readonly messages = { unauthorized:'admin.error.unauthorized', notFound:'admin.error.notFound', conflict:'admin.error.conflict', last_admin:'admin.members.lastAdmin', rateLimited:'admin.error.rateLimited', validation:'admin.error.validation', network:'admin.error.network', generic:'admin.error.generic' };
  constructor() { this.load(); }
  load(): void { this.loading.set(true); this.api.list(this.orgId).subscribe({ next: rows => { this.members.set(rows); this.loading.set(false); }, error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.loading.set(false); } }); }
  askRemove(member: OrganizationMember): void { this.removingId.set(member.id); this.error.set(''); this.notice.set(''); }
  remove(member: OrganizationMember): void {
    this.api.remove(this.orgId, member.id).subscribe({ next: () => { this.members.update(rows => rows.filter(x => x.id !== member.id)); this.removingId.set(''); this.notice.set(adminText('admin.members.removed')); }, error: e => { this.error.set(e?.status === 409 ? adminText('admin.members.lastAdmin') : adminErrorMessage(e, this.messages)); this.removingId.set(''); } });
  }
}
