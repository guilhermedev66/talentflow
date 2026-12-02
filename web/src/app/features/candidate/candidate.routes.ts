import { Routes } from '@angular/router';
import { ApplicationDetailPage } from './applications/application-detail.page';
import { ApplicationsPage } from './applications/applications.page';
import { AssessmentRunPage } from './assessments/assessment-run.page';
import { AssessmentsPage } from './assessments/assessments.page';
import { CandidateShell } from './candidate-shell';
import { FavoritesPage, InterviewsPage, NotificationsPage, PrivacyPage } from './engagement.pages';
import { ProfilePage } from './profile/profile.page';

/**
 * Portal do candidato (guardado por authGuard + candidateGuard no app.routes).
 * Orquestrador: ao integrar, pode trocar `component` por `loadComponent` para dividir chunks (hoje as paginas entram no chunk lazy do portal).
 */
export const CANDIDATE_ROUTES: Routes = [
  {
    path: '',
    component: CandidateShell,
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'candidaturas' },
      { path: 'perfil', title: 'Meu perfil e curriculo', component: ProfilePage },
      { path: 'candidaturas', title: 'Minhas candidaturas', component: ApplicationsPage },
      { path: 'candidaturas/:id', title: 'Candidatura', component: ApplicationDetailPage },
      { path: 'avaliacoes', title: 'Avaliacoes', component: AssessmentsPage },
      { path: 'avaliacoes/:id', title: 'Avaliacao', component: AssessmentRunPage },
      { path: 'entrevistas', title: 'Entrevistas', component: InterviewsPage },
      { path: 'favoritas', title: 'Vagas favoritas', component: FavoritesPage },
      { path: 'notificacoes', title: 'Notificacoes', component: NotificationsPage },
      { path: 'privacidade', title: 'Meus dados (exportar e excluir)', component: PrivacyPage },
    ],
  },
];
