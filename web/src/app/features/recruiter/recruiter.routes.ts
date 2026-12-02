import { Routes } from '@angular/router';
import { PlaceholderPage } from '../placeholder';

/** Rotas do recrutador sob /org/:orgId. Dono: agente do portal recrutador. */
export const RECRUITER_ROUTES: Routes = [
  { path: 'vagas', title: 'Vagas da organizacao', component: PlaceholderPage },
  { path: 'vagas/:jobId/pipeline', title: 'Pipeline (Kanban)', component: PlaceholderPage },
  { path: 'vagas/:jobId/candidaturas/:applicationId', title: 'Candidatura', component: PlaceholderPage },
  { path: 'questionarios', title: 'Questionarios de avaliacao', component: PlaceholderPage },
  { path: 'entrevistas', title: 'Entrevistas', component: PlaceholderPage },
];
