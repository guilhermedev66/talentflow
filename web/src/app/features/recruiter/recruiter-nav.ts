import { Component, input } from '@angular/core';
import { RouterLink, RouterLinkActive } from '@angular/router';
import { TranslatePipe } from '../../core/i18n/i18n';

/** Barra de navegacao neutra do portal recrutador (usa apenas tokens CSS globais). */
@Component({
  selector: 'tf-recruiter-nav',
  imports: [RouterLink, RouterLinkActive, TranslatePipe],
  template: `
    <!-- Links gerais ficam no OrgShell (navegacao unica); aqui so os da vaga selecionada. -->
    @if (jobId(); as jid) {
      <nav class="tf-rec-nav" [attr.aria-label]="'recruiter.nav.aria' | t">
        <a [routerLink]="['/org', orgId(), 'vagas', jid, 'pipeline']" routerLinkActive="tf-rec-nav--active">
          {{ 'recruiter.nav.pipeline' | t }}
        </a>
        <a [routerLink]="['/org', orgId(), 'vagas', jid, 'etapas']" routerLinkActive="tf-rec-nav--active">
          {{ 'recruiter.nav.stages' | t }}
        </a>
      </nav>
    }
  `,
  styles: `
    .tf-rec-nav {
      display: flex;
      flex-wrap: wrap;
      gap: var(--space-3);
      align-items: center;
      padding: var(--space-2) var(--space-3);
      margin-bottom: var(--space-4);
      background: var(--color-surface-alt);
      border: 1px solid var(--color-border);
      border-radius: var(--radius-md);
    }
    .tf-rec-nav a { text-decoration: none; font-weight: 500; }
    .tf-rec-nav a.tf-rec-nav--active { text-decoration: underline; font-weight: 700; }
    .tf-rec-nav__sep { color: var(--color-text-muted); }
  `,
})
export class RecruiterNavComponent {
  readonly orgId = input.required<string>();
  readonly jobId = input<string | null>(null);
}
