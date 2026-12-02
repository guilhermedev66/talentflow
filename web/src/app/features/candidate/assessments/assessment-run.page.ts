import { Component, DestroyRef, OnInit, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { newIdempotencyKey } from '../../../api/candidate-applications.api';
import { CandidateAssessmentsApi } from '../../../api/candidate-engagement.api';
import { AssessmentDetail, AssessmentQuestion } from '../../../api/candidate-types';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, formatDateTime, isStale, label } from '../candidate-util';
import { AnswerMap, emptyAnswers, formatClock, missingRequired, remainingSeconds, textLimit, textProblem, toPayload } from './answers';

/** Fluxo do candidato: aviso -> iniciar (relogio no servidor) -> responder (rascunho) -> enviar. */
@Component({
  selector: 'tf-assessment-run-page',
  imports: [RouterLink, TranslatePipe, AlertComponent],
  template: `
    <p><a routerLink="/candidato/avaliacoes">{{ 'candidate.back' | t }}</a></p>
    @if (error(); as message) {
      <tf-alert>
        {{ message }}
        @if (stale()) {
          <button type="button" (click)="load()">{{ 'candidate.reload' | t }}</button>
        }
      </tf-alert>
    }
    @if (detail(); as d) {
      <h1>{{ d.assessment.title }}</h1>
      <p>{{ d.assessment.jobTitle }} · {{ d.assessment.organizationName }} · {{ statusLabel(d.assessment.status) }}</p>

      @switch (d.assessment.status) {
        @case ('Pending') {
          <p>{{ 'candidate.assess.due' | t }}: {{ date(d.assessment.dueAt) }}</p>
          @if (d.assessment.timeLimitMinutes) {
            <p>{{ 'candidate.assess.limit' | t: { minutes: d.assessment.timeLimitMinutes } }}</p>
          }
          <h2>{{ 'candidate.assess.notice_title' | t }}</h2>
          <p>{{ 'candidate.assess.notice' | t }} ({{ d.noticeVersion }})</p>
          <p><label><input type="checkbox" [checked]="accepted()" (change)="accepted.set($any($event.target).checked)" /> {{ 'candidate.assess.accept' | t }}</label></p>
          <button type="button" (click)="start()" [disabled]="!accepted() || busy()">{{ 'candidate.assess.start' | t }}</button>
        }
        @case ('InProgress') {
          @if (clock(); as time) {
            <p role="timer" aria-live="off">{{ 'candidate.assess.clock' | t }}: {{ time }}</p>
            <p><small>{{ 'candidate.assess.clock_info' | t }}</small></p>
          }
          <form (submit)="$event.preventDefault(); submit()" novalidate>
            @for (q of questions(); track q.id) {
              <fieldset>
                <legend>{{ q.order }}. {{ q.prompt }} @if (q.required) { <span>({{ 'candidate.required' | t }})</span> }</legend>
                @if (q.kind === 'SingleChoice' || q.kind === 'MultiChoice') {
                  @for (o of q.options; track o.id) {
                    <p>
                      <label>
                        <input
                          [type]="q.kind === 'SingleChoice' ? 'radio' : 'checkbox'"
                          [name]="'q-' + q.id"
                          [checked]="isSelected(q, o.id)"
                          (change)="toggle(q, o.id, $any($event.target).checked)"
                        />
                        {{ o.text }}
                      </label>
                    </p>
                  }
                } @else {
                  <label [for]="'t-' + q.id" class="tf-sr">{{ q.prompt }}</label>
                  @if (q.kind === 'ShortText') {
                    <input [id]="'t-' + q.id" type="text" [maxLength]="500" [value]="text(q)" (input)="setText(q, $any($event.target).value)" />
                  } @else {
                    <textarea [id]="'t-' + q.id" rows="6" [maxLength]="4000" [value]="text(q)" (input)="setText(q, $any($event.target).value)"></textarea>
                  }
                  <small>{{ text(q).length }}/{{ limit(q) }}</small>
                }
                @if (problems()[q.id]; as problem) {
                  <p role="alert" class="tf-error">{{ problem }}</p>
                }
              </fieldset>
            }
            <button type="button" (click)="saveDraft()" [disabled]="busy()">{{ 'candidate.assess.save_draft' | t }}</button>
            @if (draftSaved()) {
              <span aria-live="polite">{{ 'candidate.assess.draft_saved' | t }}</span>
            }
            <button type="submit" [disabled]="busy()">{{ 'candidate.assess.submit' | t }}</button>
          </form>
        }
        @case ('Submitted') {
          <tf-alert kind="info">{{ 'candidate.assess.submitted' | t }} {{ date(d.assessment.submittedAt) }}</tf-alert>
        }
        @default {
          <tf-alert kind="info">{{ 'candidate.assess.closed' | t }}</tf-alert>
        }
      }
    } @else if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    }
  `,
  styles: `
    .tf-sr { position: absolute; left: -999px; }
    .tf-error { color: var(--color-danger); }
    fieldset { margin-bottom: var(--space-4); border: 1px solid var(--color-border); border-radius: var(--radius-md); }
  `,
})
export class AssessmentRunPage implements OnInit {
  readonly id = input.required<string>();
  private readonly api = inject(CandidateAssessmentsApi);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly detail = signal<AssessmentDetail | null>(null);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly accepted = signal(false);
  protected readonly draftSaved = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly answers = signal<AnswerMap>({});
  protected readonly problems = signal<Record<string, string>>({});
  /** Relogio local so para exibir; quem decide o prazo e sempre o servidor. */
  private readonly now = signal(Date.now());
  protected readonly questions = computed<AssessmentQuestion[]>(() => this.detail()?.questions ?? []);
  protected readonly clock = computed(() => {
    const s = remainingSeconds(this.detail()?.assessment.expiresAt ?? null, this.now());
    return s === null ? null : formatClock(s);
  });

  private etag: string | null = null;
  private submitKey = newIdempotencyKey();
  private lastSubmitBody = '';

  ngOnInit(): void {
    const timer = setInterval(() => this.now.set(Date.now()), 1000);
    this.destroyRef.onDestroy(() => clearInterval(timer));
    this.load();
  }

  protected statusLabel(status: string): string {
    return label(`candidate.opt.${status}`, status);
  }

  protected date(iso: string | null): string {
    return formatDateTime(iso);
  }

  protected limit(q: AssessmentQuestion): number {
    return textLimit(q);
  }

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.stale.set(false);
    this.api.get(this.id()).subscribe({
      next: ({ body, etag }) => this.apply(body, etag),
      error: (error: unknown) => this.fail(error),
    });
  }

  private apply(body: AssessmentDetail, etag: string | null): void {
    this.detail.set(body);
    this.etag = etag;
    this.answers.set(emptyAnswers(body.questions ?? [], body.answers));
    this.loading.set(false);
    this.busy.set(false);
  }

  private fail(error: unknown): void {
    this.stale.set(isStale(error));
    this.error.set(describeError(error));
    this.loading.set(false);
    this.busy.set(false);
  }

  protected start(): void {
    if (!this.accepted() || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.start(this.id()).subscribe({
      next: ({ body, etag }) => this.apply(body, etag),
      error: (error: unknown) => this.fail(error),
    });
  }

  protected isSelected(q: AssessmentQuestion, optionId: string): boolean {
    return this.answers()[q.id]?.selected.includes(optionId) ?? false;
  }

  protected text(q: AssessmentQuestion): string {
    return this.answers()[q.id]?.text ?? '';
  }

  protected toggle(q: AssessmentQuestion, optionId: string, checked: boolean): void {
    this.draftSaved.set(false);
    this.answers.update((map) => {
      const current = map[q.id]?.selected ?? [];
      const selected = q.kind === 'SingleChoice' ? (checked ? [optionId] : []) : checked ? [...new Set([...current, optionId])] : current.filter((x) => x !== optionId);
      return { ...map, [q.id]: { selected, text: '' } };
    });
  }

  protected setText(q: AssessmentQuestion, value: string): void {
    this.draftSaved.set(false);
    this.answers.update((map) => ({ ...map, [q.id]: { selected: [], text: value } }));
  }

  private validate(requireAll: boolean): boolean {
    const problems: Record<string, string> = {};
    for (const q of this.questions()) {
      const issue = q.kind === 'ShortText' || q.kind === 'LongText' ? textProblem(q, this.text(q)) : null;
      if (issue) problems[q.id] = t(issue === 'length' ? 'candidate.assess.err_length' : 'candidate.assess.err_newline');
    }
    if (requireAll) {
      for (const id of missingRequired(this.questions(), this.answers())) problems[id] = t('candidate.assess.err_required');
    }
    this.problems.set(problems);
    return Object.keys(problems).length === 0;
  }

  protected saveDraft(): void {
    if (this.busy() || !this.validate(false)) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.saveDraft(this.id(), toPayload(this.questions(), this.answers()), this.etag).subscribe({
      next: ({ etag }) => {
        this.etag = etag ?? this.etag;
        this.draftSaved.set(true);
        this.busy.set(false);
      },
      error: (error: unknown) => this.fail(error),
    });
  }

  protected submit(): void {
    if (this.busy() || !this.validate(true)) return;
    const payload = toPayload(this.questions(), this.answers());
    const body = JSON.stringify(payload);
    // Mesma chave so se o corpo e identico (reenvio apos falha de rede); corpo novo => chave nova.
    if (body !== this.lastSubmitBody) this.submitKey = newIdempotencyKey();
    this.lastSubmitBody = body;
    this.busy.set(true);
    this.error.set(null);
    this.api.submit(this.id(), payload, this.submitKey).subscribe({
      next: () => this.load(),
      error: (error: unknown) => this.fail(error),
    });
  }
}
