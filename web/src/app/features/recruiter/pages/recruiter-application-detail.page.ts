import { DatePipe } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormArray, FormBuilder, FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { RecruiterApplicationsApi } from '../../../api/recruiter-applications.api';
import {
  ApplicationNoteItem,
  AssignmentDetail,
  AssignmentSummary,
  EvaluationListResponse,
  JobStage,
  MoveReasonCode,
  NoteVisibility,
  QuestionnaireVersionSummary,
  Recommendation,
  RecruiterApplicationDetail,
  RejectionReasonCode,
  ReopenReasonCode,
} from '../../../api/recruiter-models';
import { RecruiterPipelineApi } from '../../../api/recruiter-pipeline.api';
import { RecruiterQuestionnairesApi } from '../../../api/recruiter-questionnaires.api';
import { OrgContext } from '../../../core/auth/org-context';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterInterviewsPanelComponent } from '../recruiter-interviews-panel';
import { RecruiterNavComponent } from '../recruiter-nav';
import {
  MOVE_REASON_OPTIONS,
  RECOMMENDATION_OPTIONS,
  REJECTION_REASON_OPTIONS,
  REOPEN_REASON_OPTIONS,
  safeHttpUrl,
} from '../recruiter-validators';

type CriterionFormGroup = FormGroup<{
  criterion: FormControl<string>;
  score: FormControl<number>;
}>;

@Component({
  selector: 'tf-recruiter-application-detail',
  imports: [
    DatePipe,
    ReactiveFormsModule,
    RouterLink,
    TranslatePipe,
    AlertComponent,
    FieldComponent,
    RecruiterNavComponent,
    RecruiterInterviewsPanelComponent,
  ],
  template: `
    <tf-recruiter-nav [orgId]="orgId" [jobId]="jobId" />
    <div class="tf-row">
      <h1>{{ 'recruiter.app.title' | t }}</h1>
      <a [routerLink]="['/org', orgId, 'vagas', jobId, 'pipeline']">{{ 'recruiter.app.backToPipeline' | t }}</a>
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
    } @else if (detail(); as app) {
      <!-- Core & Status -->
      <section class="tf-rec-box" aria-labelledby="app-core-heading">
        <h2 id="app-core-heading">{{ 'recruiter.app.core' | t }}</h2>
        <p>
          <strong>{{ app.core.fullName || 'Candidato' }}</strong>
          @if (app.core.headline) {
            <span> · {{ app.core.headline }}</span>
          }
        </p>
        <p class="tf-muted">
          Vaga: {{ app.jobTitle }} · Status: <strong>{{ app.status }}</strong>
          @if (app.currentStage; as st) {
            · Etapa: <strong>{{ st.name }}</strong>
          }
          · Candidatou-se em {{ app.appliedAt | date: 'short' }}
        </p>
        @if (app.core.city || app.core.state || app.core.country) {
          <p class="tf-muted">Local: {{ app.core.city }} {{ app.core.state }} {{ app.core.country }}</p>
        }
        @if (app.coverLetter) {
          <h3>{{ 'recruiter.app.coverLetter' | t }}</h3>
          <p class="tf-prewrap">{{ app.coverLetter }}</p>
        }
      </section>

      <!-- RevealTo: Contact -->
      <section class="tf-rec-box" aria-labelledby="app-contact-heading">
        <h2 id="app-contact-heading">{{ 'recruiter.app.contact' | t }}</h2>
        @if (app.contact; as contact) {
          @if (contact.email) {
            <p>E-mail: {{ contact.email }}</p>
          }
          @if (contact.phone) {
            <p>Telefone: {{ contact.phone }}</p>
          }
        } @else {
          <p class="tf-muted">{{ 'recruiter.app.contactHidden' | t }}</p>
        }
      </section>

      <!-- RevealTo: Details -->
      <section class="tf-rec-box" aria-labelledby="app-details-heading">
        <h2 id="app-details-heading">{{ 'recruiter.app.details' | t }}</h2>
        @if (app.details; as details) {
          @if (details.summary) {
            <p class="tf-prewrap">{{ details.summary }}</p>
          }
          @if (details.skills?.length) {
            <p>
              <strong>Competencias:</strong>
              @for (s of details.skills; track $index; let last = $last) {
                {{ skillLabel(s) }}@if (!last) {, }
              }
            </p>
          }
          @if (details.workExperiences?.length) {
            <h3>Experiencia</h3>
            <ul class="tf-list">
              @for (w of details.workExperiences; track $index) {
                <li>{{ w.title }} — {{ w.company }} {{ w.location }}</li>
              }
            </ul>
          }
          @if (details.educations?.length) {
            <h3>Formacao</h3>
            <ul class="tf-list">
              @for (ed of details.educations; track $index) {
                <li>{{ ed.degree }} — {{ ed.institution }} {{ ed.fieldOfStudy }}</li>
              }
            </ul>
          }
          @if (details.links?.length) {
            <h3>Links</h3>
            <ul class="tf-list">
              @for (lnk of details.links; track $index) {
                @if (safeUrl(lnk.url); as href) {
                  <li>
                    <a [href]="href" target="_blank" rel="noopener noreferrer nofollow">{{ lnk.type || href }}</a>
                  </li>
                }
              }
            </ul>
          }
        } @else {
          <p class="tf-muted">{{ 'recruiter.app.detailsHidden' | t }}</p>
        }
      </section>

      <!-- Resume download -->
      <section class="tf-rec-box" aria-labelledby="app-resume-heading">
        <h2 id="app-resume-heading">{{ 'recruiter.app.resume' | t }}</h2>
        <p class="tf-muted">
          {{ app.resume.contentType }} · {{ app.resume.sizeBytes }} bytes · SHA-256: {{ app.resume.sha256.slice(0, 12) }}…
        </p>
        @if (app.resume.downloadable) {
          <button type="button" (click)="downloadResume()" [disabled]="busy()">
            {{ 'recruiter.app.resumeDownload' | t }}
          </button>
        } @else {
          <p class="tf-muted">{{ 'recruiter.app.resumeUnavailable' | t }}</p>
        }
      </section>

      <!-- Pipeline actions -->
      <section class="tf-rec-box" aria-labelledby="app-actions-heading">
        <h2 id="app-actions-heading">{{ 'recruiter.app.actions' | t }}</h2>
        @if (app.status === 'Active') {
          <form class="tf-row" [formGroup]="moveForm" (ngSubmit)="submitMove()" novalidate>
            <label for="det-target-stage">{{ 'recruiter.pipeline.targetStage' | t }}</label>
            <select id="det-target-stage" formControlName="targetStageId">
              @for (st of stages(); track st.id) {
                @if (st.kind !== 'Hired') {
                  <option [value]="st.id">{{ st.order }}. {{ st.name }}</option>
                }
              }
            </select>
            <select aria-label="Motivo de movimentacao" formControlName="reasonCode">
              <option value="">{{ 'recruiter.common.optional' | t }}</option>
              @for (r of moveReasons; track r.value) {
                <option [value]="r.value">{{ r.label }}</option>
              }
            </select>
            <input type="text" maxlength="500" aria-label="Observacao de movimentacao" placeholder="Observacao (opcional)" formControlName="note" />
            <button type="submit" [disabled]="busy()">{{ 'recruiter.pipeline.move' | t }}</button>
          </form>

          <form class="tf-row" [formGroup]="rejectForm" (ngSubmit)="submitReject()" novalidate>
            <label for="det-reject-reason">{{ 'recruiter.pipeline.reject' | t }}</label>
            <select id="det-reject-reason" formControlName="reasonCode">
              @for (r of rejectionReasons; track r.value) {
                <option [value]="r.value">{{ r.label }}</option>
              }
            </select>
            <input type="text" maxlength="500" aria-label="Observacao de rejeicao" placeholder="Observacao (opcional)" formControlName="note" />
            <button type="submit" [disabled]="busy()">{{ 'recruiter.pipeline.reject' | t }}</button>
          </form>

          @if (isAdmin()) {
            <button type="button" (click)="submitHire()" [disabled]="busy()">
              {{ 'recruiter.pipeline.hire' | t }}
            </button>
          }
        } @else if (app.status === 'Rejected' && isAdmin()) {
          <form class="tf-row" [formGroup]="reopenForm" (ngSubmit)="submitReopen()" novalidate>
            <label for="det-reopen-reason">{{ 'recruiter.pipeline.reopen' | t }}</label>
            <select id="det-reopen-reason" formControlName="reasonCode">
              @for (r of reopenReasons; track r.value) {
                <option [value]="r.value">{{ r.label }}</option>
              }
            </select>
            <input type="text" maxlength="500" aria-label="Observacao de reabertura" placeholder="Observacao (opcional)" formControlName="note" />
            <button type="submit" [disabled]="busy()">{{ 'recruiter.pipeline.reopen' | t }}</button>
          </form>
        }
      </section>

      <!-- Notes (Author / Team) -->
      <section class="tf-rec-box" aria-labelledby="app-notes-heading">
        <h2 id="app-notes-heading">{{ 'recruiter.notes.title' | t }}</h2>
        <p class="tf-muted">{{ 'recruiter.notes.notice' | t }}</p>
        @if (notes().length === 0) {
          <p>{{ 'recruiter.notes.empty' | t }}</p>
        } @else {
          <ul class="tf-list">
            @for (n of notes(); track n.id) {
              <li>
                <div class="tf-row">
                  <strong>{{ n.visibility === 'Team' ? ('recruiter.notes.visibility.Team' | t) : ('recruiter.notes.visibility.Author' | t) }}</strong>
                  <span class="tf-muted">
                    {{ n.author.displayName || 'Membro' }} · {{ n.updatedAt | date: 'short' }}
                  </span>
                </div>
                <p class="tf-prewrap">{{ n.text }}</p>
                @if (n.isMine && noteEtag(n.id)) {
                  <div class="tf-row">
                    <button type="button" class="tf-link" (click)="startEditNote(n)" [disabled]="busy()">
                      {{ 'recruiter.common.edit' | t }}
                    </button>
                    <button type="button" class="tf-link" (click)="deleteNote(n.id)" [disabled]="busy()">
                      {{ 'recruiter.common.delete' | t }}
                    </button>
                  </div>
                }
              </li>
            }
          </ul>
        }

        <form [formGroup]="noteForm" (ngSubmit)="submitNote()" novalidate>
          <tf-field
            [label]="'recruiter.notes.text' | t"
            [control]="noteForm.controls.text"
            [serverErrors]="fieldErrors()['text'] ?? []"
            forId="note-text"
          >
            <textarea id="note-text" rows="3" maxlength="2000" formControlName="text"></textarea>
          </tf-field>
          <tf-field [label]="'recruiter.notes.visibility' | t" [control]="noteForm.controls.visibility" forId="note-vis">
            <select id="note-vis" formControlName="visibility">
              <option value="Author" [disabled]="editingNoteOriginalVisibility() === 'Team'">
                {{ 'recruiter.notes.visibility.Author' | t }}
              </option>
              <option value="Team">{{ 'recruiter.notes.visibility.Team' | t }}</option>
            </select>
          </tf-field>
          <div class="tf-row">
            <button type="submit" [disabled]="busy()">
              {{ editingNoteId() ? ('recruiter.common.save' | t) : ('recruiter.notes.add' | t) }}
            </button>
            @if (editingNoteId()) {
              <button type="button" class="tf-link" (click)="cancelEditNote()">
                {{ 'recruiter.common.cancel' | t }}
              </button>
            }
          </div>
        </form>
      </section>

      <!-- Evaluations (anti-anchoring) -->
      <section class="tf-rec-box" aria-labelledby="app-eval-heading">
        <h2 id="app-eval-heading">{{ 'recruiter.eval.title' | t }}</h2>
        <tf-alert kind="info">{{ 'recruiter.eval.antiAnchoring' | t }}</tf-alert>

        @if (evaluations(); as evals) {
          @if (evals.summary.length > 0) {
            <h3>{{ 'recruiter.eval.summary' | t }}</h3>
            <ul class="tf-list">
              @for (s of evals.summary; track s.stageId) {
                <li>
                  <strong>{{ s.stageName || s.stageId }}</strong>:
                  Forte sim {{ s.counts.strongYes }} · Sim {{ s.counts.yes }} · Nao {{ s.counts.no }} · Forte nao {{ s.counts.strongNo }}
                </li>
              }
            </ul>
          }

          @if (evals.items.length === 0) {
            <p>{{ 'recruiter.eval.empty' | t }}</p>
          } @else {
            <ul class="tf-list">
              @for (ev of evals.items; track ev.id) {
                <li>
                  <div class="tf-row">
                    <strong>{{ ev.stageName || ev.stageId }}</strong>
                    <span>· {{ ev.recommendation }}</span>
                    <span class="tf-muted">· {{ ev.evaluator.displayName || 'Avaliador' }} · {{ ev.updatedAt | date: 'short' }}</span>
                  </div>
                  @if (ev.criteriaScores.length > 0) {
                    <p class="tf-muted">
                      @for (c of ev.criteriaScores; track c.criterion; let last = $last) {
                        {{ c.criterion }}: {{ c.score }}/5@if (!last) { · }
                      }
                    </p>
                  }
                  @if (ev.comment) {
                    <p class="tf-prewrap">{{ ev.comment }}</p>
                  }
                </li>
              }
            </ul>
          }
        }

        <form [formGroup]="evalForm" (ngSubmit)="submitEvaluation()" novalidate>
          <div class="tf-row">
            <tf-field [label]="'recruiter.eval.stage' | t" [control]="evalForm.controls.stageId" forId="eval-stage">
              <select id="eval-stage" formControlName="stageId">
                @for (st of stages(); track st.id) {
                  <option [value]="st.id">{{ st.order }}. {{ st.name }}</option>
                }
              </select>
            </tf-field>
            <tf-field [label]="'recruiter.eval.recommendation' | t" [control]="evalForm.controls.recommendation" forId="eval-rec">
              <select id="eval-rec" formControlName="recommendation">
                @for (r of recommendationOptions; track r.value) {
                  <option [value]="r.value">{{ r.label }}</option>
                }
              </select>
            </tf-field>
          </div>

          <div formArrayName="criteriaScores">
            <h3>{{ 'recruiter.eval.criteria' | t }}</h3>
            @for (ctrl of criteriaControls.controls; track $index; let idx = $index) {
              <div class="tf-row" [formGroupName]="idx">
                <input
                  type="text"
                  maxlength="60"
                  [attr.aria-label]="'recruiter.eval.criterionName' | t"
                  placeholder="Criterio"
                  formControlName="criterion"
                />
                <input
                  type="number"
                  min="1"
                  max="5"
                  [attr.aria-label]="'recruiter.eval.criterionScore' | t"
                  formControlName="score"
                />
                <button type="button" class="tf-link" (click)="removeCriterion(idx)">
                  {{ 'recruiter.common.delete' | t }}
                </button>
              </div>
            }
            @if (criteriaControls.length < 10) {
              <button type="button" class="tf-link" (click)="addCriterion()">
                {{ 'recruiter.eval.addCriterion' | t }}
              </button>
            }
          </div>

          <tf-field
            [label]="'recruiter.eval.comment' | t"
            [control]="evalForm.controls.comment"
            [serverErrors]="fieldErrors()['comment'] ?? []"
            forId="eval-comment"
          >
            <textarea id="eval-comment" rows="3" maxlength="2000" formControlName="comment"></textarea>
          </tf-field>
          <button type="submit" [disabled]="busy()">{{ 'recruiter.eval.submit' | t }}</button>
        </form>
      </section>

      <!-- Assessments (M6) -->
      <section class="tf-rec-box" aria-labelledby="app-assess-heading">
        <h2 id="app-assess-heading">{{ 'recruiter.assess.title' | t }}</h2>
        @if (assessments().length === 0) {
          <p>{{ 'recruiter.assess.empty' | t }}</p>
        } @else {
          <ul class="tf-list">
            @for (a of assessments(); track a.id) {
              <li>
                <div class="tf-row">
                  <strong>{{ a.title }} (v{{ a.versionNumber }})</strong>
                  <span>· {{ a.status }} · Prazo: {{ a.dueAt | date: 'short' }}</span>
                  <button type="button" class="tf-link" (click)="openAssessment(a.id)" [disabled]="busy()">
                    {{ 'recruiter.assess.viewResult' | t }}
                  </button>
                  @if (a.status === 'Pending' || a.status === 'InProgress') {
                    <button type="button" class="tf-link" (click)="cancelAssessment(a.id)" [disabled]="busy()">
                      {{ 'recruiter.assess.cancelAssignment' | t }}
                    </button>
                  }
                </div>
              </li>
            }
          </ul>
        }

        @if (selectedAssessment(); as det) {
          <div class="tf-rec-sub">
            <h3>{{ det.assignment.title }} (v{{ det.assignment.versionNumber }}) — {{ det.assignment.status }}</h3>
            @if (det.reveal === 'PendingOwnEvaluation') {
              <tf-alert kind="info">{{ 'recruiter.assess.reveal.PendingOwnEvaluation' | t }}</tf-alert>
            } @else if (det.reveal === 'NotSubmitted') {
              <p class="tf-muted">{{ 'recruiter.assess.reveal.NotSubmitted' | t }}</p>
            } @else if (det.reveal === 'Hidden') {
              <p class="tf-muted">{{ 'recruiter.assess.reveal.Hidden' | t }}</p>
            } @else {
              @if (det.result && det.result.objectiveScore !== null && det.result.objectiveMax !== null) {
                <p>
                  <strong>{{ 'recruiter.assess.objectiveScore' | t: { score: det.result.objectiveScore, max: det.result.objectiveMax } }}</strong>
                </p>
              }
              <ul class="tf-list">
                @for (ans of det.answers ?? []; track ans.questionId) {
                  <li>
                    <strong>{{ ans.order }}. {{ ans.prompt }}</strong>
                    @if (ans.selectedOptions.length > 0) {
                      <span>Opcoes: {{ ans.selectedOptions.join(', ') }}</span>
                    }
                    @if (ans.text) {
                      <span class="tf-prewrap">{{ ans.text }}</span>
                    }
                  </li>
                }
              </ul>
            }
          </div>
        }

        <form class="tf-row" [formGroup]="assignForm" (ngSubmit)="submitAssign()" novalidate>
          <label for="assess-ver">{{ 'recruiter.assess.version' | t }}</label>
          <select id="assess-ver" formControlName="versionId">
            <option value="">--</option>
            @for (v of publishedVersions(); track v.id) {
              <option [value]="v.id">{{ v.title }} (v{{ v.number }})</option>
            }
          </select>
          <label for="assess-due">{{ 'recruiter.assess.dueInDays' | t }}</label>
          <input id="assess-due" type="number" min="1" max="30" formControlName="dueInDays" />
          <button type="submit" [disabled]="busy()">{{ 'recruiter.assess.assign' | t }}</button>
        </form>
      </section>

      <!-- Interviews (M7) -->
      <tf-recruiter-interviews-panel [orgId]="orgId" [jobId]="jobId" [applicationId]="applicationId" />

      <!-- Movements -->
      <section class="tf-rec-box" aria-labelledby="app-mov-heading">
        <h2 id="app-mov-heading">{{ 'recruiter.app.movements' | t }}</h2>
        @if (app.movements.length === 0) {
          <p>{{ 'recruiter.common.none' | t }}</p>
        } @else {
          <ul class="tf-list">
            @for (m of app.movements; track $index) {
              <li>
                <span>
                  {{ m.at | date: 'short' }} · {{ m.fromStageName || '-' }} → {{ m.toStageName || '-' }}
                  ({{ m.fromStatus }} → {{ m.toStatus }})
                  @if (m.reasonCode) {
                    · {{ m.reasonCode }}
                  }
                  @if (m.actor?.displayName) {
                    · {{ m.actor?.displayName }}
                  }
                </span>
                @if (m.note) {
                  <span class="tf-muted tf-prewrap">{{ m.note }}</span>
                }
              </li>
            }
          </ul>
        }
      </section>
    }
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-bottom: var(--space-4); }
    .tf-rec-sub { margin-top: var(--space-3); padding: var(--space-3); background: var(--color-surface-alt); border-radius: var(--radius-md); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    select, textarea { display: block; width: 100%; max-width: 28rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
  `,
})
export class RecruiterApplicationDetailPage {
  private readonly appsApi = inject(RecruiterApplicationsApi);
  private readonly pipelineApi = inject(RecruiterPipelineApi);
  private readonly qApi = inject(RecruiterQuestionnairesApi);
  private readonly orgContext = inject(OrgContext);
  private readonly route = inject(ActivatedRoute);
  private readonly fb = inject(FormBuilder);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly jobId = this.route.snapshot.paramMap.get('jobId') ?? '';
  protected readonly applicationId = this.route.snapshot.paramMap.get('applicationId') ?? '';

  protected readonly moveReasons = MOVE_REASON_OPTIONS;
  protected readonly rejectionReasons = REJECTION_REASON_OPTIONS;
  protected readonly reopenReasons = REOPEN_REASON_OPTIONS;
  protected readonly recommendationOptions = RECOMMENDATION_OPTIONS;

  protected readonly detail = signal<RecruiterApplicationDetail | null>(null);
  protected readonly appEtag = signal<string | null>(null);
  protected readonly stages = signal<JobStage[]>([]);
  protected readonly notes = signal<ApplicationNoteItem[]>([]);
  protected readonly evaluations = signal<EvaluationListResponse | null>(null);
  protected readonly assessments = signal<AssignmentSummary[]>([]);
  protected readonly selectedAssessment = signal<AssignmentDetail | null>(null);
  protected readonly publishedVersions = signal<QuestionnaireVersionSummary[]>([]);

  protected readonly loading = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly isAdmin = signal(false);

  protected readonly editingNoteId = signal<string | null>(null);
  protected readonly editingNoteOriginalVisibility = signal<NoteVisibility | null>(null);
  private readonly noteEtags = new Map<string, string>();
  private readonly assessmentEtags = new Map<string, string>();

  protected readonly moveForm = this.fb.nonNullable.group({
    targetStageId: ['', [Validators.required]],
    reasonCode: ['' as MoveReasonCode | ''],
    note: ['', [Validators.maxLength(500)]],
  });

  protected readonly rejectForm = this.fb.nonNullable.group({
    reasonCode: ['RequirementsNotMet' as RejectionReasonCode, [Validators.required]],
    note: ['', [Validators.maxLength(500)]],
  });

  protected readonly reopenForm = this.fb.nonNullable.group({
    reasonCode: ['Reconsidered' as ReopenReasonCode, [Validators.required]],
    note: ['', [Validators.maxLength(500)]],
  });

  protected readonly noteForm = this.fb.nonNullable.group({
    text: ['', [Validators.required, Validators.maxLength(2000)]],
    visibility: ['Author' as NoteVisibility, [Validators.required]],
  });

  protected readonly evalForm = this.fb.nonNullable.group({
    stageId: ['', [Validators.required]],
    recommendation: ['Yes' as Recommendation, [Validators.required]],
    comment: ['', [Validators.maxLength(2000)]],
    criteriaScores: this.fb.array<CriterionFormGroup>([]),
  });

  protected readonly assignForm = this.fb.nonNullable.group({
    versionId: ['', [Validators.required]],
    dueInDays: [7, [Validators.required, Validators.min(1), Validators.max(30)]],
  });

  get criteriaControls(): FormArray<CriterionFormGroup> {
    return this.evalForm.controls.criteriaScores;
  }

  constructor() {
    this.loadAll();
    void this.orgContext.roleIn(this.orgId).then((role) => this.isAdmin.set(role === 'OrganizationAdmin'));
  }

  protected safeUrl(url: string | null | undefined): string | null {
    return safeHttpUrl(url);
  }

  protected skillLabel(item: string | { name?: string }): string {
    return typeof item === 'string' ? item : (item.name ?? '');
  }

  protected noteEtag(noteId: string): string | undefined {
    return this.noteEtags.get(noteId);
  }

  protected loadAll(): void {
    this.loading.set(true);
    this.error.set(null);
    this.staleEtag.set(false);

    this.appsApi.get(this.orgId, this.jobId, this.applicationId).subscribe({
      next: (res) => {
        this.detail.set(res.data);
        this.appEtag.set(res.etag);
        if (res.data.currentStage) {
          this.evalForm.patchValue({ stageId: res.data.currentStage.id });
        }
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.error.set(recruiterErrorMessage(err));
        this.loading.set(false);
      },
    });

    this.pipelineApi.listStages(this.orgId, this.jobId).subscribe({
      next: (res) => {
        this.stages.set(res.data);
        const firstNonHired = res.data.find((s) => s.kind !== 'Hired');
        if (firstNonHired && !this.moveForm.controls.targetStageId.value) {
          this.moveForm.patchValue({ targetStageId: firstNonHired.id });
        }
        if (res.data.length > 0 && !this.evalForm.controls.stageId.value) {
          this.evalForm.patchValue({ stageId: res.data[0].id });
        }
      },
      error: () => {
        /* Etapa opcional na tela de erro principal */
      },
    });

    this.loadFeedback();
    this.loadAssessments();
    this.loadPublishedQuestionnaires();
  }

  protected downloadResume(): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.appsApi.downloadResume(this.orgId, this.jobId, this.applicationId).subscribe({
      next: ({ blob, filename }) => {
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = filename;
        a.click();
        URL.revokeObjectURL(url);
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected submitMove(): void {
    const etag = this.appEtag();
    if (this.moveForm.invalid || !etag || this.busy()) return;
    const raw = this.moveForm.getRawValue();
    this.busy.set(true);
    this.error.set(null);
    this.pipelineApi
      .move(
        this.orgId,
        this.jobId,
        this.applicationId,
        { targetStageId: raw.targetStageId, reasonCode: raw.reasonCode || null, note: raw.note },
        etag,
      )
      .subscribe({
        next: () => {
          this.moveForm.patchValue({ note: '', reasonCode: '' });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadAll();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected submitReject(): void {
    const etag = this.appEtag();
    if (this.rejectForm.invalid || !etag || this.busy()) return;
    const raw = this.rejectForm.getRawValue();
    this.busy.set(true);
    this.error.set(null);
    this.pipelineApi
      .reject(
        this.orgId,
        this.jobId,
        this.applicationId,
        { reasonCode: raw.reasonCode, note: raw.note },
        etag,
      )
      .subscribe({
        next: () => {
          this.rejectForm.patchValue({ note: '' });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadAll();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected submitHire(): void {
    const etag = this.appEtag();
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.pipelineApi.hire(this.orgId, this.jobId, this.applicationId, etag).subscribe({
      next: () => {
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.loadAll();
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected submitReopen(): void {
    const etag = this.appEtag();
    if (this.reopenForm.invalid || !etag || this.busy()) return;
    const raw = this.reopenForm.getRawValue();
    this.busy.set(true);
    this.error.set(null);
    this.pipelineApi
      .reopen(
        this.orgId,
        this.jobId,
        this.applicationId,
        { reasonCode: raw.reasonCode, note: raw.note },
        etag,
      )
      .subscribe({
        next: () => {
          this.reopenForm.patchValue({ note: '' });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadAll();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected startEditNote(note: ApplicationNoteItem): void {
    this.editingNoteId.set(note.id);
    this.editingNoteOriginalVisibility.set(note.visibility);
    this.noteForm.setValue({ text: note.text, visibility: note.visibility });
  }

  protected cancelEditNote(): void {
    this.editingNoteId.set(null);
    this.editingNoteOriginalVisibility.set(null);
    this.noteForm.reset({ text: '', visibility: 'Author' });
  }

  protected submitNote(): void {
    this.noteForm.markAllAsTouched();
    if (this.noteForm.invalid || this.busy()) return;
    const raw = this.noteForm.getRawValue();
    const editId = this.editingNoteId();
    this.busy.set(true);
    this.error.set(null);

    if (editId) {
      const etag = this.noteEtags.get(editId);
      if (!etag) {
        this.error.set(t('recruiter.notes.etagMissing'));
        this.busy.set(false);
        return;
      }
      this.appsApi
        .updateNote(this.orgId, this.jobId, this.applicationId, editId, { text: raw.text.trim(), visibility: raw.visibility }, etag)
        .subscribe({
          next: (res) => {
            if (res.etag) this.noteEtags.set(res.data.id, res.etag);
            this.cancelEditNote();
            this.info.set(t('recruiter.common.saved'));
            this.busy.set(false);
            this.loadFeedback();
          },
          error: (err: unknown) => this.handleError(err),
        });
      return;
    }

    this.appsApi
      .createNote(this.orgId, this.jobId, this.applicationId, { text: raw.text.trim(), visibility: raw.visibility })
      .subscribe({
        next: (res) => {
          if (res.etag) this.noteEtags.set(res.data.id, res.etag);
          this.noteForm.reset({ text: '', visibility: 'Author' });
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadFeedback();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected deleteNote(noteId: string): void {
    const etag = this.noteEtags.get(noteId);
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.appsApi.deleteNote(this.orgId, this.jobId, this.applicationId, noteId, etag).subscribe({
      next: () => {
        this.noteEtags.delete(noteId);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.loadFeedback();
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected addCriterion(): void {
    if (this.criteriaControls.length >= 10) return;
    this.criteriaControls.push(
      this.fb.nonNullable.group({
        criterion: ['', [Validators.required, Validators.maxLength(60)]],
        score: [3, [Validators.required, Validators.min(1), Validators.max(5)]],
      }),
    );
  }

  protected removeCriterion(idx: number): void {
    this.criteriaControls.removeAt(idx);
  }

  protected submitEvaluation(): void {
    this.evalForm.markAllAsTouched();
    if (this.evalForm.invalid || this.busy()) return;
    const raw = this.evalForm.getRawValue();
    this.busy.set(true);
    this.error.set(null);
    this.appsApi
      .createEvaluation(this.orgId, this.jobId, this.applicationId, {
        stageId: raw.stageId,
        recommendation: raw.recommendation,
        criteriaScores: raw.criteriaScores.map((c) => ({ criterion: c.criterion.trim(), score: Number(c.score) })),
        comment: raw.comment.trim() || null,
      })
      .subscribe({
        next: () => {
          this.evalForm.patchValue({ comment: '' });
          this.criteriaControls.clear();
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadFeedback();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected submitAssign(): void {
    this.assignForm.markAllAsTouched();
    if (this.assignForm.invalid || this.busy()) return;
    const raw = this.assignForm.getRawValue();
    this.busy.set(true);
    this.error.set(null);
    this.qApi
      .assignAssessment(this.orgId, this.jobId, this.applicationId, {
        versionId: raw.versionId,
        dueInDays: Number(raw.dueInDays),
      })
      .subscribe({
        next: (res) => {
          if (res.etag) this.assessmentEtags.set(res.data.id, res.etag);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadAssessments();
        },
        error: (err: unknown) => this.handleError(err),
      });
  }

  protected openAssessment(assignmentId: string): void {
    this.busy.set(true);
    this.error.set(null);
    this.qApi.getAssessment(this.orgId, this.jobId, this.applicationId, assignmentId).subscribe({
      next: (res) => {
        if (res.etag) this.assessmentEtags.set(assignmentId, res.etag);
        this.selectedAssessment.set(res.data);
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected cancelAssessment(assignmentId: string): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    const run = (etag: string) => {
      this.qApi.cancelAssessment(this.orgId, this.jobId, this.applicationId, assignmentId, etag).subscribe({
        next: (res) => {
          if (res.etag) this.assessmentEtags.set(assignmentId, res.etag);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadAssessments();
        },
        error: (err: unknown) => this.handleError(err),
      });
    };
    const cached = this.assessmentEtags.get(assignmentId);
    if (cached) {
      run(cached);
      return;
    }
    this.qApi.getAssessment(this.orgId, this.jobId, this.applicationId, assignmentId).subscribe({
      next: (res) => {
        if (!res.etag) {
          this.error.set(t('error.precondition_required'));
          this.busy.set(false);
          return;
        }
        this.assessmentEtags.set(assignmentId, res.etag);
        run(res.etag);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  private loadFeedback(): void {
    this.appsApi.listNotes(this.orgId, this.jobId, this.applicationId).subscribe({
      next: (list) => this.notes.set(list),
      error: () => this.notes.set([]),
    });
    this.appsApi.listEvaluations(this.orgId, this.jobId, this.applicationId).subscribe({
      next: (res) => this.evaluations.set(res),
      error: () => this.evaluations.set(null),
    });
  }

  private loadAssessments(): void {
    this.qApi.listAssessments(this.orgId, this.jobId, this.applicationId).subscribe({
      next: (list) => this.assessments.set(list),
      error: () => this.assessments.set([]),
    });
  }

  private loadPublishedQuestionnaires(): void {
    this.qApi.list(this.orgId, { page: 1, pageSize: 50 }).subscribe({
      next: (page) => {
        const published: QuestionnaireVersionSummary[] = [];
        for (const item of page.items) {
          this.qApi.get(this.orgId, item.id).subscribe({
            next: (detail) => {
              for (const v of detail.versions) {
                if (v.status === 'Published') published.push(v);
              }
              this.publishedVersions.set([...published]);
            },
            error: () => {
              /* ignora questionario inacessivel por conflito de interesse */
            },
          });
        }
      },
      error: () => this.publishedVersions.set([]),
    });
  }

  private handleError(err: unknown): void {
    this.error.set(recruiterErrorMessage(err));
    this.fieldErrors.set(normalizeFieldErrors(err));
    this.staleEtag.set(isPreconditionError(err));
    this.busy.set(false);
  }
}
