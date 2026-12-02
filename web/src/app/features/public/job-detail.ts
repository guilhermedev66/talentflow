import { Component, OnInit, inject, input, signal } from '@angular/core';
import { PublicJobsApi } from '../../api/public-jobs.api';
import { PublicJobDetail } from '../../api/models';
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
  protected readonly job = signal<PublicJobDetail | null>(null);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.api.get(this.id()).subscribe({
      next: (job) => this.job.set(job),
      error: (error: unknown) => this.error.set(errorMessage(error)),
    });
  }
}
