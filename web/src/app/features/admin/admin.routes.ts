import { Routes } from '@angular/router';
import { orgGuard } from '../../core/auth/guards';
import { AnalyticsPage } from './analytics';
import { AuditPage } from './audit';
import { InvitationsPage } from './invitations';
import { MembersPage } from './members';

const ADMIN = { orgRoles: ['OrganizationAdmin'] };

/** Rotas de analytics e administracao sob /org/:orgId. Dono: agente do portal admin. */
export const ADMIN_ROUTES: Routes = [
  { path: 'analytics', title: 'Analytics', component: AnalyticsPage, canActivate: [orgGuard] },
  { path: 'membros', title: 'Membros', component: MembersPage, canActivate: [orgGuard], data: ADMIN },
  { path: 'convites', title: 'Convites', component: InvitationsPage, canActivate: [orgGuard], data: ADMIN },
  { path: 'auditoria', title: 'Auditoria', component: AuditPage, canActivate: [orgGuard], data: ADMIN },
];
