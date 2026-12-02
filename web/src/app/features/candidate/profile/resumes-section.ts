import { Component, OnInit, inject, signal } from '@angular/core';
import { CandidateProfileApi } from '../../../api/candidate-profile.api';
import { ResumeMeta } from '../../../api/candidate-types';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, formatDateTime } from '../candidate-util';

export const MAX_RESUME_BYTES = 5 * 1024 * 1024;
const EXTENSIONS = ['.pdf', '.docx'];

/** Validacao previa no cliente (o servidor valida por conteudo; extensao/Content-Type enviados sao ignorados por ele). */
export function validateResumeFile(file: { name: string; size: number }): 'ok' | 'type' | 'size' | 'empty' {
  if (file.size === 0) return 'empty';
  if (file.size > MAX_RESUME_BYTES) return 'size';
  return EXTENSIONS.some((ext) => file.name.toLowerCase().endsWith(ext)) ? 'ok' : 'type';
}

@Component({
  selector: 'tf-resumes-section',
  imports: [TranslatePipe, AlertComponent],
  template: `
    <section aria-labelledby="resumes-h">
      <h2 id="resumes-h">{{ 'candidate.resume.title' | t }} ({{ items().length }}/5)</h2>
      <p>{{ 'candidate.resume.help' | t }}</p>
      @if (error(); as message) {
        <tf-alert>{{ message }}</tf-alert>
      }
      @if (loading()) {
        <p aria-live="polite">{{ 'common.loading' | t }}</p>
      } @else {
        @if (items().length === 0) {
          <p>{{ 'candidate.resume.empty' | t }}</p>
        }
        <ul class="tf-list">
          @for (r of items(); track r.id) {
            <li>
              <span>
                {{ r.originalFileName }} · {{ kb(r.sizeBytes) }} KB · {{ date(r.uploadedAt) }}
                @if (r.isCurrent) {
                  <strong> · {{ 'candidate.resume.current' | t }}</strong>
                }
              </span>
              <span class="tf-actions">
                <button type="button" (click)="download(r)">{{ 'candidate.resume.download' | t }}</button>
                @if (!r.isCurrent) {
                  <button type="button" (click)="setCurrent(r)">{{ 'candidate.resume.set_current' | t }}</button>
                }
                <button type="button" (click)="remove(r)">{{ 'candidate.remove' | t }}</button>
              </span>
            </li>
          }
        </ul>
        <label for="resume-file">{{ 'candidate.resume.upload' | t }}</label>
        <input id="resume-file" type="file" accept=".pdf,.docx,application/pdf,application/vnd.openxmlformats-officedocument.wordprocessingml.document" (change)="pick($event)" [disabled]="busy()" />
      }
    </section>
  `,
  styles: `.tf-actions { display: flex; gap: var(--space-2); margin-top: var(--space-1); }`,
})
export class ResumesSectionComponent implements OnInit {
  private readonly api = inject(CandidateProfileApi);
  protected readonly items = signal<ResumeMeta[]>([]);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.reload();
  }

  protected kb(bytes: number): number {
    return Math.max(1, Math.round(bytes / 1024));
  }

  protected date(iso: string): string {
    return formatDateTime(iso);
  }

  private reload(): void {
    this.api.listResumes().subscribe({
      next: (list) => {
        this.items.set(list);
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.error.set(describeError(error));
        this.loading.set(false);
      },
    });
  }

  protected pick(event: Event): void {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    if (!file) return;
    const verdict = validateResumeFile(file);
    if (verdict !== 'ok') {
      this.error.set(t(`candidate.resume.err_${verdict}`));
      input.value = '';
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    this.api.uploadResume(file).subscribe({
      next: () => {
        input.value = '';
        this.busy.set(false);
        this.reload(); // o primeiro vira "atual" no servidor; recarrega a verdade
      },
      error: (error: unknown) => {
        this.error.set(describeError(error));
        this.busy.set(false);
      },
    });
  }

  protected download(resume: ResumeMeta): void {
    this.api.downloadResume(resume.id).subscribe({
      next: (blob) => {
        // Nome fixo local (nunca o nome original controlado pelo usuario).
        const extension = resume.contentType === 'application/pdf' ? 'pdf' : 'docx';
        const url = URL.createObjectURL(blob);
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.download = `curriculo.${extension}`;
        anchor.click();
        URL.revokeObjectURL(url);
      },
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }

  protected setCurrent(resume: ResumeMeta): void {
    this.api.setCurrentResume(resume.id).subscribe({
      next: () => this.reload(),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }

  protected remove(resume: ResumeMeta): void {
    if (!window.confirm(t('candidate.confirm_remove'))) return;
    this.api.deleteResume(resume.id).subscribe({
      next: () => this.reload(),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }
}
