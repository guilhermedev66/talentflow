import { Component, inject, signal } from '@angular/core';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { PublicJobsApi } from '../../api/public-jobs.api';
import { PublicJobPage } from '../../api/models';
import { errorMessage } from '../../core/http/error-message';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AlertComponent } from '../../shared/ui/alert';

@Component({
  selector: 'tf-jobs-list',
  imports: [ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'jobs.title' | t }}</h1>
    <form class="tf-row" (ngSubmit)="search()" role="search">
      <label for="q">{{ 'jobs.query' | t }}</label>
      <input id="q" type="search" maxlength="100" [formControl]="q" />
      <label for="location">{{ 'jobs.location' | t }}</label>
      <input id="location" type="search" maxlength="100" [formControl]="location" />
      <label for="workMode">{{ 'jobs.workMode' | t }}</label>
      <select id="workMode" [formControl]="workMode">
        <option value="">{{ 'jobs.workMode.any' | t }}</option>
        <option value="Remote">{{ 'jobs.workMode.Remote' | t }}</option>
        <option value="Hybrid">{{ 'jobs.workMode.Hybrid' | t }}</option>
        <option value="OnSite">{{ 'jobs.workMode.OnSite' | t }}</option>
      </select>
      <button type="submit">{{ 'common.search' | t }}</button>
    </form>

    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (data(); as page) {
      @if (page.items.length === 0) {
        <p>{{ 'jobs.empty' | t }}</p>
      }
      <ul class="tf-list">
        @for (job of page.items; track job.id) {
          <li>
            <!-- Texto da vaga e plano: sempre interpolacao, nunca [innerHTML]. -->
            <a [routerLink]="['/vagas', job.id]">{{ job.title }}</a>
            <span>{{ job.organization.name }} · {{ job.location }} · {{ job.workMode }}</span>
          </li>
        }
      </ul>
      <nav aria-label="Paginacao">
        <button type="button" (click)="go(page.page - 1)" [disabled]="page.page <= 1">{{ 'common.previous' | t }}</button>
        <button type="button" (click)="go(page.page + 1)" [disabled]="page.page * page.pageSize >= page.total">
          {{ 'common.next' | t }}
        </button>
      </nav>
    }
  `,
})
export class JobsListPage {
  private readonly api = inject(PublicJobsApi);
  protected readonly q = new FormControl('', { nonNullable: true });
  protected readonly location = new FormControl('', { nonNullable: true });
  protected readonly workMode = new FormControl('', { nonNullable: true });
  protected readonly data = signal<PublicJobPage | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);

  constructor() {
    this.go(1);
  }

  protected search(): void {
    this.go(1);
  }

  protected go(page: number): void {
    this.loading.set(true);
    this.error.set(null);
    this.api
      .list({ page, q: this.q.value.trim(), location: this.location.value.trim(), workMode: this.workMode.value }).subscribe({
      next: (result) => {
        this.data.set(result);
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.error.set(errorMessage(error));
        this.loading.set(false);
      },
    });
  }
}
