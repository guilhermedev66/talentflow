import { Routes } from '@angular/router';
import { authGuard, candidateGuard } from './core/auth/guards';
import { NotFoundPage } from './features/not-found';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'vagas' },
  // Portal publico
  { path: 'vagas', title: 'Vagas', loadComponent: () => import('./features/public/jobs-list').then((m) => m.JobsListPage) },
  { path: 'vagas/:id', title: 'Vaga', loadComponent: () => import('./features/public/job-detail').then((m) => m.JobDetailPage) },
  // Autenticacao
  { path: 'entrar', title: 'Entrar', loadComponent: () => import('./features/auth/login').then((m) => m.LoginPage) },
  { path: 'cadastro', title: 'Criar conta', loadComponent: () => import('./features/auth/register').then((m) => m.RegisterPage) },
  { path: 'confirmar-email', title: 'Confirmar e-mail', loadComponent: () => import('./features/auth/confirm-email').then((m) => m.ConfirmEmailPage) },
  // O backend gera o link como /confirm-email#token=...; mesma pagina, fragment preservado (nunca copiado para query).
  { path: 'confirm-email', title: 'Confirmar e-mail', loadComponent: () => import('./features/auth/confirm-email').then((m) => m.ConfirmEmailPage) },
  { path: 'reenviar-confirmacao', title: 'Reenviar confirmação', loadComponent: () => import('./features/auth/resend-confirmation').then((m) => m.ResendConfirmationPage) },
  { path: 'aceitar-convite', title: 'Aceitar convite', loadComponent: () => import('./features/admin/accept-invite').then((m) => m.AcceptInvitePage) },
  // O backend gera o link como /accept-invitation#token=...; mesma pagina, fragment preservado (nunca copiado para query).
  { path: 'accept-invitation', title: 'Aceitar convite', loadComponent: () => import('./features/admin/accept-invite').then((m) => m.AcceptInvitePage) },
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
  { path: '**', title: 'Página não encontrada', component: NotFoundPage },
];
