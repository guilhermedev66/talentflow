import { DatePipe } from '@angular/common';
import { Component, computed, inject, signal } from '@angular/core';
import { FormBuilder, FormControl, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { RecruiterJobsApi } from '../../../api/recruiter-jobs.api';
import {
  EmploymentType,
  JobRequirement,
  JobStatus,
  JobStatusHistoryItem,
  JobTransitionAction,
  JobWriteRequest,
  PagedResult,
  RecruiterJob,
  RecruiterJobDetail,
  RequirementKind,
  SeniorityLevel,
  WorkMode,
} from '../../../api/recruiter-models';
import { OrgContext } from '../../../core/auth/org-context';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterNavComponent } from '../recruiter-nav';
import {
  EMPLOYMENT_TYPE_OPTIONS,
  JOB_STATUS_LABELS,
  REQUIREMENT_KIND_OPTIONS,
  SENIORITY_OPTIONS,
  WORK_MODE_OPTIONS,
  isoToLocalDatetimeInput,
  localDatetimeToIsoWithOffset,
  salaryRangeValidator,
} from '../recruiter-validators';

@Component({
  selector: 'tf-recruiter-jobs',
  imports: [DatePipe, ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent, FieldComponent, RecruiterNavComponent],
  template: `
    <tf-recruiter-nav [orgId]="orgId" [jobId]="selectedDetail()?.job?.id ?? null" />
    <h1>{{ 'recruiter.jobs.title' | t }}</h1>

    <div class="tf-row">
      <label for="job-status-filter">{{ 'recruiter.jobs.filterStatus' | t }}</label>
      <select id="job-status-filter" [formControl]="statusFilter" (change)="loadJobs(1)">
        <option value="">{{ 'recruiter.jobs.allStatuses' | t }}</option>
        @for (st of allStatuses; track st) {
          <option [value]="st">{{ statusLabel(st) }}</option>
        }
      </select>
      <button type="button" (click)="openCreate()">{{ 'recruiter.jobs.new' | t }}</button>
    </div>

    @if (error(); as msg) {
      <tf-alert>
        {{ msg }}
        @if (staleEtag() && selectedDetail(); as d) {
          <button type="button" class="tf-link" (click)="selectJob(d.job.id)">
            {{ 'recruiter.common.reload' | t }}
          </button>
        }
      </tf-alert>
    }
    @if (info(); as msg) {
      <tf-alert kind="info">{{ msg }}</tf-alert>
    }

    @if (loadingList()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (jobsPage(); as page) {
      @if (page.items.length === 0) {
        <p>{{ 'recruiter.jobs.empty' | t }}</p>
      } @else {
        <ul class="tf-list">
          @for (job of page.items; track job.id) {
            <li>
              <div class="tf-row">
                <strong>{{ job.title }}</strong>
                <span>· {{ statusLabel(job.status) }} · {{ job.location }} · {{ job.workMode }}</span>
              </div>
              <div class="tf-row">
                <button type="button" class="tf-link" (click)="selectJob(job.id)">
                  {{ 'recruiter.common.edit' | t }}
                </button>
                <a [routerLink]="['/org', orgId, 'vagas', job.id, 'pipeline']">{{ 'recruiter.nav.pipeline' | t }}</a>
                <a [routerLink]="['/org', orgId, 'vagas', job.id, 'etapas']">{{ 'recruiter.nav.stages' | t }}</a>
              </div>
            </li>
          }
        </ul>
        <nav aria-label="Paginacao de vagas" class="tf-row">
          <button type="button" (click)="loadJobs(page.page - 1)" [disabled]="page.page <= 1">
            {{ 'common.previous' | t }}
          </button>
          <span>{{ 'recruiter.common.page' | t: { page: page.page } }}</span>
          <button type="button" (click)="loadJobs(page.page + 1)" [disabled]="page.page * page.pageSize >= page.total">
            {{ 'common.next' | t }}
          </button>
        </nav>
      }
    }

    @if (creating() || selectedDetail()) {
      <section class="tf-rec-box" aria-labelledby="job-form-heading">
        <div class="tf-row">
          <h2 id="job-form-heading">
            {{ creating() ? ('recruiter.jobs.new' | t) : ('recruiter.jobs.editTitle' | t) }}
          </h2>
          @if (selectedDetail(); as d) {
            <span>({{ statusLabel(d.job.status) }})</span>
          }
        </div>

        @if (isPublished()) {
          <tf-alert kind="info">{{ 'recruiter.jobs.publishedNotice' | t }}</tf-alert>
        }

        <form [formGroup]="jobForm" (ngSubmit)="saveJob()" novalidate>
          <tf-field
            [label]="'recruiter.jobs.field.title' | t"
            [control]="jobForm.controls.title"
            [serverErrors]="fieldErrors()['title'] ?? []"
            forId="job-title"
          >
            <input id="job-title" type="text" maxlength="120" formControlName="title" [readonly]="isPublished()" />
          </tf-field>

          <tf-field
            [label]="'recruiter.jobs.field.description' | t"
            [control]="jobForm.controls.description"
            [serverErrors]="fieldErrors()['description'] ?? []"
            forId="job-desc"
          >
            <textarea id="job-desc" rows="5" maxlength="10000" formControlName="description"></textarea>
          </tf-field>

          <tf-field
            [label]="'recruiter.jobs.field.location' | t"
            [control]="jobForm.controls.location"
            [serverErrors]="fieldErrors()['location'] ?? []"
            forId="job-location"
          >
            <input id="job-location" type="text" maxlength="120" formControlName="location" [readonly]="isPublished()" />
          </tf-field>

          <div class="tf-row">
            <tf-field [label]="'recruiter.jobs.field.workMode' | t" [control]="jobForm.controls.workMode" forId="job-wm">
              <select id="job-wm" formControlName="workMode">
                @for (o of workModeOptions; track o.value) {
                  <option [value]="o.value">{{ o.label }}</option>
                }
              </select>
            </tf-field>
            <tf-field [label]="'recruiter.jobs.field.employmentType' | t" [control]="jobForm.controls.employmentType" forId="job-et">
              <select id="job-et" formControlName="employmentType">
                @for (o of employmentTypeOptions; track o.value) {
                  <option [value]="o.value">{{ o.label }}</option>
                }
              </select>
            </tf-field>
            <tf-field [label]="'recruiter.jobs.field.seniority' | t" [control]="jobForm.controls.seniority" forId="job-sen">
              <select id="job-sen" formControlName="seniority">
                @for (o of seniorityOptions; track o.value) {
                  <option [value]="o.value">{{ o.label }}</option>
                }
              </select>
            </tf-field>
          </div>

          <div class="tf-row">
            <tf-field [label]="'recruiter.jobs.field.salaryMin' | t" [control]="jobForm.controls.salaryMin" forId="job-smin">
              <input id="job-smin" type="number" min="0" formControlName="salaryMin" [readonly]="isPublished()" />
            </tf-field>
            <tf-field [label]="'recruiter.jobs.field.salaryMax' | t" [control]="jobForm.controls.salaryMax" forId="job-smax">
              <input id="job-smax" type="number" min="0" formControlName="salaryMax" [readonly]="isPublished()" />
            </tf-field>
            <tf-field [label]="'recruiter.jobs.field.currency' | t" [control]="jobForm.controls.currency" forId="job-curr">
              <input id="job-curr" type="text" maxlength="3" formControlName="currency" [readonly]="isPublished()" />
            </tf-field>
          </div>

          @if (jobForm.touched && jobForm.errors?.['salaryRange']) {
            <p class="tf-err" role="alert">{{ 'recruiter.error.salaryRange' | t }}</p>
          }

          <div class="tf-row">
            <label>
              <input type="checkbox" formControlName="showSalary" />
              {{ 'recruiter.jobs.field.showSalary' | t }}
            </label>
          </div>

          <tf-field
            [label]="'recruiter.jobs.field.closesAt' | t"
            [control]="jobForm.controls.closesAt"
            [serverErrors]="fieldErrors()['closesAt'] ?? []"
            forId="job-closes"
          >
            <input id="job-closes" type="datetime-local" formControlName="closesAt" />
          </tf-field>

          <div class="tf-row">
            <button type="submit" [disabled]="busy() || isClosedOrArchived()">
              {{ busy() ? ('recruiter.common.saving' | t) : ('recruiter.common.save' | t) }}
            </button>
            <button type="button" class="tf-link" (click)="closeEditor()">
              {{ 'recruiter.common.cancel' | t }}
            </button>
          </div>
        </form>

        @if (selectedDetail(); as detail) {
          <hr />
          <h3>{{ 'recruiter.jobs.lifecycle.title' | t }}</h3>
          <div class="tf-row">
            <label for="job-transition-reason">{{ 'recruiter.jobs.lifecycle.reason' | t }}</label>
            <input id="job-transition-reason" type="text" maxlength="300" [formControl]="transitionReason" />
          </div>
          <div class="tf-row">
            @if (detail.job.status === 'Draft') {
              <button type="button" (click)="runTransition('publish')" [disabled]="busy()">
                {{ 'recruiter.jobs.lifecycle.publish' | t }}
              </button>
            }
            @if (detail.job.status === 'Published') {
              <button type="button" (click)="runTransition('pause')" [disabled]="busy()">
                {{ 'recruiter.jobs.lifecycle.pause' | t }}
              </button>
            }
            @if (detail.job.status === 'Paused') {
              <button type="button" (click)="runTransition('resume')" [disabled]="busy()">
                {{ 'recruiter.jobs.lifecycle.resume' | t }}
              </button>
            }
            @if (detail.job.status === 'Published' || detail.job.status === 'Paused') {
              <button type="button" (click)="runTransition('close')" [disabled]="busy()">
                {{ 'recruiter.jobs.lifecycle.close' | t }}
              </button>
            }
            @if (isAdmin() && detail.job.status !== 'Archived') {
              <button type="button" (click)="runTransition('archive')" [disabled]="busy()">
                {{ 'recruiter.jobs.lifecycle.archive' | t }}
              </button>
            }
          </div>

          <hr />
          <h3>{{ 'recruiter.jobs.requirements.title' | t }}</h3>
          @if (!requirementsEditable()) {
            <p class="tf-muted">{{ 'recruiter.jobs.requirements.locked' | t }}</p>
          }
          @if (detail.requirements.length === 0) {
            <p>{{ 'recruiter.jobs.requirements.empty' | t }}</p>
          } @else {
            <ul class="tf-list">
              @for (req of detail.requirements; track req.id) {
                <li>
                  <div class="tf-row">
                    <span>[{{ req.kind }}] {{ req.text }}</span>
                    @if (req.minYears !== null) {
                      <span>· {{ req.minYears }}+ anos</span>
                    }
                    <span>· {{ req.isRequired ? ('recruiter.jobs.requirements.required' | t) : ('recruiter.common.optional' | t) }}</span>
                    @if (requirementsEditable()) {
                      <button type="button" class="tf-link" (click)="startEditRequirement(req)" [disabled]="busy()">
                        {{ 'recruiter.common.edit' | t }}
                      </button>
                      <button type="button" class="tf-link" (click)="deleteRequirement(req.id)" [disabled]="busy()">
                        {{ 'recruiter.common.delete' | t }}
                      </button>
                    }
                  </div>
                </li>
              }
            </ul>
          }

          @if (requirementsEditable()) {
            <form [formGroup]="reqForm" (ngSubmit)="saveRequirement()" novalidate>
              <div class="tf-row">
                <tf-field [label]="'recruiter.jobs.requirements.kind' | t" [control]="reqForm.controls.kind" forId="req-kind">
                  <select id="req-kind" formControlName="kind">
                    @for (o of requirementKindOptions; track o.value) {
                      <option [value]="o.value">{{ o.label }}</option>
                    }
                  </select>
                </tf-field>
                <tf-field [label]="'recruiter.jobs.requirements.minYears' | t" [control]="reqForm.controls.minYears" forId="req-years">
                  <input id="req-years" type="number" min="0" max="50" formControlName="minYears" />
                </tf-field>
              </div>
              <tf-field
                [label]="'recruiter.jobs.requirements.text' | t"
                [control]="reqForm.controls.text"
                [serverErrors]="fieldErrors()['text'] ?? []"
                forId="req-text"
              >
                <input id="req-text" type="text" maxlength="300" formControlName="text" />
              </tf-field>
              <div class="tf-row">
                <label>
                  <input type="checkbox" formControlName="isRequired" />
                  {{ 'recruiter.jobs.requirements.required' | t }}
                </label>
                <button type="submit" [disabled]="busy()">
                  {{ editingReqId() ? ('recruiter.common.save' | t) : ('recruiter.jobs.requirements.add' | t) }}
                </button>
                @if (editingReqId()) {
                  <button type="button" class="tf-link" (click)="cancelEditRequirement()">
                    {{ 'recruiter.common.cancel' | t }}
                  </button>
                }
              </div>
            </form>
          }

          <hr />
          <h3>{{ 'recruiter.jobs.history.title' | t }}</h3>
          @if (historyItems().length === 0) {
            <p>{{ 'recruiter.jobs.history.empty' | t }}</p>
          } @else {
            <ul class="tf-list">
              @for (h of historyItems(); track h.id) {
                <li>
                  <span>{{ h.at | date: 'short' }} — {{ statusLabel(h.from) }} → {{ statusLabel(h.to) }}</span>
                  @if (h.reason) {
                    <span class="tf-muted tf-prewrap">{{ h.reason }}</span>
                  }
                </li>
              }
            </ul>
          }
        }
      </section>
    }
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-top: var(--space-4); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    .tf-err { color: var(--color-danger); font-size: var(--font-size-sm); }
    select, textarea { display: block; width: 100%; max-width: 40rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
    input[type='checkbox'] { display: inline; width: auto; margin-right: var(--space-2); }
    hr { border: none; border-top: 1px solid var(--color-border); margin: var(--space-4) 0; }
  `,
})
export class RecruiterJobsPage {
  private readonly api = inject(RecruiterJobsApi);
  private readonly route = inject(ActivatedRoute);
  private readonly orgContext = inject(OrgContext);
  private readonly fb = inject(FormBuilder);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly allStatuses: JobStatus[] = ['Draft', 'Published', 'Paused', 'Closed', 'Archived'];
  protected readonly workModeOptions = WORK_MODE_OPTIONS;
  protected readonly employmentTypeOptions = EMPLOYMENT_TYPE_OPTIONS;
  protected readonly seniorityOptions = SENIORITY_OPTIONS;
  protected readonly requirementKindOptions = REQUIREMENT_KIND_OPTIONS;

  protected readonly statusFilter = new FormControl<JobStatus | ''>('', { nonNullable: true });
  protected readonly transitionReason = new FormControl('', { nonNullable: true, validators: [Validators.maxLength(300)] });

  protected readonly jobsPage = signal<PagedResult<RecruiterJob> | null>(null);
  protected readonly selectedDetail = signal<RecruiterJobDetail | null>(null);
  protected readonly jobEtag = signal<string | null>(null);
  protected readonly historyItems = signal<JobStatusHistoryItem[]>([]);
  protected readonly creating = signal(false);
  protected readonly editingReqId = signal<string | null>(null);
  protected readonly loadingList = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly isAdmin = signal(false);

  protected readonly isPublished = computed(() => !this.creating() && this.selectedDetail()?.job.status === 'Published');
  protected readonly isClosedOrArchived = computed(() => {
    const st = this.selectedDetail()?.job.status;
    return !this.creating() && (st === 'Closed' || st === 'Archived');
  });
  protected readonly requirementsEditable = computed(() => {
    const st = this.selectedDetail()?.job.status;
    return st === 'Draft' || st === 'Paused';
  });

  protected readonly jobForm = this.fb.nonNullable.group(
    {
      title: ['', [Validators.required, Validators.maxLength(120)]],
      description: ['', [Validators.required, Validators.maxLength(10000)]],
      location: ['', [Validators.required, Validators.maxLength(120)]],
      workMode: ['Remote' as WorkMode, [Validators.required]],
      employmentType: ['FullTime' as EmploymentType, [Validators.required]],
      seniority: ['Mid' as SeniorityLevel, [Validators.required]],
      salaryMin: ['' as string | number],
      salaryMax: ['' as string | number],
      currency: ['BRL', [Validators.maxLength(3)]],
      showSalary: [false],
      closesAt: [''],
    },
    { validators: [salaryRangeValidator] },
  );

  protected readonly reqForm = this.fb.nonNullable.group({
    kind: ['Skill' as RequirementKind, [Validators.required]],
    text: ['', [Validators.required, Validators.maxLength(300)]],
    isRequired: [true],
    minYears: ['' as string | number],
  });

  constructor() {
    this.loadJobs(1);
    void this.orgContext.roleIn(this.orgId).then((role) => this.isAdmin.set(role === 'OrganizationAdmin'));
  }

  protected statusLabel(status: JobStatus): string {
    return JOB_STATUS_LABELS[status];
  }

  protected loadJobs(page: number): void {
    this.loadingList.set(true);
    this.error.set(null);
    this.api.list(this.orgId, { page, pageSize: 20, status: this.statusFilter.value }).subscribe({
      next: (res) => {
        this.jobsPage.set(res);
        this.loadingList.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loadingList.set(false);
      },
    });
  }

  protected openCreate(): void {
    this.creating.set(true);
    this.selectedDetail.set(null);
    this.jobEtag.set(null);
    this.historyItems.set([]);
    this.error.set(null);
    this.info.set(null);
    this.fieldErrors.set({});
    this.jobForm.enable();
    this.jobForm.reset({
      title: '',
      description: '',
      location: '',
      workMode: 'Remote',
      employmentType: 'FullTime',
      seniority: 'Mid',
      salaryMin: '',
      salaryMax: '',
      currency: 'BRL',
      showSalary: false,
      closesAt: '',
    });
  }

  protected closeEditor(): void {
    this.creating.set(false);
    this.selectedDetail.set(null);
    this.jobEtag.set(null);
    this.historyItems.set([]);
    this.editingReqId.set(null);
  }

  protected selectJob(jobId: string): void {
    this.creating.set(false);
    this.error.set(null);
    this.info.set(null);
    this.staleEtag.set(false);
    this.fieldErrors.set({});
    this.busy.set(true);

    this.api.get(this.orgId, jobId).subscribe({
      next: (res) => {
        this.selectedDetail.set(res.data);
        this.jobEtag.set(res.etag);
        this.populateJobForm(res.data.job);
        this.busy.set(false);
        this.loadHistory(jobId);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected saveJob(): void {
    this.jobForm.markAllAsTouched();
    this.error.set(null);
    this.info.set(null);
    this.fieldErrors.set({});
    if (this.jobForm.invalid || this.busy()) return;

    const payload = this.buildJobPayload();
    this.busy.set(true);

    if (this.creating()) {
      this.api.create(this.orgId, payload).subscribe({
        next: (res) => {
          this.creating.set(false);
          this.jobEtag.set(res.etag);
          this.selectedDetail.set({ job: res.data, requirements: [] });
          this.populateJobForm(res.data);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadJobs(1);
          this.loadHistory(res.data.id);
        },
        error: (err: unknown) => this.handleError(err),
      });
      return;
    }

    const detail = this.selectedDetail();
    const etag = this.jobEtag();
    if (!detail || !etag) {
      this.error.set(t('error.precondition_required'));
      this.staleEtag.set(true);
      this.busy.set(false);
      return;
    }

    this.api.update(this.orgId, detail.job.id, payload, etag).subscribe({
      next: (res) => {
        this.jobEtag.set(res.etag);
        this.selectedDetail.set({ ...detail, job: res.data });
        this.populateJobForm(res.data);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.loadJobs(this.jobsPage()?.page ?? 1);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected runTransition(action: JobTransitionAction): void {
    const detail = this.selectedDetail();
    const etag = this.jobEtag();
    if (!detail || !etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);

    this.api.transition(this.orgId, detail.job.id, action, this.transitionReason.value, etag).subscribe({
      next: (res) => {
        this.jobEtag.set(res.etag);
        this.selectedDetail.set({ ...detail, job: res.data });
        this.populateJobForm(res.data);
        this.transitionReason.setValue('');
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.loadJobs(this.jobsPage()?.page ?? 1);
        this.loadHistory(detail.job.id);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected startEditRequirement(req: JobRequirement): void {
    this.editingReqId.set(req.id);
    this.reqForm.setValue({
      kind: req.kind,
      text: req.text,
      isRequired: req.isRequired,
      minYears: req.minYears ?? '',
    });
  }

  protected cancelEditRequirement(): void {
    this.editingReqId.set(null);
    this.reqForm.reset({ kind: 'Skill', text: '', isRequired: true, minYears: '' });
  }

  protected saveRequirement(): void {
    this.reqForm.markAllAsTouched();
    const detail = this.selectedDetail();
    const etag = this.jobEtag();
    if (this.reqForm.invalid || !detail || !etag || this.busy()) return;

    const raw = this.reqForm.getRawValue();
    const body = {
      kind: raw.kind,
      text: raw.text.trim(),
      isRequired: raw.isRequired,
      minYears: raw.minYears === '' ? null : Number(raw.minYears),
    };

    this.busy.set(true);
    this.error.set(null);
    const editId = this.editingReqId();
    const call = editId
      ? this.api.updateRequirement(this.orgId, detail.job.id, editId, body, etag)
      : this.api.addRequirement(this.orgId, detail.job.id, body, etag);

    call.subscribe({
      next: (res) => {
        this.jobEtag.set(res.etag);
        const requirements = editId
          ? detail.requirements.map((r) => (r.id === editId ? res.data : r))
          : [...detail.requirements, res.data];
        this.selectedDetail.set({ ...detail, requirements });
        this.cancelEditRequirement();
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected deleteRequirement(reqId: string): void {
    const detail = this.selectedDetail();
    const etag = this.jobEtag();
    if (!detail || !etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);

    this.api.deleteRequirement(this.orgId, detail.job.id, reqId, etag).subscribe({
      next: (res) => {
        if (res.etag) this.jobEtag.set(res.etag);
        this.selectedDetail.set({
          ...detail,
          requirements: detail.requirements.filter((r) => r.id !== reqId),
        });
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  private loadHistory(jobId: string): void {
    this.api.history(this.orgId, jobId).subscribe({
      next: (res) => this.historyItems.set(res.items),
      error: () => this.historyItems.set([]),
    });
  }

  private populateJobForm(job: RecruiterJob): void {
    this.jobForm.enable();
    this.jobForm.setValue({
      title: job.title,
      description: job.description,
      location: job.location,
      workMode: job.workMode,
      employmentType: job.employmentType,
      seniority: job.seniority,
      salaryMin: job.salaryMin ?? '',
      salaryMax: job.salaryMax ?? '',
      currency: job.currency ?? '',
      showSalary: job.showSalary,
      closesAt: isoToLocalDatetimeInput(job.closesAt),
    });
    if (job.status === 'Published') {
      // Vaga publicada aceita apenas description e closesAt; campos estruturais ficam travados.
      this.jobForm.controls.workMode.disable();
      this.jobForm.controls.employmentType.disable();
      this.jobForm.controls.seniority.disable();
      this.jobForm.controls.showSalary.disable();
    } else if (job.status === 'Closed' || job.status === 'Archived') {
      this.jobForm.disable();
    }
  }

  private buildJobPayload(): JobWriteRequest {
    const raw = this.jobForm.getRawValue();
    const min = raw.salaryMin === '' ? null : Number(raw.salaryMin);
    const max = raw.salaryMax === '' ? null : Number(raw.salaryMax);
    const closesIso = raw.closesAt ? localDatetimeToIsoWithOffset(raw.closesAt) : null;
    return {
      title: raw.title.trim(),
      description: raw.description.trim(),
      location: raw.location.trim(),
      workMode: raw.workMode,
      employmentType: raw.employmentType,
      seniority: raw.seniority,
      salaryMin: min,
      salaryMax: max,
      currency: min !== null || max !== null ? raw.currency.trim().toUpperCase() : null,
      showSalary: raw.showSalary,
      closesAt: closesIso,
    };
  }

  private handleError(err: unknown): void {
    this.error.set(recruiterErrorMessage(err));
    this.fieldErrors.set(normalizeFieldErrors(err));
    this.staleEtag.set(isPreconditionError(err));
    this.busy.set(false);
  }
}
