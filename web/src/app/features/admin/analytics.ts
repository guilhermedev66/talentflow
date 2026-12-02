import { CommonModule } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { forkJoin } from 'rxjs';
import { AdminAnalyticsApi, AnalyticsFunnel, AnalyticsInterviews, AnalyticsOverview, AnalyticsPeriod, AnalyticsStageTimes, OrganizationJob } from '../../api/admin-analytics.api';
import { TranslatePipe } from '../../core/i18n/i18n';
import { AdminNavComponent } from './admin-nav';
import { adminErrorMessage, adminText, organizationRouteId } from './admin-page-support';

@Component({ selector: 'tf-admin-analytics', standalone: true, imports: [CommonModule, ReactiveFormsModule, TranslatePipe, AdminNavComponent], template: `
  <main class="admin-page" aria-labelledby="analytics-title"><tf-admin-nav /><h1 id="analytics-title">{{ 'admin.analytics.title' | t }}</h1>
    <label for="period">{{ 'admin.analytics.period' | t }}</label>
    <select id="period" [formControl]="period"><option value="30d">30 dias</option><option value="90d">90 dias</option><option value="365d">365 dias</option></select>
    @if (loading()) { <p role="status" aria-live="polite">{{ 'common.loading' | t }}</p> } @if (error()) { <p role="alert">{{ error() }}</p> }
    @if (!loading() && overview(); as summary) {
      <section aria-labelledby="overview-title"><h2 id="overview-title">{{ 'admin.analytics.overview' | t }}</h2>
        <dl class="metrics"><div><dt>{{ 'admin.analytics.applications' | t }}</dt><dd>{{ metric(summary.applications) }}</dd></div>
          <div><dt>{{ 'admin.analytics.hires' | t }}</dt><dd>{{ metric(summary.hires) }}</dd></div><div><dt>{{ 'admin.analytics.interviews' | t }}</dt><dd>{{ metric(summary.interviews) }}</dd></div></dl>
      </section>
      <section aria-labelledby="interviews-title"><h2 id="interviews-title">{{ 'admin.analytics.interviewsByStatus' | t }}</h2>
        <p>{{ metric(interviews()?.total) }}</p><ul>@for (row of interviews()?.byStatus ?? []; track row.status) { <li>{{ row.status }}: {{ metric(row.candidates) }}</li> }</ul>
      </section>
      <section aria-labelledby="funnel-title"><h2 id="funnel-title">{{ 'admin.analytics.funnel' | t }}</h2>
        <label for="job">{{ 'admin.analytics.job' | t }}</label><select id="job" [formControl]="jobId"><option value="">{{ 'admin.analytics.selectJob' | t }}</option>@for (job of jobs(); track job.id) { <option [value]="job.id">{{ job.title }} — {{ job.status }}</option> }</select>
        @if (jobs().length === 0) { <p>{{ 'admin.analytics.noJobs' | t }}</p> }
        @if (funnel(); as data) { <p>{{ 'admin.analytics.applied' | t }}: {{ metric(data.applied) }}</p><table><thead><tr><th scope="col">{{ 'admin.analytics.stage' | t }}</th><th scope="col">{{ 'admin.analytics.reached' | t }}</th></tr></thead>
          <tbody>@for (row of data.stages; track row.stageId) { <tr><th scope="row">{{ row.name }}</th><td>{{ metric(row.reached) }}</td></tr> }</tbody></table>
          <h3>{{ 'admin.analytics.outcomes' | t }}</h3><ul><li>{{ 'admin.analytics.rejected' | t }}: {{ metric(data.outcomes.rejected) }}</li><li>{{ 'admin.analytics.withdrawn' | t }}: {{ metric(data.outcomes.withdrawn) }}</li><li>{{ 'admin.analytics.hired' | t }}: {{ metric(data.outcomes.hired) }}</li></ul>
        }
      </section>
      <section aria-labelledby="stage-times-title"><h2 id="stage-times-title">{{ 'admin.analytics.stageTimes' | t }}</h2>
        @if (stageTimes(); as times) { <table><thead><tr><th scope="col">{{ 'admin.analytics.stage' | t }}</th><th scope="col">{{ 'admin.analytics.median' | t }}</th><th scope="col">{{ 'admin.analytics.sampleSize' | t }}</th></tr></thead>
          <tbody>@for (row of times.stages; track row.stageId) { <tr><th scope="row">{{ row.name }}</th><td>{{ row.suppressed ? ('admin.analytics.insufficient' | t) : (row.medianHours ?? ('admin.analytics.insufficient' | t)) }}</td><td>{{ row.suppressed ? ('admin.analytics.insufficient' | t) : (row.sampleSize ?? ('admin.analytics.insufficient' | t)) }}</td></tr> }</tbody></table> }
      </section>
    }
  </main>`, styles: `.admin-page { max-width: 68rem; margin: 0 auto; padding: var(--space-6); color: var(--color-text); } .metrics { display:flex; flex-wrap:wrap; gap:var(--space-4); } .metrics div { padding:var(--space-3); border:1px solid var(--color-border); border-radius:var(--radius-md); } table { border-collapse:collapse; width:100%; } th,td { text-align:left; padding:var(--space-2); border-bottom:1px solid var(--color-border); } section { margin-block:var(--space-6); }` })
export class AnalyticsPage {
  private readonly api = inject(AdminAnalyticsApi); private readonly orgId = organizationRouteId(inject(ActivatedRoute)); private readonly fb = inject(FormBuilder).nonNullable;
  readonly period = this.fb.control<AnalyticsPeriod>('30d'); readonly jobId = this.fb.control('');
  readonly jobs = signal<OrganizationJob[]>([]); readonly overview = signal<AnalyticsOverview | null>(null); readonly interviews = signal<AnalyticsInterviews | null>(null);
  readonly funnel = signal<AnalyticsFunnel | null>(null); readonly stageTimes = signal<AnalyticsStageTimes | null>(null); readonly loading = signal(true); readonly error = signal('');
  private readonly messages = { unauthorized:'admin.error.unauthorized', notFound:'admin.error.notFound', conflict:'admin.error.conflict', rateLimited:'admin.error.rateLimited', validation:'admin.error.validation', network:'admin.error.network', generic:'admin.error.generic' };
  constructor() {
    this.api.jobs(this.orgId).subscribe({ next: page => this.jobs.set(page.items), error: e => this.error.set(adminErrorMessage(e, this.messages)) });
    this.period.valueChanges.subscribe(value => this.refresh(value)); this.jobId.valueChanges.subscribe(id => this.loadJob(id, this.period.value)); this.refresh(this.period.value);
  }
  metric(value: { suppressed: boolean; count?: number | null } | null | undefined): string {
    if (!value || value.suppressed || value.count === null || value.count === undefined) return adminText('admin.analytics.insufficient');
    return String(value.count);
  }
  private refresh(period: AnalyticsPeriod): void {
    this.loading.set(true); this.error.set(''); this.funnel.set(null); this.stageTimes.set(null);
    forkJoin({ overview: this.api.overview(this.orgId, period), interviews: this.api.interviews(this.orgId, period) }).subscribe({
      next: result => { this.overview.set(result.overview); this.interviews.set(result.interviews); this.loading.set(false); this.loadJob(this.jobId.value, period); },
      error: e => { this.error.set(adminErrorMessage(e, this.messages)); this.loading.set(false); },
    });
  }
  private loadJob(id: string, period: AnalyticsPeriod): void {
    this.funnel.set(null); this.stageTimes.set(null); if (!id) return;
    forkJoin({ funnel: this.api.funnel(this.orgId, id, period), times: this.api.stageTimes(this.orgId, id, period) }).subscribe({
      next: result => { this.funnel.set(result.funnel); this.stageTimes.set(result.times); }, error: e => this.error.set(adminErrorMessage(e, this.messages)),
    });
  }
}
