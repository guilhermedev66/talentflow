import { Component, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from './core/auth/auth.service';
import { TranslatePipe } from './core/i18n/i18n';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, TranslatePipe],
  template: `
    <a class="tf-skip" href="#conteudo">{{ 'nav.skip' | t }}</a>
    <header class="tf-header">
      <a class="tf-brand" routerLink="/">{{ 'app.name' | t }}</a>
      <nav aria-label="Principal">
        <a routerLink="/vagas" routerLinkActive="active">{{ 'nav.jobs' | t }}</a>
        @if (auth.isAuthenticated()) {
          @if (auth.isCandidate()) {
            <a routerLink="/candidato" routerLinkActive="active">Candidato</a>
          }
          <a routerLink="/org" routerLinkActive="active">Organizacao</a>
          <button type="button" class="tf-link" (click)="logout()">{{ 'nav.logout' | t }}</button>
          <button type="button" class="tf-link" (click)="logoutAll()">{{ 'nav.logoutAll' | t }}</button>
        } @else {
          <a routerLink="/entrar" routerLinkActive="active">{{ 'nav.login' | t }}</a>
          <a routerLink="/cadastro" routerLinkActive="active">{{ 'nav.register' | t }}</a>
        }
      </nav>
    </header>
    <main id="conteudo" tabindex="-1"><router-outlet /></main>
  `,
})
export class App {
  protected readonly auth = inject(AuthService);

  protected logout(): void {
    this.auth.logout().subscribe();
  }

  protected logoutAll(): void {
    this.auth.logoutAll().subscribe();
  }
}
