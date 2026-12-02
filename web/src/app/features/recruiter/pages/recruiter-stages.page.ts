import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { JobStage, StageKind } from '../../../api/recruiter-models';
import { RecruiterPipelineApi } from '../../../api/recruiter-pipeline.api';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterNavComponent } from '../recruiter-nav';
import { CONFIGURABLE_STAGE_KIND_OPTIONS } from '../recruiter-validators';

@Component({
  selector: 'tf-recruiter-stages',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, RecruiterNavComponent],
  template: `
    <tf-recruiter-nav [orgId]="orgId" [jobId]="jobId" />
    <h1>{{ 'recruiter.stages.title' | t }}</h1>
    <p class="tf-muted">{{ 'recruiter.stages.notice' | t }}</p>

    @if (error(); as msg) {
      <tf-alert>
        {{ msg }}
        @if (staleEtag()) {
          <button type="button" class="tf-link" (click)="load()">{{ 'recruiter.common.reload' | t }}</button>
        }
      </tf-alert>
    }
    @if (info(); as msg) {
      <tf-alert kind="info">{{ msg }}</tf-alert>
    }

    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else {
      <ul class="tf-list">
        @for (stage of stages(); track stage.id; let idx = $index; let last = $last) {
          <li>
            <div class="tf-row">
              <strong>{{ stage.order }}. {{ stage.name }}</strong>
              <span>({{ stage.kind }})</span>
              <span>· {{ 'recruiter.stages.count' | t: { count: stage.applicationCount } }}</span>
              <span>· {{ stage.visibleToCandidate ? ('recruiter.stages.visible' | t) : 'Interna' }}</span>
            </div>
            <div class="tf-row">
              <button type="button" (click)="moveOrder(idx, -1)" [disabled]="busy() || idx === 0">
                {{ 'recruiter.stages.moveUp' | t }}
              </button>
              <button type="button" (click)="moveOrder(idx, 1)" [disabled]="busy() || last">
                {{ 'recruiter.stages.moveDown' | t }}
              </button>
              <button type="button" class="tf-link" (click)="startEdit(stage)" [disabled]="busy()">
                {{ 'recruiter.common.edit' | t }}
              </button>
              @if (stage.kind !== 'Application' && stage.kind !== 'Offer' && stage.kind !== 'Hired') {
                <button type="button" class="tf-link" (click)="remove(stage.id)" [disabled]="busy()">
                  {{ 'recruiter.common.delete' | t }}
                </button>
              }
            </div>
          </li>
        }
      </ul>

      @if (editingId(); as id) {
        <form class="tf-rec-box" [formGroup]="editForm" (ngSubmit)="saveEdit(id)" novalidate>
          <h2>{{ 'recruiter.common.edit' | t }}</h2>
          <tf-field
            [label]="'recruiter.stages.name' | t"
            [control]="editForm.controls.name"
            [serverErrors]="fieldErrors()['name'] ?? []"
            forId="stage-edit-name"
          >
            <input id="stage-edit-name" type="text" maxlength="60" formControlName="name" />
          </tf-field>
          <div class="tf-row">
            <label>
              <input type="checkbox" formControlName="visibleToCandidate" />
              {{ 'recruiter.stages.visible' | t }}
            </label>
          </div>
          <div class="tf-row">
            <button type="submit" [disabled]="busy()">{{ 'recruiter.common.save' | t }}</button>
            <button type="button" class="tf-link" (click)="editingId.set(null)">
              {{ 'recruiter.common.cancel' | t }}
            </button>
          </div>
        </form>
      }

      <form class="tf-rec-box" [formGroup]="addForm" (ngSubmit)="addStage()" novalidate>
        <h2>{{ 'recruiter.stages.addTitle' | t }}</h2>
        <tf-field
          [label]="'recruiter.stages.name' | t"
          [control]="addForm.controls.name"
          [serverErrors]="fieldErrors()['name'] ?? []"
          forId="stage-add-name"
        >
          <input id="stage-add-name" type="text" maxlength="60" formControlName="name" />
        </tf-field>
        <div class="tf-row">
          <tf-field [label]="'recruiter.stages.kind' | t" [control]="addForm.controls.kind" forId="stage-add-kind">
            <select id="stage-add-kind" formControlName="kind">
              @for (o of kindOptions; track o.value) {
                <option [value]="o.value">{{ o.label }}</option>
              }
            </select>
          </tf-field>
          <tf-field [label]="'recruiter.stages.position' | t" [control]="addForm.controls.position" forId="stage-add-pos">
            <input id="stage-add-pos" type="number" min="2" max="12" formControlName="position" />
          </tf-field>
        </div>
        <div class="tf-row">
          <label>
            <input type="checkbox" formControlName="visibleToCandidate" />
            {{ 'recruiter.stages.visible' | t }}
          </label>
        </div>
        <button type="submit" [disabled]="busy()">{{ 'recruiter.common.create' | t }}</button>
      </form>
    }
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-top: var(--space-4); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    select { display: block; width: 100%; max-width: 28rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
    input[type='checkbox'] { display: inline; width: auto; margin-right: var(--space-2); }
  `,
})
export class RecruiterStagesPage {
  private readonly api = inject(RecruiterPipelineApi);
  private readonly route = inject(ActivatedRoute);
  private readonly fb = inject(FormBuilder);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly jobId = this.route.snapshot.paramMap.get('jobId') ?? '';
  protected readonly kindOptions = CONFIGURABLE_STAGE_KIND_OPTIONS;

  protected readonly stages = signal<JobStage[]>([]);
  protected readonly etag = signal<string | null>(null);
  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly editingId = signal<string | null>(null);

  protected readonly addForm = this.fb.nonNullable.group({
    name: ['', [Validators.required, Validators.maxLength(60)]],
    kind: ['Custom' as StageKind, [Validators.required]],
    visibleToCandidate: [true],
    position: [2, [Validators.required, Validators.min(1), Validators.max(12)]],
  });

  protected readonly editForm = this.fb.nonNullable.group({
    name: ['', [Validators.required, Validators.maxLength(60)]],
    visibleToCandidate: [true],
  });

  constructor() {
    this.load();
  }

  protected load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.staleEtag.set(false);
    this.api.listStages(this.orgId, this.jobId).subscribe({
      next: (res) => {
        this.stages.set(res.data);
        this.etag.set(res.etag);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loading.set(false);
      },
    });
  }

  protected addStage(): void {
    this.addForm.markAllAsTouched();
    const etag = this.etag();
    if (this.addForm.invalid || !etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    const raw = this.addForm.getRawValue();

    this.api
      .addStage(
        this.orgId,
        this.jobId,
        {
          name: raw.name.trim(),
          kind: raw.kind,
          visibleToCandidate: raw.visibleToCandidate,
          position: Number(raw.position),
        },
        etag,
      )
      .subscribe({
        next: (res) => {
          this.etag.set(res.etag);
          this.addForm.reset({ name: '', kind: 'Custom', visibleToCandidate: true, position: 2 });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.load();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected startEdit(stage: JobStage): void {
    this.editingId.set(stage.id);
    this.editForm.setValue({ name: stage.name, visibleToCandidate: stage.visibleToCandidate });
  }

  protected saveEdit(stageId: string): void {
    this.editForm.markAllAsTouched();
    const etag = this.etag();
    if (this.editForm.invalid || !etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    const raw = this.editForm.getRawValue();

    this.api
      .updateStage(
        this.orgId,
        this.jobId,
        stageId,
        { name: raw.name.trim(), visibleToCandidate: raw.visibleToCandidate },
        etag,
      )
      .subscribe({
        next: (res) => {
          this.etag.set(res.etag);
          this.stages.update((list) => list.map((s) => (s.id === stageId ? res.data : s)));
          this.editingId.set(null);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected remove(stageId: string): void {
    const etag = this.etag();
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.removeStage(this.orgId, this.jobId, stageId, etag).subscribe({
      next: (res) => {
        if (res.etag) this.etag.set(res.etag);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.load();
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected moveOrder(index: number, delta: -1 | 1): void {
    const etag = this.etag();
    const list = [...this.stages()];
    const target = index + delta;
    if (!etag || this.busy() || target < 0 || target >= list.length) return;
    const [moved] = list.splice(index, 1);
    list.splice(target, 0, moved);
    this.busy.set(true);
    this.error.set(null);

    this.api
      .reorderStages(
        this.orgId,
        this.jobId,
        list.map((s) => s.id),
        etag,
      )
      .subscribe({
        next: (res) => {
          this.etag.set(res.etag);
          this.stages.set(res.data);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  private handleError(err: unknown): void {
    this.error.set(recruiterErrorMessage(err));
    this.fieldErrors.set(normalizeFieldErrors(err));
    this.staleEtag.set(isPreconditionError(err));
    this.busy.set(false);
  }
}
