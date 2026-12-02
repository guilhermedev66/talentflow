import { Routes } from '@angular/router';
import { orgGuard } from '../../core/auth/guards';
import { PlaceholderPage } from '../placeholder';

const ADMIN = { orgRoles: ['OrganizationAdmin'] };

/**
 * Portal da organizacao: `/org/:orgId/...`. Recrutador e admin compartilham o shell; telas de admin
 * (membros, convites, auditoria) exigem OrganizationAdmin (o servidor responde 404 uniforme a quem nao e).
 */
export const ORG_ROUTES: Routes = [
  { path: '', title: 'Minhas organizacoes', component: PlaceholderPage },
  {
    path: ':orgId',
    canActivate: [orgGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'vagas' },
      { path: 'vagas', title: 'Vagas da organizacao', component: PlaceholderPage },
      { path: 'vagas/:jobId/pipeline', title: 'Pipeline (Kanban)', component: PlaceholderPage },
      { path: 'vagas/:jobId/candidaturas/:applicationId', title: 'Candidatura', component: PlaceholderPage },
      { path: 'questionarios', title: 'Questionarios de avaliacao', component: PlaceholderPage },
      { path: 'entrevistas', title: 'Entrevistas', component: PlaceholderPage },
      { path: 'analytics', title: 'Analytics', component: PlaceholderPage },
      { path: 'membros', title: 'Membros', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
      { path: 'convites', title: 'Convites', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
      { path: 'auditoria', title: 'Auditoria', component: PlaceholderPage, canActivate: [orgGuard], data: ADMIN },
    ],
  },
];
