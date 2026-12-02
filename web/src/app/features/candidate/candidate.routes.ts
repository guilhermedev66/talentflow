import { Routes } from '@angular/router';
import { PlaceholderPage } from '../placeholder';

/** Portal do candidato (guardado por authGuard + candidateGuard no app.routes). Paginas por milestone: M10 spec secao 9. */
export const CANDIDATE_ROUTES: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'candidaturas' },
  { path: 'perfil', title: 'Meu perfil e curriculo', component: PlaceholderPage },
  { path: 'candidaturas', title: 'Minhas candidaturas', component: PlaceholderPage },
  { path: 'avaliacoes', title: 'Avaliacoes', component: PlaceholderPage },
  { path: 'entrevistas', title: 'Entrevistas', component: PlaceholderPage },
  { path: 'favoritas', title: 'Vagas favoritas', component: PlaceholderPage },
  { path: 'privacidade', title: 'Meus dados (exportar e excluir)', component: PlaceholderPage },
  { path: 'notificacoes', title: 'Notificacoes', component: PlaceholderPage },
];
