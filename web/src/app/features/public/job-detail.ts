import { Component, OnInit, inject, input, signal } from '@angular/core';
import { CandidateFavoritesApi } from '../../api/candidate-engagement.api';
import { PublicJobsApi } from '../../api/public-jobs.api';
import { PublicJobDetail } from '../../api/models';
import { ApiError } from '../../core/http/api-error';
import { AuthService } from '../../core/auth/auth.service';
import { errorMessage } from '../../core/http/error-message';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AlertComponent } from '../../shared/ui/alert';
import { ApplyFormComponent } from '../candidate/applications/apply-form';

@Component({
  selector: 'tf-job-detail',
  imports: [TranslatePipe, AlertComponent, ApplyFormComponent],
  template: `
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    } @else if (job(); as j) {
      <h1>{{ j.title }}</h1>
      <p>{{ j.organization.name }} · {{ j.location }} · {{ j.workMode }} · {{ j.employmentType }}</p>
      <!-- Plain text vindo do backend: white-space preserva quebras; jamais [innerHTML]. -->
      <p class="tf-prewrap">{{ j.description }}</p>
      <ul>
        @for (r of j.requirements; track r.id) {
          <li>{{ r.text }}</li>
        }
      </ul>
      @if (auth.isCandidate()) {
        @if (favorited()) {
          <p role="status">{{ 'jobs.favorited' | t }}</p>
        } @else {
          <button type="button" (click)="favorite(j.id)" [disabled]="favoriteBusy()">{{ 'jobs.favorite' | t }}</button>
        }
        @if (favoriteError()) {
          <p role="alert">{{ 'jobs.favorite.error' | t }}</p>
        }
      }
      <tf-apply-form [jobId]="j.id" />
    } @else {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    }
  `,
})
export class JobDetailPage implements OnInit {
  /** Vem do parametro de rota (withComponentInputBinding). */
  readonly id = input.required<string>();
  private readonly api = inject(PublicJobsApi);
  private readonly favorites = inject(CandidateFavoritesApi);
  protected readonly auth = inject(AuthService);
  protected readonly favorited = signal(false);
  protected readonly favoriteBusy = signal(false);
  protected readonly favoriteError = signal(false);
  protected readonly job = signal<PublicJobDetail | null>(null);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.api.get(this.id()).subscribe({
      next: (job) => this.job.set(job),
      error: (error: unknown) => this.error.set(errorMessage(error)),
    });
  }

  protected favorite(jobId: string): void {
    this.favoriteBusy.set(true);
    this.favoriteError.set(false);
    this.favorites.add(jobId).subscribe({
      next: () => {
        this.favorited.set(true);
        this.favoriteBusy.set(false);
      },
      error: (error: unknown) => {
        // 409 = ja favoritada: estado final igual ao desejado.
        if (error instanceof ApiError && error.kind === 'conflict') this.favorited.set(true);
        else this.favoriteError.set(true);
        this.favoriteBusy.set(false);
      },
    });
  }
}
