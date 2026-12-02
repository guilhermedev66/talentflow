import { Component, inject, input, output, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { CandidateApplicationsApi, newIdempotencyKey } from '../../../api/candidate-applications.api';
import { ApplicationSummary } from '../../../api/candidate-types';
import { ApiError } from '../../../core/http/api-error';
import { AuthService } from '../../../core/auth/auth.service';
import { TranslatePipe } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, emptyToNull, serverFieldErrors } from '../candidate-util';
import { FieldComponent } from '../../../shared/ui/field';

/**
 * Candidatar-se a partir da vaga publica. Uso (no job-detail): `<tf-apply-form [jobId]="job.id" />`.
 * - Nao autenticado: convida a entrar. Nao-candidato (ex.: so membro de org): nao exibe o formulario.
 * - Idempotency-Key: UUID por "tentativa"; reutilizado se o MESMO corpo e reenviado (falha de rede / duplo clique);
 *   trocado quando o usuario edita o formulario (corpo diferente => 422 no servidor).
 */
@Component({
  selector: 'tf-apply-form',
  imports: [ReactiveFormsModule, RouterLink, TranslatePipe, AlertComponent, FieldComponent],
  template: `
    <section aria-labelledby="apply-h">
      <h2 id="apply-h">{{ 'candidate.apply.title' | t }}</h2>
      @if (!auth.isAuthenticated()) {
        <p><a routerLink="/entrar" [queryParams]="{ retorno: returnUrl }">{{ 'candidate.apply.login' | t }}</a></p>
      } @else if (!auth.isCandidate()) {
        <p>{{ 'candidate.apply.not_candidate' | t }}</p>
      } @else if (done(); as result) {
        <tf-alert kind="info">
          {{ 'candidate.apply.done' | t }}
          <a [routerLink]="['/candidato/candidaturas', result.id]">{{ 'candidate.apply.view' | t }}</a>
        </tf-alert>
      } @else {
        @if (error(); as message) {
          <tf-alert>
            {{ message }}
            @if (needsProfile()) {
              <a routerLink="/candidato/perfil">{{ 'candidate.apply.go_profile' | t }}</a>
            }
          </tf-alert>
        }
        <form [formGroup]="form" (ngSubmit)="submit()" novalidate>
          <tf-field [label]="'candidate.apply.cover' | t" [control]="form.controls.coverLetter" forId="ap-cover" [serverErrors]="server()['coverLetter'] ?? []">
            <textarea id="ap-cover" formControlName="coverLetter" maxlength="2000" rows="6"></textarea>
          </tf-field>
          <p><label><input type="checkbox" formControlName="shareContactInfo" /> {{ 'candidate.apply.share_contact' | t }}</label></p>
          <p><label><input type="checkbox" formControlName="shareProfileDetails" /> {{ 'candidate.apply.share_details' | t }}</label></p>
          <p>{{ 'candidate.apply.consent_help' | t }}</p>
          <button type="submit" [disabled]="busy()">{{ 'candidate.apply.submit' | t }}</button>
        </form>
      }
    </section>
  `,
  styles: `input[type='checkbox'] { display: inline; width: auto; }`,
})
export class ApplyFormComponent {
  readonly jobId = input.required<string>();
  readonly applied = output<ApplicationSummary>();
  protected readonly auth = inject(AuthService);
  private readonly api = inject(CandidateApplicationsApi);
  protected readonly returnUrl = window.location.pathname;
  protected readonly busy = signal(false);
  protected readonly done = signal<ApplicationSummary | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly needsProfile = signal(false);
  protected readonly server = signal<Record<string, readonly string[]>>({});

  protected readonly form = inject(FormBuilder).nonNullable.group({
    coverLetter: ['', Validators.maxLength(2000)],
    shareContactInfo: [false],
    shareProfileDetails: [false],
  });

  private key = newIdempotencyKey();
  private lastBody = '';

  constructor() {
    // Corpo diferente => nova chave (reuso de chave com corpo diferente seria 422).
    this.form.valueChanges.subscribe(() => {
      if (JSON.stringify(this.body()) !== this.lastBody) this.key = newIdempotencyKey();
    });
  }

  private body() {
    const v = this.form.getRawValue();
    return { coverLetter: emptyToNull(v.coverLetter), shareContactInfo: v.shareContactInfo, shareProfileDetails: v.shareProfileDetails };
  }

  /** Chave atual (exposta para teste). */
  currentKey(): string {
    return this.key;
  }

  protected submit(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    const body = this.body();
    this.lastBody = JSON.stringify(body);
    this.busy.set(true);
    this.error.set(null);
    this.needsProfile.set(false);
    this.server.set({});
    this.api.apply(this.jobId(), body, this.key).subscribe({
      next: (result) => {
        this.done.set(result);
        this.applied.emit(result);
        this.busy.set(false);
      },
      error: (error: unknown) => {
        this.needsProfile.set(error instanceof ApiError && (error.is('profile_required') || error.is('resume_required')));
        this.server.set(serverFieldErrors(error));
        this.error.set(describeError(error));
        this.busy.set(false);
      },
    });
  }
}
