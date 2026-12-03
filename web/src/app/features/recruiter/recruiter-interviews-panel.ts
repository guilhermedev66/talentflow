import { DatePipe } from '@angular/common';
import { Component, effect, inject, input, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { RecruiterInterviewsApi } from '../../api/recruiter-interviews.api';
import { InterviewMode, InterviewerItem, RecruiterInterviewView } from '../../api/recruiter-models';
import { TranslatePipe, t } from '../../core/i18n/i18n';
import { AlertComponent } from '../../shared/ui/alert';
import { FieldComponent } from '../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from './recruiter-errors';
import {
  INTERVIEW_MODE_OPTIONS,
  INTERVIEW_STATUS_LABELS,
  httpsMeetingUrlValidator,
  isoToLocalDatetimeInput,
  localDatetimeToIsoWithOffset,
  safeHttpsUrl,
} from './recruiter-validators';

/**
 * Painel reutilizavel de entrevistas de uma candidatura (agendar, remarcar, cancelar, concluir com If-Match).
 * Utilizado tanto no detalhe da candidatura quanto no hub /org/:orgId/entrevistas.
 */
@Component({
  selector: 'tf-recruiter-interviews-panel',
  imports: [DatePipe, ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent],
  template: `
    <section class="tf-rec-box" aria-labelledby="rec-interviews-heading">
      <div class="tf-row">
        <h2 id="rec-interviews-heading">{{ 'recruiter.iv.title' | t }}</h2>
        <button type="button" class="tf-link" (click)="loadAll()" [disabled]="loading()">
          {{ 'recruiter.common.reload' | t }}
        </button>
      </div>

      @if (error(); as msg) {
        <tf-alert>
          {{ msg }}
          @if (staleEtag()) {
            <button type="button" class="tf-link" (click)="loadAll()">{{ 'recruiter.common.reload' | t }}</button>
          }
        </tf-alert>
      }
      @if (info(); as msg) {
        <tf-alert kind="info">{{ msg }}</tf-alert>
      }

      @if (loading()) {
        <p aria-live="polite">{{ 'common.loading' | t }}</p>
      } @else if (interviews().length === 0) {
        <p>{{ 'recruiter.iv.empty' | t }}</p>
      } @else {
        <ul class="tf-list">
          @for (iv of interviews(); track iv.id) {
            <li>
              <div class="tf-row">
                <strong>{{ statusLabel(iv.status) }}</strong>
                <span>{{ iv.startsAt | date: 'short' }} – {{ iv.endsAt | date: 'shortTime' }} ({{ iv.durationMinutes }} min)</span>
                <span>· {{ iv.mode }}</span>
              </div>
              @if (safeUrl(iv.meetingUrl); as url) {
                <p>
                  Link:
                  <a [href]="url" target="_blank" rel="noopener noreferrer nofollow">{{ url }}</a>
                </p>
              }
              @if (iv.location) {
                <p>Local: {{ iv.location }}</p>
              }
              @if (iv.participants.length > 0) {
                <p class="tf-muted">
                  Participantes:
                  @for (p of iv.participants; track p.userId; let last = $last) {
                    {{ p.displayName }} ({{ p.role }})@if (!last) {, }
                  }
                </p>
              }
              @if (iv.status === 'Proposed' || iv.status === 'Confirmed') {
                <div class="tf-row">
                  <button type="button" (click)="startReschedule(iv)" [disabled]="busy()">
                    {{ 'recruiter.iv.reschedule' | t }}
                  </button>
                  <button type="button" (click)="complete(iv.id)" [disabled]="busy()">
                    {{ 'recruiter.iv.complete' | t }}
                  </button>
                  <button type="button" (click)="cancel(iv.id)" [disabled]="busy()">
                    {{ 'recruiter.iv.cancel' | t }}
                  </button>
                </div>
              }
            </li>
          }
        </ul>
      }

      @if (reschedulingId(); as editId) {
        <form class="tf-rec-subform" [formGroup]="rescheduleForm" (ngSubmit)="submitReschedule(editId)" novalidate>
          <h3>{{ 'recruiter.iv.reschedule' | t }}</h3>
          <tf-field
            [label]="'recruiter.iv.startsAt' | t"
            [control]="rescheduleForm.controls.startsAt"
            [serverErrors]="fieldErrors()['startsAt'] ?? []"
            forId="iv-resched-start"
          >
            <input id="iv-resched-start" type="datetime-local" formControlName="startsAt" />
          </tf-field>
          <tf-field
            [label]="'recruiter.iv.duration' | t"
            [control]="rescheduleForm.controls.durationMinutes"
            [serverErrors]="fieldErrors()['durationMinutes'] ?? []"
            forId="iv-resched-dur"
          >
            <input id="iv-resched-dur" type="number" min="15" max="240" formControlName="durationMinutes" />
          </tf-field>
          <tf-field [label]="'recruiter.iv.mode' | t" [control]="rescheduleForm.controls.mode" forId="iv-resched-mode">
            <select id="iv-resched-mode" formControlName="mode">
              @for (m of modeOptions; track m.value) {
                <option [value]="m.value">{{ m.label }}</option>
              }
            </select>
          </tf-field>
          @if (rescheduleForm.controls.mode.value === 'Online') {
            <tf-field
              [label]="'recruiter.iv.meetingUrl' | t"
              [control]="rescheduleForm.controls.meetingUrl"
              [serverErrors]="fieldErrors()['meetingUrl'] ?? []"
              forId="iv-resched-url"
            >
              <input id="iv-resched-url" type="url" maxlength="500" formControlName="meetingUrl" />
            </tf-field>
          } @else {
            <tf-field
              [label]="'recruiter.iv.location' | t"
              [control]="rescheduleForm.controls.location"
              [serverErrors]="fieldErrors()['location'] ?? []"
              forId="iv-resched-loc"
            >
              <input id="iv-resched-loc" type="text" maxlength="200" formControlName="location" />
            </tf-field>
          }
          <div class="tf-row">
            <button type="submit" [disabled]="busy()">{{ 'recruiter.common.save' | t }}</button>
            <button type="button" class="tf-link" (click)="reschedulingId.set(null)">
              {{ 'recruiter.common.cancel' | t }}
            </button>
          </div>
        </form>
      }

      <form class="tf-rec-subform" [formGroup]="scheduleForm" (ngSubmit)="submitSchedule()" novalidate>
        <h3>{{ 'recruiter.iv.schedule' | t }}</h3>
        <tf-field
          [label]="'recruiter.iv.startsAt' | t"
          [control]="scheduleForm.controls.startsAt"
          [serverErrors]="fieldErrors()['startsAt'] ?? []"
          forId="iv-start"
        >
          <input id="iv-start" type="datetime-local" formControlName="startsAt" />
        </tf-field>
        <tf-field
          [label]="'recruiter.iv.duration' | t"
          [control]="scheduleForm.controls.durationMinutes"
          [serverErrors]="fieldErrors()['durationMinutes'] ?? []"
          forId="iv-dur"
        >
          <input id="iv-dur" type="number" min="15" max="240" formControlName="durationMinutes" />
        </tf-field>
        <tf-field [label]="'recruiter.iv.mode' | t" [control]="scheduleForm.controls.mode" forId="iv-mode">
          <select id="iv-mode" formControlName="mode">
            @for (m of modeOptions; track m.value) {
              <option [value]="m.value">{{ m.label }}</option>
            }
          </select>
        </tf-field>
        @if (scheduleForm.controls.mode.value === 'Online') {
          <tf-field
            [label]="'recruiter.iv.meetingUrl' | t"
            [control]="scheduleForm.controls.meetingUrl"
            [serverErrors]="fieldErrors()['meetingUrl'] ?? []"
            forId="iv-url"
          >
            <input id="iv-url" type="url" maxlength="500" formControlName="meetingUrl" />
          </tf-field>
        } @else {
          <tf-field
            [label]="'recruiter.iv.location' | t"
            [control]="scheduleForm.controls.location"
            [serverErrors]="fieldErrors()['location'] ?? []"
            forId="iv-loc"
          >
            <input id="iv-loc" type="text" maxlength="200" formControlName="location" />
          </tf-field>
        }
        <tf-field
          [label]="'recruiter.iv.lead' | t"
          [control]="scheduleForm.controls.leadUserId"
          [serverErrors]="fieldErrors()['participants'] ?? []"
          forId="iv-lead"
        >
          <select id="iv-lead" formControlName="leadUserId">
            <option value="">--</option>
            @for (person of interviewers(); track person.userId) {
              <option [value]="person.userId">{{ person.displayName }}</option>
            }
          </select>
        </tf-field>
        <tf-field [label]="'recruiter.iv.panel' | t" [control]="scheduleForm.controls.panelUserId" forId="iv-panel">
          <select id="iv-panel" formControlName="panelUserId">
            <option value="">{{ 'recruiter.common.optional' | t }}</option>
            @for (person of interviewers(); track person.userId) {
              <option [value]="person.userId">{{ person.displayName }}</option>
            }
          </select>
        </tf-field>
        <button type="submit" [disabled]="busy()">{{ 'recruiter.iv.schedule' | t }}</button>
      </form>
    </section>
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-bottom: var(--space-4); }
    .tf-rec-subform { margin-top: var(--space-4); padding-top: var(--space-3); border-top: 1px solid var(--color-border); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    select { display: block; width: 100%; max-width: 28rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
  `,
})
export class RecruiterInterviewsPanelComponent {
  private readonly api = inject(RecruiterInterviewsApi);
  private readonly fb = inject(FormBuilder);

  readonly orgId = input.required<string>();
  readonly jobId = input.required<string>();
  readonly applicationId = input.required<string>();

  protected readonly modeOptions = INTERVIEW_MODE_OPTIONS;
  protected readonly interviews = signal<RecruiterInterviewView[]>([]);
  protected readonly interviewers = signal<InterviewerItem[]>([]);
  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly reschedulingId = signal<string | null>(null);

  private readonly etags = new Map<string, string>();

  protected readonly scheduleForm = this.fb.nonNullable.group({
    startsAt: ['', [Validators.required]],
    durationMinutes: [60, [Validators.required, Validators.min(15), Validators.max(240)]],
    mode: ['Online' as InterviewMode, [Validators.required]],
    meetingUrl: ['', [httpsMeetingUrlValidator, Validators.maxLength(500)]],
    location: ['', [Validators.maxLength(200)]],
    leadUserId: ['', [Validators.required]],
    panelUserId: [''],
  });

  protected readonly rescheduleForm = this.fb.nonNullable.group({
    startsAt: ['', [Validators.required]],
    durationMinutes: [60, [Validators.required, Validators.min(15), Validators.max(240)]],
    mode: ['Online' as InterviewMode, [Validators.required]],
    meetingUrl: ['', [httpsMeetingUrlValidator, Validators.maxLength(500)]],
    location: ['', [Validators.maxLength(200)]],
  });

  constructor() {
    effect(() => {
      const org = this.orgId();
      const job = this.jobId();
      const app = this.applicationId();
      if (org && job && app) {
        this.loadAll();
      }
    });
  }

  protected statusLabel(status: RecruiterInterviewView['status']): string {
    return INTERVIEW_STATUS_LABELS[status];
  }

  protected safeUrl(url: string | null): string | null {
    return safeHttpsUrl(url);
  }

  protected loadAll(): void {
    this.loading.set(true);
    this.error.set(null);
    this.staleEtag.set(false);
    this.reschedulingId.set(null);
    const orgId = this.orgId();
    const jobId = this.jobId();
    const appId = this.applicationId();

    this.api.listInterviewers(orgId).subscribe({
      next: (page) => this.interviewers.set(page.items),
      error: () => {
        /* Lista de entrevistadores opcional para leitura */
      },
    });

    this.api.list(orgId, jobId, appId).subscribe({
      next: (items) => {
        this.interviews.set(items);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loading.set(false);
      },
    });
  }

  protected submitSchedule(): void {
    this.scheduleForm.markAllAsTouched();
    this.error.set(null);
    this.info.set(null);
    this.fieldErrors.set({});
    if (this.scheduleForm.invalid || this.busy()) return;

    const raw = this.scheduleForm.getRawValue();
    const iso = localDatetimeToIsoWithOffset(raw.startsAt);
    if (!iso) {
      this.error.set(t('error.validation'));
      return;
    }

    const participants: { userId: string; role: 'Lead' | 'Panel' }[] = [{ userId: raw.leadUserId, role: 'Lead' }];
    if (raw.panelUserId && raw.panelUserId !== raw.leadUserId) {
      participants.push({ userId: raw.panelUserId, role: 'Panel' });
    }

    this.busy.set(true);
    this.api
      .schedule(this.orgId(), this.jobId(), this.applicationId(), {
        startsAt: iso,
        durationMinutes: Number(raw.durationMinutes),
        mode: raw.mode,
        meetingUrl: raw.mode === 'Online' ? raw.meetingUrl.trim() || null : null,
        location: raw.mode === 'OnSite' ? raw.location.trim() || null : null,
        participants,
      })
      .subscribe({
        next: (res) => {
          if (res.etag) this.etags.set(res.data.id, res.etag);
          this.interviews.update((list) => [...list, res.data]);
          this.scheduleForm.patchValue({ startsAt: '', meetingUrl: '', location: '', panelUserId: '' });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
        },
        error: (err: unknown) => this.handleMutationError(err),
      });
  }

  protected startReschedule(iv: RecruiterInterviewView): void {
    this.error.set(null);
    this.info.set(null);
    this.busy.set(true);
    this.api.get(this.orgId(), this.jobId(), this.applicationId(), iv.id).subscribe({
      next: (res) => {
        if (res.etag) this.etags.set(iv.id, res.etag);
        this.rescheduleForm.setValue({
          startsAt: isoToLocalDatetimeInput(res.data.startsAt),
          durationMinutes: res.data.durationMinutes,
          mode: res.data.mode,
          meetingUrl: res.data.meetingUrl ?? '',
          location: res.data.location ?? '',
        });
        this.reschedulingId.set(iv.id);
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleMutationError(err),
    });
  }

  protected submitReschedule(interviewId: string): void {
    this.rescheduleForm.markAllAsTouched();
    this.error.set(null);
    this.fieldErrors.set({});
    const etag = this.etags.get(interviewId);
    if (this.rescheduleForm.invalid || this.busy() || !etag) return;

    const raw = this.rescheduleForm.getRawValue();
    const iso = localDatetimeToIsoWithOffset(raw.startsAt);
    if (!iso) {
      this.error.set(t('error.validation'));
      return;
    }

    this.busy.set(true);
    this.api
      .reschedule(
        this.orgId(),
        this.jobId(),
        this.applicationId(),
        interviewId,
        {
          startsAt: iso,
          durationMinutes: Number(raw.durationMinutes),
          mode: raw.mode,
          meetingUrl: raw.mode === 'Online' ? raw.meetingUrl.trim() || null : null,
          location: raw.mode === 'OnSite' ? raw.location.trim() || null : null,
        },
        etag,
      )
      .subscribe({
        next: (res) => {
          if (res.etag) this.etags.set(interviewId, res.etag);
          this.interviews.update((list) => list.map((item) => (item.id === interviewId ? res.data : item)));
          this.reschedulingId.set(null);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
        },
        error: (err: unknown) => this.handleMutationError(err),
      });
  }

  protected cancel(interviewId: string): void {
    this.runWithFreshEtag(interviewId, (etag) =>
      this.api.cancel(this.orgId(), this.jobId(), this.applicationId(), interviewId, etag),
    );
  }

  protected complete(interviewId: string): void {
    this.runWithFreshEtag(interviewId, (etag) =>
      this.api.complete(this.orgId(), this.jobId(), this.applicationId(), interviewId, etag),
    );
  }

  private runWithFreshEtag(
    interviewId: string,
    call: (etag: string) => ReturnType<RecruiterInterviewsApi['cancel']>,
  ): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    const cached = this.etags.get(interviewId);
    const run = (etag: string) => {
      call(etag).subscribe({
        next: (res) => {
          if (res.etag) this.etags.set(interviewId, res.etag);
          this.interviews.update((list) => list.map((item) => (item.id === interviewId ? res.data : item)));
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
        },
        error: (err: unknown) => this.handleMutationError(err),
      });
    };

    if (cached) {
      run(cached);
      return;
    }
    this.api.get(this.orgId(), this.jobId(), this.applicationId(), interviewId).subscribe({
      next: (res) => {
        if (!res.etag) {
          this.error.set(t('error.precondition_required'));
          this.busy.set(false);
          return;
        }
        this.etags.set(interviewId, res.etag);
        run(res.etag);
      },
      error: (err: unknown) => this.handleMutationError(err),
    });
  }

  private handleMutationError(err: unknown): void {
    this.error.set(recruiterErrorMessage(err));
    this.fieldErrors.set(normalizeFieldErrors(err));
    this.staleEtag.set(isPreconditionError(err));
    this.busy.set(false);
  }
}
