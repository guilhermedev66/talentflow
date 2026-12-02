import { Routes } from '@angular/router';
import { orgGuard } from '../../core/auth/guards';

/**
 * Portal da organizacao: `/org/:orgId/...`. Este arquivo so MONTA os dois conjuntos de rotas (cada um com dono proprio):
 * recruiter.routes.ts (vagas, pipeline, candidaturas, questionarios, entrevistas) e
 * ../admin/admin.routes.ts (analytics, membros, convites, auditoria; exigem OrganizationAdmin onde indicado).
 */
export const ORG_ROUTES: Routes = [
  { path: '', title: 'Minhas organizacoes', loadComponent: () => import('../admin/org-picker').then((m) => m.OrgPickerPage) },
  {
    path: ':orgId',
    canActivate: [orgGuard],
    loadComponent: () => import('./org-shell').then((m) => m.OrgShell),
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'vagas' },
      { path: '', loadChildren: () => import('./recruiter.routes').then((m) => m.RECRUITER_ROUTES) },
      { path: '', loadChildren: () => import('../admin/admin.routes').then((m) => m.ADMIN_ROUTES) },
    ],
  },
];
