import { DatePipe } from '@angular/common';
import { Component, inject, signal } from '@angular/core';
import { FormArray, FormBuilder, FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import {
  QuestionKind,
  QuestionnaireDetail,
  QuestionnairePage,
  QuestionnaireQuestionInput,
  QuestionnaireVersionDetail,
} from '../../../api/recruiter-models';
import { RecruiterQuestionnairesApi } from '../../../api/recruiter-questionnaires.api';
import { OrgContext } from '../../../core/auth/org-context';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { isPreconditionError, normalizeFieldErrors, recruiterErrorMessage } from '../recruiter-errors';
import { RecruiterNavComponent } from '../recruiter-nav';
import { QUESTION_KIND_OPTIONS } from '../recruiter-validators';

type OptionFormGroup = FormGroup<{
  text: FormControl<string>;
  isCorrect: FormControl<boolean>;
}>;

type QuestionFormGroup = FormGroup<{
  kind: FormControl<QuestionKind>;
  prompt: FormControl<string>;
  required: FormControl<boolean>;
  points: FormControl<string | number>;
  options: FormArray<OptionFormGroup>;
}>;

@Component({
  selector: 'tf-recruiter-questionnaires',
  imports: [DatePipe, ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, RecruiterNavComponent],
  template: `
    <tf-recruiter-nav [orgId]="orgId" />
    <h1>{{ 'recruiter.q.title' | t }}</h1>

    <div class="tf-row">
      <label>
        <input type="checkbox" [formControl]="includeArchived" (change)="loadList(1)" />
        {{ 'recruiter.q.includeArchived' | t }}
      </label>
      <button type="button" (click)="openCreate()">{{ 'recruiter.q.new' | t }}</button>
    </div>

    @if (error(); as msg) {
      <tf-alert>
        {{ msg }}
        @if (staleEtag() && selectedVersion(); as v) {
          <button type="button" class="tf-link" (click)="openVersion(v.questionnaireId, v.id)">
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
    } @else if (listPage(); as page) {
      @if (page.items.length === 0) {
        <p>{{ 'recruiter.q.empty' | t }}</p>
      } @else {
        <ul class="tf-list">
          @for (q of page.items; track q.id) {
            <li>
              <div class="tf-row">
                <strong>{{ q.title }}</strong>
                <span class="tf-muted">
                  · {{ q.versionCount }} versao(oes)
                  @if (q.latestStatus) {
                    · Ultima: v{{ q.latestVersion }} ({{ q.latestStatus }})
                  }
                  @if (q.archivedAt) {
                    · Arquivado
                  }
                </span>
                <button type="button" class="tf-link" (click)="openQuestionnaire(q.id)">
                  {{ 'recruiter.common.open' | t }}
                </button>
              </div>
            </li>
          }
        </ul>
        <nav aria-label="Paginacao de questionarios" class="tf-row">
          <button type="button" (click)="loadList(page.page - 1)" [disabled]="page.page <= 1">
            {{ 'common.previous' | t }}
          </button>
          <span>{{ 'recruiter.common.page' | t: { page: page.page } }}</span>
          <button type="button" (click)="loadList(page.page + 1)" [disabled]="!page.hasMore">
            {{ 'common.next' | t }}
          </button>
        </nav>
      }
    }

    @if (selectedDetail(); as qd) {
      <section class="tf-rec-box" aria-labelledby="q-detail-heading">
        <div class="tf-row">
          <h2 id="q-detail-heading">{{ qd.title }}</h2>
          @if (!qd.archivedAt) {
            <button type="button" (click)="createDraft(qd.id, null)" [disabled]="busy()">
              {{ 'recruiter.q.newDraft' | t }}
            </button>
            @if (isAdmin()) {
              <button type="button" class="tf-link" (click)="archiveQuestionnaire(qd.id)" [disabled]="busy()">
                {{ 'recruiter.q.archive' | t }}
              </button>
            }
          }
        </div>
        <h3>{{ 'recruiter.q.versions' | t }}</h3>
        <ul class="tf-list">
          @for (v of qd.versions; track v.id) {
            <li>
              <div class="tf-row">
                <strong>v{{ v.number }} — {{ v.title }}</strong>
                <span>({{ v.status }})</span>
                @if (v.timeLimitMinutes) {
                  <span class="tf-muted">· {{ v.timeLimitMinutes }} min</span>
                }
                @if (v.publishedAt) {
                  <span class="tf-muted">· Publicada em {{ v.publishedAt | date: 'short' }}</span>
                }
                <button type="button" class="tf-link" (click)="openVersion(qd.id, v.id)" [disabled]="busy()">
                  {{ 'recruiter.common.open' | t }}
                </button>
                @if (!qd.archivedAt) {
                  <button type="button" class="tf-link" (click)="createDraft(qd.id, v.id)" [disabled]="busy()">
                    {{ 'recruiter.q.cloneDraft' | t }}
                  </button>
                }
              </div>
            </li>
          }
        </ul>
      </section>
    }

    @if (creating() || selectedVersion()) {
      <section class="tf-rec-box" aria-labelledby="q-editor-heading">
        <div class="tf-row">
          <h2 id="q-editor-heading">
            @if (creating()) {
              {{ 'recruiter.q.new' | t }}
            } @else if (selectedVersion(); as ver) {
              v{{ ver.number }} — {{ ver.title }} ({{ ver.status }})
            }
          </h2>
          <button type="button" class="tf-link" (click)="closeEditor()">
            {{ 'recruiter.common.close' | t }}
          </button>
        </div>

        <form [formGroup]="versionForm" (ngSubmit)="saveVersion()" novalidate>
          <tf-field
            [label]="'recruiter.q.field.title' | t"
            [control]="versionForm.controls.title"
            [serverErrors]="fieldErrors()['title'] ?? []"
            forId="q-title"
          >
            <input id="q-title" type="text" maxlength="120" formControlName="title" [readonly]="!isEditableDraft()" />
          </tf-field>

          <tf-field
            [label]="'recruiter.q.field.timeLimit' | t"
            [control]="versionForm.controls.timeLimitMinutes"
            [serverErrors]="fieldErrors()['timeLimitMinutes'] ?? []"
            forId="q-limit"
          >
            <input id="q-limit" type="number" min="5" max="240" formControlName="timeLimitMinutes" [readonly]="!isEditableDraft()" />
          </tf-field>

          <div formArrayName="questions">
            <h3>{{ 'recruiter.q.questions' | t }}</h3>
            @for (qCtrl of questionsArray.controls; track $index; let qIdx = $index) {
              <fieldset class="tf-rec-q" [formGroupName]="qIdx">
                <legend>Questao {{ qIdx + 1 }}</legend>
                <div class="tf-row">
                  <label [attr.for]="'q-kind-' + qIdx">{{ 'recruiter.q.questionKind' | t }}</label>
                  <select [id]="'q-kind-' + qIdx" formControlName="kind" (change)="onKindChanged(qIdx)">
                    @for (k of kindOptions; track k.value) {
                      <option [value]="k.value">{{ k.label }}</option>
                    }
                  </select>
                  <label>
                    <input type="checkbox" formControlName="required" />
                    {{ 'recruiter.q.questionRequired' | t }}
                  </label>
                  @if (isObjective(qCtrl.controls.kind.value)) {
                    <label [attr.for]="'q-pts-' + qIdx">{{ 'recruiter.q.questionPoints' | t }}</label>
                    <input [id]="'q-pts-' + qIdx" type="number" min="1" max="100" formControlName="points" />
                  }
                  @if (isEditableDraft()) {
                    <button type="button" class="tf-link" (click)="removeQuestion(qIdx)">
                      {{ 'recruiter.common.delete' | t }}
                    </button>
                  }
                </div>

                <tf-field [label]="'recruiter.q.questionPrompt' | t" [control]="qCtrl.controls.prompt" [forId]="'q-prompt-' + qIdx">
                  <textarea [id]="'q-prompt-' + qIdx" rows="2" maxlength="1000" formControlName="prompt" [readonly]="!isEditableDraft()"></textarea>
                </tf-field>

                @if (isObjective(qCtrl.controls.kind.value)) {
                  <div formArrayName="options">
                    <p class="tf-muted">{{ 'recruiter.q.options' | t }}</p>
                    @for (oCtrl of qCtrl.controls.options.controls; track $index; let oIdx = $index) {
                      <div class="tf-row" [formGroupName]="oIdx">
                        <input
                          type="text"
                          maxlength="200"
                          [attr.aria-label]="'recruiter.q.optionText' | t"
                          placeholder="Opcao"
                          formControlName="text"
                          [readonly]="!isEditableDraft()"
                        />
                        <label>
                          <input type="checkbox" formControlName="isCorrect" />
                          {{ 'recruiter.q.optionCorrect' | t }}
                        </label>
                        @if (isEditableDraft()) {
                          <button type="button" class="tf-link" (click)="removeOption(qIdx, oIdx)">
                            {{ 'recruiter.common.delete' | t }}
                          </button>
                        }
                      </div>
                    }
                    @if (isEditableDraft() && qCtrl.controls.options.length < 10) {
                      <button type="button" class="tf-link" (click)="addOption(qIdx)">
                        {{ 'recruiter.q.addOption' | t }}
                      </button>
                    }
                  </div>
                }
              </fieldset>
            }

            @if (isEditableDraft() && questionsArray.length < 50) {
              <button type="button" class="tf-link" (click)="addQuestion()">
                {{ 'recruiter.q.addQuestion' | t }}
              </button>
            }
          </div>

          <div class="tf-row tf-rec-actions">
            @if (isEditableDraft()) {
              <button type="submit" [disabled]="busy()">
                {{ creating() ? ('recruiter.common.create' | t) : ('recruiter.q.saveDraft' | t) }}
              </button>
            }
            @if (!creating() && selectedVersion(); as ver) {
              @if (ver.status === 'Draft') {
                <button type="button" class="tf-link" (click)="discardDraft(ver)" [disabled]="busy()">
                  {{ 'recruiter.q.discardDraft' | t }}
                </button>
                @if (isAdmin()) {
                  <button type="button" (click)="publishVersion(ver)" [disabled]="busy()">
                    {{ 'recruiter.q.publish' | t }}
                  </button>
                }
              } @else if (ver.status === 'Published' && isAdmin()) {
                <button type="button" (click)="retireVersion(ver)" [disabled]="busy()">
                  {{ 'recruiter.q.retire' | t }}
                </button>
              }
            }
          </div>
        </form>
      </section>
    }
  `,
  styles: `
    .tf-rec-box { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-4); margin-top: var(--space-4); }
    .tf-rec-q { border: 1px solid var(--color-border); border-radius: var(--radius-md); padding: var(--space-3); margin-bottom: var(--space-3); }
    .tf-rec-actions { margin-top: var(--space-4); }
    .tf-muted { color: var(--color-text-muted); font-size: var(--font-size-sm); }
    select, textarea { display: block; width: 100%; max-width: 36rem; padding: var(--space-2) var(--space-3); border: 1px solid var(--color-border); border-radius: var(--radius-md); font: inherit; background: var(--color-bg); color: var(--color-text); }
    input[type='checkbox'] { display: inline; width: auto; margin-right: var(--space-2); }
  `,
})
export class RecruiterQuestionnairesPage {
  private readonly api = inject(RecruiterQuestionnairesApi);
  private readonly orgContext = inject(OrgContext);
  private readonly route = inject(ActivatedRoute);
  private readonly fb = inject(FormBuilder);

  protected readonly orgId = this.route.snapshot.paramMap.get('orgId') ?? '';
  protected readonly kindOptions = QUESTION_KIND_OPTIONS;
  protected readonly includeArchived = new FormControl(false, { nonNullable: true });

  protected readonly listPage = signal<QuestionnairePage | null>(null);
  protected readonly selectedDetail = signal<QuestionnaireDetail | null>(null);
  protected readonly selectedVersion = signal<QuestionnaireVersionDetail | null>(null);
  protected readonly versionEtag = signal<string | null>(null);
  protected readonly creating = signal(false);

  protected readonly loadingList = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly staleEtag = signal(false);
  protected readonly fieldErrors = signal<Record<string, readonly string[]>>({});
  protected readonly isAdmin = signal(false);

  protected readonly versionForm = this.fb.nonNullable.group({
    title: ['', [Validators.required, Validators.maxLength(120)]],
    timeLimitMinutes: ['' as string | number],
    questions: this.fb.array<QuestionFormGroup>([]),
  });

  get questionsArray(): FormArray<QuestionFormGroup> {
    return this.versionForm.controls.questions;
  }

  constructor() {
    this.loadList(1);
    void this.orgContext.roleIn(this.orgId).then((role) => this.isAdmin.set(role === 'OrganizationAdmin'));
  }

  protected isEditableDraft(): boolean {
    return this.creating() || this.selectedVersion()?.status === 'Draft';
  }

  protected isObjective(kind: QuestionKind): boolean {
    return kind === 'SingleChoice' || kind === 'MultiChoice';
  }

  protected loadList(page: number): void {
    this.loadingList.set(true);
    this.error.set(null);
    this.api.list(this.orgId, { includeArchived: this.includeArchived.value, page, pageSize: 20 }).subscribe({
      next: (res) => {
        this.listPage.set(res);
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
    this.selectedVersion.set(null);
    this.versionEtag.set(null);
    this.error.set(null);
    this.info.set(null);
    this.versionForm.enable();
    this.versionForm.reset({ title: '', timeLimitMinutes: '' });
    this.questionsArray.clear();
    this.addQuestion();
  }

  protected closeEditor(): void {
    this.creating.set(false);
    this.selectedVersion.set(null);
    this.versionEtag.set(null);
  }

  protected openQuestionnaire(questionnaireId: string): void {
    this.busy.set(true);
    this.error.set(null);
    this.api.get(this.orgId, questionnaireId).subscribe({
      next: (detail) => {
        this.selectedDetail.set(detail);
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected createDraft(questionnaireId: string, copyFromVersionId: string | null): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.createDraft(this.orgId, questionnaireId, copyFromVersionId).subscribe({
      next: (res) => {
        this.creating.set(false);
        this.loadVersionIntoForm(res.data, res.etag);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openQuestionnaire(questionnaireId);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected openVersion(questionnaireId: string, versionId: string): void {
    this.busy.set(true);
    this.error.set(null);
    this.staleEtag.set(false);
    this.api.getVersion(this.orgId, questionnaireId, versionId).subscribe({
      next: (res) => {
        this.creating.set(false);
        this.loadVersionIntoForm(res.data, res.etag);
        this.busy.set(false);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected addQuestion(): void {
    const q = this.fb.nonNullable.group({
      kind: ['SingleChoice' as QuestionKind, [Validators.required]],
      prompt: ['', [Validators.required, Validators.maxLength(1000)]],
      required: [true],
      points: [10 as string | number],
      options: this.fb.array<OptionFormGroup>([this.newOptionGroup('', true), this.newOptionGroup('', false)]),
    });
    this.questionsArray.push(q);
  }

  protected removeQuestion(index: number): void {
    this.questionsArray.removeAt(index);
  }

  protected addOption(qIdx: number): void {
    this.questionsArray.at(qIdx).controls.options.push(this.newOptionGroup('', false));
  }

  protected removeOption(qIdx: number, oIdx: number): void {
    this.questionsArray.at(qIdx).controls.options.removeAt(oIdx);
  }

  protected onKindChanged(qIdx: number): void {
    const q = this.questionsArray.at(qIdx);
    if (!q) return;
    if (!this.isObjective(q.controls.kind.value)) {
      q.controls.options.clear();
      return;
    }
    if (q.controls.options.length === 0) {
      q.controls.options.push(this.newOptionGroup('', true));
      q.controls.options.push(this.newOptionGroup('', false));
    }
  }

  protected saveVersion(): void {
    this.versionForm.markAllAsTouched();
    this.error.set(null);
    this.info.set(null);
    this.fieldErrors.set({});
    if (this.versionForm.invalid || this.busy()) return;

    const payload = this.buildPayload();
    this.busy.set(true);

    if (this.creating()) {
      this.api.create(this.orgId, payload).subscribe({
        next: (res) => {
          this.creating.set(false);
          this.loadVersionIntoForm(res.data.version, res.etag);
          this.info.set(t('recruiter.common.saved'));
          this.busy.set(false);
          this.loadList(1);
          this.openQuestionnaire(res.data.id);
        },
        error: (err: unknown) => this.handleError(err),
      });
      return;
    }

    const ver = this.selectedVersion();
    const etag = this.versionEtag();
    if (!ver || !etag) {
      this.error.set(t('error.precondition_required'));
      this.staleEtag.set(true);
      this.busy.set(false);
      return;
    }

    this.api.replaceVersion(this.orgId, ver.questionnaireId, ver.id, payload, etag).subscribe({
      next: (res) => {
        this.loadVersionIntoForm(res.data, res.etag);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openQuestionnaire(ver.questionnaireId);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected discardDraft(ver: QuestionnaireVersionDetail): void {
    const etag = this.versionEtag();
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.discardDraft(this.orgId, ver.questionnaireId, ver.id, etag).subscribe({
      next: () => {
        this.closeEditor();
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openQuestionnaire(ver.questionnaireId);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected publishVersion(ver: QuestionnaireVersionDetail): void {
    const etag = this.versionEtag();
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.publishVersion(this.orgId, ver.questionnaireId, ver.id, etag).subscribe({
      next: (res) => {
        this.versionEtag.set(res.etag);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openVersion(ver.questionnaireId, ver.id);
        this.openQuestionnaire(ver.questionnaireId);
        this.loadList(this.listPage()?.page ?? 1);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected retireVersion(ver: QuestionnaireVersionDetail): void {
    const etag = this.versionEtag();
    if (!etag || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.retireVersion(this.orgId, ver.questionnaireId, ver.id, etag).subscribe({
      next: (res) => {
        this.versionEtag.set(res.etag);
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openVersion(ver.questionnaireId, ver.id);
        this.openQuestionnaire(ver.questionnaireId);
        this.loadList(this.listPage()?.page ?? 1);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  protected archiveQuestionnaire(questionnaireId: string): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.archive(this.orgId, questionnaireId).subscribe({
      next: () => {
        this.info.set(t('recruiter.common.saved'));
        this.busy.set(false);
        this.openQuestionnaire(questionnaireId);
        this.loadList(this.listPage()?.page ?? 1);
      },
      error: (err: unknown) => this.handleError(err),
    });
  }

  private newOptionGroup(text: string, isCorrect: boolean): OptionFormGroup {
    return this.fb.nonNullable.group({
      text: [text, [Validators.required, Validators.maxLength(200)]],
      isCorrect: [isCorrect],
    });
  }

  private loadVersionIntoForm(ver: QuestionnaireVersionDetail, etag: string | null): void {
    this.selectedVersion.set(ver);
    this.versionEtag.set(etag);
    this.versionForm.enable();
    this.versionForm.patchValue({
      title: ver.title,
      timeLimitMinutes: ver.timeLimitMinutes ?? '',
    });
    this.questionsArray.clear();
    for (const q of ver.questions) {
      this.questionsArray.push(
        this.fb.nonNullable.group({
          kind: [q.kind, [Validators.required]],
          prompt: [q.prompt, [Validators.required, Validators.maxLength(1000)]],
          required: [q.required],
          points: [(q.points ?? '') as string | number],
          options: this.fb.array<OptionFormGroup>(q.options.map((o) => this.newOptionGroup(o.text, o.isCorrect))),
        }),
      );
    }
    if (ver.status !== 'Draft') {
      this.versionForm.disable();
    }
  }

  private buildPayload(): { title: string; timeLimitMinutes: number | null; questions: QuestionnaireQuestionInput[] } {
    const raw = this.versionForm.getRawValue();
    return {
      title: raw.title.trim(),
      timeLimitMinutes: raw.timeLimitMinutes === '' ? null : Number(raw.timeLimitMinutes),
      questions: raw.questions.map((q) => {
        const objective = this.isObjective(q.kind);
        return {
          kind: q.kind,
          prompt: q.prompt.trim(),
          required: q.required,
          points: objective && q.points !== '' ? Number(q.points) : null,
          options: objective
            ? q.options.map((o) => ({ text: o.text.trim(), isCorrect: o.isCorrect }))
            : [],
        };
      }),
    };
  }

  private handleError(err: unknown): void {
    this.error.set(recruiterErrorMessage(err));
    this.fieldErrors.set(normalizeFieldErrors(err));
    this.staleEtag.set(isPreconditionError(err));
    this.busy.set(false);
  }
}
