import { Component, OnInit, inject, input, signal } from '@angular/core';
import { FormControl, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { CandidateApplicationsApi } from '../../../api/candidate-applications.api';
import { ApplicationDetail } from '../../../api/candidate-types';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, emptyToNull, formatDateTime, isStale, label } from '../candidate-util';

@Component({
  selector: 'tf-application-detail-page',
  imports: [RouterLink, ReactiveFormsModule, TranslatePipe, AlertComponent],
  template: `
    <p><a routerLink="/candidato/candidaturas">{{ 'candidate.back' | t }}</a></p>
    @if (error(); as message) {
      <tf-alert>
        {{ message }}
        @if (stale()) {
          <button type="button" (click)="load()">{{ 'candidate.reload' | t }}</button>
        }
      </tf-alert>
    }
    @if (app(); as a) {
      <h1>{{ a.jobTitle }}</h1>
      <p>{{ a.organizationName }} · {{ statusLabel(a.status) }}@if (a.currentStage) { · {{ a.currentStage }} }</p>
      @if (a.coverLetter) {
        <h2>{{ 'candidate.apps.cover' | t }}</h2>
        <p class="tf-prewrap">{{ a.coverLetter }}</p>
      }
      <h2>{{ 'candidate.apps.consent' | t }}</h2>
      <ul>
        <li>{{ 'candidate.apply.share_contact' | t }}: {{ (a.consent.shareContactInfo ? 'candidate.yes' : 'candidate.no') | t }}</li>
        <li>{{ 'candidate.apply.share_details' | t }}: {{ (a.consent.shareProfileDetails ? 'candidate.yes' : 'candidate.no') | t }}</li>
      </ul>

      <h2>{{ 'candidate.apps.timeline' | t }}</h2>
      <ol>
        @for (e of a.timeline; track $index) {
          <li>{{ formatDateTime(e.at) }} · {{ eventLabel(e.type) }}@if (e.stageName) { · {{ e.stageName }} }</li>
        }
      </ol>

      @if (a.status !== 'Withdrawn') {
        <h2>{{ 'candidate.apps.withdraw' | t }}</h2>
        <p>{{ 'candidate.apps.withdraw_warn' | t }}</p>
        <label for="w-reason">{{ 'candidate.apps.reason' | t }}</label>
        <textarea id="w-reason" [formControl]="reason" maxlength="300" rows="3"></textarea>
        <button type="button" (click)="withdraw()" [disabled]="busy()">{{ 'candidate.apps.withdraw' | t }}</button>
      }
    } @else if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    }
  `,
})
export class ApplicationDetailPage implements OnInit {
  readonly id = input.required<string>();
  private readonly api = inject(CandidateApplicationsApi);
  protected readonly app = signal<ApplicationDetail | null>(null);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly reason = new FormControl('', { nonNullable: true, validators: [Validators.maxLength(300)] });
  /** ETag da candidatura carregada: obrigatorio em If-Match para retirar (428/412 senao). */
  private etag: string | null = null;
  protected readonly formatDateTime = formatDateTime;

  ngOnInit(): void {
    this.load();
  }

  protected statusLabel(status: string): string {
    return label(`candidate.opt.${status}`, status);
  }

  protected eventLabel(type: string): string {
    return label(`candidate.event.${type}`, type);
  }

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.stale.set(false);
    this.api.get(this.id()).subscribe({
      next: ({ body, etag }) => {
        this.app.set(body);
        this.etag = etag;
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.error.set(describeError(error));
        this.loading.set(false);
      },
    });
  }

  protected withdraw(): void {
    if (this.busy() || this.reason.invalid) return;
    if (!window.confirm(t('candidate.apps.withdraw_confirm'))) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.withdraw(this.id(), this.etag, emptyToNull(this.reason.value)).subscribe({
      next: () => {
        this.busy.set(false);
        this.load(); // timeline e status vem do servidor
      },
      error: (error: unknown) => {
        this.stale.set(isStale(error));
        this.error.set(describeError(error));
        this.busy.set(false);
      },
    });
  }
}
