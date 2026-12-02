import { Routes } from '@angular/router';
import { authGuard, candidateGuard } from './core/auth/guards';
import { PlaceholderPage } from './features/placeholder';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'vagas' },
  // Portal publico
  { path: 'vagas', title: 'Vagas', loadComponent: () => import('./features/public/jobs-list').then((m) => m.JobsListPage) },
  { path: 'vagas/:id', title: 'Vaga', loadComponent: () => import('./features/public/job-detail').then((m) => m.JobDetailPage) },
  // Autenticacao
  { path: 'entrar', title: 'Entrar', loadComponent: () => import('./features/auth/login').then((m) => m.LoginPage) },
  { path: 'cadastro', title: 'Criar conta', loadComponent: () => import('./features/auth/register').then((m) => m.RegisterPage) },
  { path: 'confirmar-email', title: 'Confirmar e-mail', loadComponent: () => import('./features/auth/confirm-email').then((m) => m.ConfirmEmailPage) },
  { path: 'aceitar-convite', title: 'Aceitar convite', canActivate: [authGuard], loadComponent: () => import('./features/admin/accept-invite').then((m) => m.AcceptInvitePage) },
  // Portal do candidato
  {
    path: 'candidato',
    canActivate: [authGuard, candidateGuard],
    loadChildren: () => import('./features/candidate/candidate.routes').then((m) => m.CANDIDATE_ROUTES),
  },
  // Portal da organizacao (recrutador + admin)
  {
    path: 'org',
    canActivate: [authGuard],
    loadChildren: () => import('./features/recruiter/org.routes').then((m) => m.ORG_ROUTES),
  },
  { path: '**', title: 'Nao encontrado', component: PlaceholderPage },
];
