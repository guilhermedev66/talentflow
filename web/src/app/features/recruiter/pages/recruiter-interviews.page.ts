import { Component, inject, signal } from '@angular/core';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { RecruiterApplicationsApi } from '../../../api/recruiter-applications.api';
import { RecruiterJobsApi } from '../../../api/recruiter-jobs.api';
import { RecruiterApplicationItem, RecruiterJob } from '../../../api/recruiter-models';
import { TranslatePipe } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterInterviewsPanelComponent } from '../recruiter-interviews-panel';
import { RecruiterNavComponent } from '../recruiter-nav';

/**
 * Hub de entrevistas da organizacao (`/org/:orgId/entrevistas`).
 * O backend escopa entrevistas por vaga -> candidatura (`/jobs/{jobId}/applications/{applicationId}/interviews`);
 * esta tela permite selecionar a vaga e a candidatura e gerenciar entrevistas diretamente.
 */
@Component({
  selector: 'tf-recruiter-interviews',
  imports: [ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent, RecruiterNavComponent, RecruiterInterviewsPanelComponent],
  template: `
    <tf-recruiter-nav [orgId]="orgId" [jobId]="selectedJobId.value || null" />
    <h1>{{ 'recruiter.iv.title' | t }}</h1>

    @if (error(); as msg) {
      <tf-alert>{{ msg }}</tf-alert>
    }

    <div class="tf-row">
      <label for="iv-hub-job">{{ 'recruiter.iv.selectJob' | t }}</label>
      <select id="iv-hub-job" [formControl]="selectedJobId" (change)="onJobChanged()">
        <option value="">--</option>
        @for (job of jobs(); track job.id) {
          <option [value]="job.id">{{ job.title }} ({{ job.status }})</option>
        }
      </select>

      @if (selectedJobId.value) {
        <label for="iv-hub-app">{{ 'recruiter.iv.selectApp' | t }}</label>
        <select id="iv-hub-app" [formControl]="selectedAppId">
          <option value="">--</option>
          @for (app of applications(); track app.id) {
            <option [value]="app.id">{{ app.fullName || app.id }} · {{ app.stageName || app.status }}</option>
          }
        </select>
      }
    </div>

    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    }

    @if (selectedJobId.value && selectedAppId.value) {
      <p>
        <a [routerLink]="['/org', orgId, 'vagas', selectedJobId.value, 'candidaturas', selectedAppId.value]">
          {{ 'recruiter.pipeline.viewDetail' | t }}
        </a>
      </p>
      <tf-recruiter-interviews-panel
        [orgId]="orgId"
        [jobId]="selectedJobId.value"
        [applicationId]="selectedAppId.value"
      />
    }
  `,
  styles: `
    select { display: block; width: 100%; max-width: 24rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
  `,
})
export class RecruiterInterviewsPage {
  private readonly jobsApi = inject(RecruiterJobsApi);
  private readonly appsApi = inject(RecruiterApplicationsApi);
  private readonly route = inject(ActivatedRoute);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly jobs = signal<RecruiterJob[]>([]);
  protected readonly applications = signal<RecruiterApplicationItem[]>([]);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);

  protected readonly selectedJobId = new FormControl('', { nonNullable: true });
  protected readonly selectedAppId = new FormControl('', { nonNullable: true });

  constructor() {
    this.loading.set(true);
    this.jobsApi.list(this.orgId, { page: 1, pageSize: 50 }).subscribe({
      next: (page) => {
        this.jobs.set(page.items);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loading.set(false);
      },
    });
  }

  protected onJobChanged(): void {
    this.selectedAppId.setValue('');
    this.applications.set([]);
    const jobId = this.selectedJobId.value;
    if (!jobId) return;
    this.loading.set(true);
    this.error.set(null);
    this.appsApi.list(this.orgId, jobId, { page: 1, pageSize: 50 }).subscribe({
      next: (page) => {
        this.applications.set(page.items);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loading.set(false);
      },
    });
  }
}
