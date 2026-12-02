import { Routes } from '@angular/router';
import { orgGuard } from '../../core/auth/guards';
import { PlaceholderPage } from '../placeholder';

const ADMIN = { orgRoles: ['OrganizationAdmin'] };

/** Rotas de analytics e administracao sob /org/:orgId. Dono: agente do portal admin. */
export const ADMIN_ROUTES: Routes = [
  { path: 'analytics', title: 'Analytics', component: PlaceholderPage },
  { path: 'membros', title: 'Membros', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
  { path: 'convites', title: 'Convites', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
  { path: 'auditoria', title: 'Auditoria', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
];
