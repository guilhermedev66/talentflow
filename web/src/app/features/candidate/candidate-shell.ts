import { Component } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { TranslatePipe } from '../../core/i18n/i18n';

/** Navegacao interna do portal do candidato. */
@Component({
  selector: 'tf-candidate-shell',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, TranslatePipe],
  template: `
    <nav class="tf-subnav" [attr.aria-label]="'candidate.nav.label' | t">
      <a routerLink="candidaturas" routerLinkActive="active">{{ 'candidate.nav.applications' | t }}</a>
      <a routerLink="perfil" routerLinkActive="active">{{ 'candidate.nav.profile' | t }}</a>
      <a routerLink="avaliacoes" routerLinkActive="active">{{ 'candidate.nav.assessments' | t }}</a>
      <a routerLink="entrevistas" routerLinkActive="active">{{ 'candidate.nav.interviews' | t }}</a>
      <a routerLink="favoritas" routerLinkActive="active">{{ 'candidate.nav.favorites' | t }}</a>
      <a routerLink="notificacoes" routerLinkActive="active">{{ 'candidate.nav.notifications' | t }}</a>
      <a routerLink="privacidade" routerLinkActive="active">{{ 'candidate.nav.privacy' | t }}</a>
    </nav>
    <router-outlet />
  `,
  styles: `
    .tf-subnav { display: flex; flex-wrap: wrap; gap: var(--space-4); margin-bottom: var(--space-6); border-bottom: 1px solid var(--color-border); padding-bottom: var(--space-3); }
    .active { font-weight: 700; }
  `,
})
export class CandidateShell {}
