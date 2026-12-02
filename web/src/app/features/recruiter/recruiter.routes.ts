import { Routes } from '@angular/router';

/** Rotas do recrutador sob /org/:orgId. Dono: agente do portal recrutador. */
export const RECRUITER_ROUTES: Routes = [
  {
    path: 'vagas',
    title: 'Vagas da organizacao',
    loadComponent: () => import('./pages/recruiter-jobs.page').then((m) => m.RecruiterJobsPage),
  },
  {
    path: 'vagas/:jobId/etapas',
    title: 'Configuracao de etapas',
    loadComponent: () => import('./pages/recruiter-stages.page').then((m) => m.RecruiterStagesPage),
  },
  {
    path: 'vagas/:jobId/pipeline',
    title: 'Pipeline (Kanban)',
    loadComponent: () => import('./pages/recruiter-pipeline.page').then((m) => m.RecruiterPipelinePage),
  },
  {
    path: 'vagas/:jobId/candidaturas/:applicationId',
    title: 'Candidatura',
    loadComponent: () =>
      import('./pages/recruiter-application-detail.page').then((m) => m.RecruiterApplicationDetailPage),
  },
  {
    path: 'questionarios',
    title: 'Questionarios de avaliacao',
    loadComponent: () => import('./pages/recruiter-questionnaires.page').then((m) => m.RecruiterQuestionnairesPage),
  },
  {
    path: 'entrevistas',
    title: 'Entrevistas',
    loadComponent: () => import('./pages/recruiter-interviews.page').then((m) => m.RecruiterInterviewsPage),
  },
];
