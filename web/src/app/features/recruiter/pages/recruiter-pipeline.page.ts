import { DatePipe } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormBuilder, FormControl, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { RecruiterApplicationsApi } from '../../../api/recruiter-applications.api';
import {
  ApplicationStatus,
  KanbanBoard,
  MoveReasonCode,
  PipelineCard,
  PipelineSort,
  RejectionReasonCode,
  ReopenReasonCode,
} from '../../../api/recruiter-models';
import { RecruiterPipelineApi } from '../../../api/recruiter-pipeline.api';
import { OrgContext } from '../../../core/auth/org-context';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterNavComponent } from '../recruiter-nav';
import {
  APPLICATION_STATUS_OPTIONS,
  MOVE_REASON_OPTIONS,
  REJECTION_REASON_OPTIONS,
  REOPEN_REASON_OPTIONS,
} from '../recruiter-validators';

type PipelineActionMode = 'move' | 'reject' | 'hire' | 'reopen';

/**
 * Kanban por vaga.
 * Regra de dominio estrita (M5): ordenacao APENAS por data de candidatura ou entrada na etapa.
 * Nenhum ranking, score ou ordenacao automatica e exibido ou enviado ao backend.
 * Todas as acoes sao operaveis por teclado via botoes e formulario acessivel.
 */
@Component({
  selector: 'tf-recruiter-pipeline',
  imports: [DatePipe, ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent, FieldComponent, RecruiterNavComponent],
  template: `
    <tf-recruiter-nav [orgId]="orgId" [jobId]="jobId" />
    <h1>{{ 'recruiter.pipeline.title' | t }}</h1>
    <p class="tf-muted">{{ 'recruiter.pipeline.notice' | t }}</p>

    <div class="tf-row">
      <label for="pl-status">{{ 'recruiter.pipeline.status' | t }}</label>
      <select id="pl-status" [formControl]="statusControl" (change)="load(1)">
        @for (o of statusOptions; track o.value) {
          <option [value]="o.value">{{ o.label }}</option>
        }
      </select>

      <label for="pl-sort">{{ 'recruiter.pipeline.sort' | t }}</label>
      <select id="pl-sort" [formControl]="sortControl" (change)="load(1)">
        <option value="stageEnteredAt">{{ 'recruiter.pipeline.sortStageEntered' | t }}</option>
        <option value="appliedAt">{{ 'recruiter.pipeline.sortApplied' | t }}</option>
      </select>

      <button type="button" class="tf-link" (click)="load(board()?.page ?? 1)" [disabled]="loading()">
        {{ 'recruiter.common.reload' | t }}
      </button>
    </div>

    @if (error(); as msg) {
      <tf-alert>
        {{ msg }}
        @if (staleEtag()) {
          <button type="button" class="tf-link" (click)="load(board()?.page ?? 1)">
            {{ 'recruiter.common.reload' | t }}
          </button>
        }
      </tf-alert>
    }
    @if (info(); as msg) {
      <tf-alert kind="info">{{ msg }}</tf-alert>
    }

    @if (activeCard(); as target) {
      <section class="tf-rec-box" aria-labelledby="pl-action-heading">
        <div class="tf-row">
          <h2 id="pl-action-heading">
            {{ 'recruiter.pipeline.actions' | t }}: {{ target.card.fullName || target.card.applicationId }}
          </h2>
          <button type="button" class="tf-link" (click)="closeAction()">
            {{ 'recruiter.common.close' | t }}
          </button>
        </div>

        <div class="tf-row">
          @if (target.card.status === 'Active') {
            <button type="button" (click)="setMode('move')" [disabled]="busy()">
              {{ 'recruiter.pipeline.move' | t }}
            </button>
            <button type="button" (click)="setMode('reject')" [disabled]="busy()">
              {{ 'recruiter.pipeline.reject' | t }}
            </button>
            @if (isAdmin()) {
              <button type="button" (click)="setMode('hire')" [disabled]="busy()">
                {{ 'recruiter.pipeline.hire' | t }}
              </button>
            }
          }
          @if (target.card.status === 'Rejected' && isAdmin()) {
            <button type="button" (click)="setMode('reopen')" [disabled]="busy()">
              {{ 'recruiter.pipeline.reopen' | t }}
            </button>
          }
        </div>

        <form [formGroup]="actionForm" (ngSubmit)="submitAction()" novalidate>
          @if (actionMode() === 'move') {
            <tf-field
              [label]="'recruiter.pipeline.targetStage' | t"
              [control]="actionForm.controls.targetStageId"
              [serverErrors]="fieldErrors()['targetStageId'] ?? []"
              forId="pl-target-stage"
            >
              <select id="pl-target-stage" formControlName="targetStageId">
                @for (col of board()?.stages ?? []; track col.id) {
                  @if (col.kind !== 'Hired') {
                    <option [value]="col.id">{{ col.order }}. {{ col.name }}</option>
                  }
                }
              </select>
            </tf-field>
            <tf-field [label]="'recruiter.pipeline.reasonCode' | t" [control]="actionForm.controls.moveReason" forId="pl-move-reason">
              <select id="pl-move-reason" formControlName="moveReason">
                <option value="">{{ 'recruiter.common.optional' | t }}</option>
                @for (r of moveReasons; track r.value) {
                  <option [value]="r.value">{{ r.label }}</option>
                }
              </select>
            </tf-field>
          }

          @if (actionMode() === 'reject') {
            <tf-field
              [label]="'recruiter.pipeline.reasonCode' | t"
              [control]="actionForm.controls.rejectReason"
              [serverErrors]="fieldErrors()['reasonCode'] ?? []"
              forId="pl-reject-reason"
            >
              <select id="pl-reject-reason" formControlName="rejectReason">
                @for (r of rejectionReasons; track r.value) {
                  <option [value]="r.value">{{ r.label }}</option>
                }
              </select>
            </tf-field>
          }

          @if (actionMode() === 'reopen') {
            <tf-field
              [label]="'recruiter.pipeline.reasonCode' | t"
              [control]="actionForm.controls.reopenReason"
              [serverErrors]="fieldErrors()['reasonCode'] ?? []"
              forId="pl-reopen-reason"
            >
              <select id="pl-reopen-reason" formControlName="reopenReason">
                @for (r of reopenReasons; track r.value) {
                  <option [value]="r.value">{{ r.label }}</option>
                }
              </select>
            </tf-field>
          }

          @if (actionMode() !== 'hire') {
            <tf-field
              [label]="'recruiter.pipeline.note' | t"
              [control]="actionForm.controls.note"
              [serverErrors]="fieldErrors()['note'] ?? []"
              forId="pl-action-note"
            >
              <textarea id="pl-action-note" rows="2" maxlength="500" formControlName="note"></textarea>
            </tf-field>
          }

          <button type="submit" [disabled]="busy()">
            {{ 'recruiter.pipeline.confirmAction' | t }}
          </button>
        </form>
      </section>
    }

    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (board(); as kanban) {
      <div class="tf-kanban" role="region" aria-label="Colunas do pipeline">
        @for (col of kanban.stages; track col.id) {
          <section class="tf-kanban__col" [attr.aria-label]="col.name">
            <header class="tf-kanban__header">
              <h2>{{ col.name }}</h2>
              <span class="tf-muted">{{ col.count }}{{ col.countCapped ? '+' : '' }}</span>
            </header>

            @if (col.cards.length === 0) {
              <p class="tf-muted">{{ 'recruiter.pipeline.emptyColumn' | t }}</p>
            } @else {
              <ul class="tf-kanban__list">
                @for (card of col.cards; track card.applicationId) {
                  <li class="tf-kanban__card">
                    <strong>{{ card.fullName || 'Candidato' }}</strong>
                    @if (card.headline) {
                      <span class="tf-muted">{{ card.headline }}</span>
                    }
                    @if (card.city || card.state) {
                      <span class="tf-muted">{{ card.city }} {{ card.state }}</span>
                    }
                    <span class="tf-muted">{{ card.stageEnteredAt | date: 'short' }}</span>
                    <div class="tf-row">
                      <a [routerLink]="['/org', orgId, 'vagas', jobId, 'candidaturas', card.applicationId]">
                        {{ 'recruiter.pipeline.viewDetail' | t }}
                      </a>
                      @if (card.status === 'Active' || (card.status === 'Rejected' && isAdmin())) {
                        <button type="button" class="tf-link" (click)="openAction(card, col.id)" [disabled]="busy()">
                          {{ 'recruiter.pipeline.actions' | t }}
                        </button>
                      }
                    </div>
                  </li>
                }
              </ul>
            }
          </section>
        }
      </div>

      <nav aria-label="Paginacao do pipeline" class="tf-row">
        <button type="button" (click)="load(kanban.page - 1)" [disabled]="kanban.page <= 1">
          {{ 'common.previous' | t }}
        </button>
        <span>{{ 'recruiter.common.page' | t: { page: kanban.page } }}</span>
        <button type="button" (click)="load(kanban.page + 1)" [disabled]="!hasMorePages()">
          {{ 'common.next' | t }}
        </button>
      </nav>
    }
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-bottom: var(--space-4); background: var(--color-surface-alt); }
    .tf-kanban { display: grid; grid-template-columns: repeat(auto-fit, minmax(15rem, 1fr)); gap: var(--space-3); margin-bottom: var(--space-4); }
    .tf-kanban__col { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-3); background: var(--color-surface-alt); }
    .tf-kanban__header { display: flex; justify-content: space-between; align-items: baseline; margin-bottom: var(--space-2); }
    .tf-kanban__header h2 { font-size: var(--font-size-base); margin: 0; }
    .tf-kanban__list { list-style: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: var(--space-2); }
    .tf-kanban__card { background: var(--color-bg); border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-3); display: flex; flex-direction: column; gap: var(--space-1); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    select, textarea { display: block; width: 100%; max-width: 28rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
  `,
})
export class RecruiterPipelinePage {
  private readonly pipelineApi = inject(RecruiterPipelineApi);
  private readonly appsApi = inject(RecruiterApplicationsApi);
  private readonly orgContext = inject(OrgContext);
  private readonly route = inject(ActivatedRoute);
  private readonly fb = inject(FormBuilder);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly jobId = this.route.snapshot.paramMap.get('jobId') ?? '';

  protected readonly statusOptions = APPLICATION_STATUS_OPTIONS;
  protected readonly moveReasons = MOVE_REASON_OPTIONS;
  protected readonly rejectionReasons = REJECTION_REASON_OPTIONS;
  protected readonly reopenReasons = REOPEN_REASON_OPTIONS;

  protected readonly statusControl = new FormControl<ApplicationStatus>('Active', { nonNullable: true });
  protected readonly sortControl = new FormControl<PipelineSort>('stageEnteredAt', { nonNullable: true });

  protected readonly board = signal<KanbanBoard | null>(null);
  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly isAdmin = signal(false);

  protected readonly activeCard = signal<{ card: PipelineCard; currentStageId: string; etag: string } | null>(null);
  protected readonly actionMode = signal<PipelineActionMode>('move');

  protected readonly actionForm = this.fb.nonNullable.group({
    targetStageId: [''],
    moveReason: ['' as MoveReasonCode | ''],
    rejectReason: ['RequirementsNotMet' as RejectionReasonCode],
    reopenReason: ['Reconsidered' as ReopenReasonCode],
    note: ['', [Validators.maxLength(500)]],
  });

  constructor() {
    this.load(1);
    void this.orgContext.roleIn(this.orgId).then((role) => this.isAdmin.set(role === 'OrganizationAdmin'));
  }

  protected hasMorePages(): boolean {
    return this.board()?.stages.some((s) => s.hasMore) ?? false;
  }

  protected load(page: number): void {
    this.loading.set(true);
    this.error.set(null);
    this.staleEtag.set(false);
    this.pipelineApi
      .kanban(this.orgId, this.jobId, {
        status: this.statusControl.value,
        sort: this.sortControl.value,
        page,
        pageSize: 20,
      })
      .subscribe({
        next: (data) => {
          this.board.set(data);
          this.loading.set(false);
        },
        error: (err: unknown) => {
          this.error.set(recruiterErrorMessage(err));
          this.loading.set(false);
        },
      });
  }

  protected openAction(card: PipelineCard, currentStageId: string): void {
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    this.fieldErrors.set({});
    // Leitura do detalhe para obter o ETag exato da candidatura antes de qualquer mutacao.
    this.appsApi.get(this.orgId, this.jobId, card.applicationId).subscribe({
      next: (res) => {
        if (!res.etag) {
          this.error.set(t('error.precondition_required'));
          this.busy.set(false);
          return;
        }
        const defaultTarget =
          this.board()?.stages.find((s) => s.id !== currentStageId && s.kind !== 'Hired')?.id ?? currentStageId;
        this.activeCard.set({ card, currentStageId, etag: res.etag });
        this.actionMode.set(card.status === 'Rejected' ? 'reopen' : 'move');
        this.actionForm.reset({
          targetStageId: defaultTarget,
          moveReason: '',
          rejectReason: 'RequirementsNotMet',
          reopenReason: 'Reconsidered',
          note: '',
        });
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected closeAction(): void {
    this.activeCard.set(null);
  }

  protected setMode(mode: PipelineActionMode): void {
    this.actionMode.set(mode);
    this.error.set(null);
  }

  protected submitAction(): void {
    const active = this.activeCard();
    if (!active || this.busy()) return;
    this.actionForm.markAllAsTouched();
    if (this.actionForm.invalid) return;

    const raw = this.actionForm.getRawValue();
    const mode = this.actionMode();
    this.busy.set(true);
    this.error.set(null);
    this.fieldErrors.set({});

    const call =
      mode === 'move'
        ? this.pipelineApi.move(
            this.orgId,
            this.jobId,
            active.card.applicationId,
            {
              targetStageId: raw.targetStageId,
              reasonCode: raw.moveReason || null,
              note: raw.note,
            },
            active.etag,
          )
        : mode === 'reject'
          ? this.pipelineApi.reject(
              this.orgId,
              this.jobId,
              active.card.applicationId,
              { reasonCode: raw.rejectReason, note: raw.note },
              active.etag,
            )
          : mode === 'hire'
            ? this.pipelineApi.hire(this.orgId, this.jobId, active.card.applicationId, active.etag)
            : this.pipelineApi.reopen(
                this.orgId,
                this.jobId,
                active.card.applicationId,
                { reasonCode: raw.reopenReason, note: raw.note },
                active.etag,
              );

    call.subscribe({
      next: () => {
        this.activeCard.set(null);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.load(this.board()?.page ?? 1);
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
