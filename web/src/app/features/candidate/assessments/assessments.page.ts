import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CandidateAssessmentsApi } from '../../../api/candidate-engagement.api';
import { AssessmentSummary, Page } from '../../../api/candidate-types';
import { TranslatePipe } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, formatDateTime, label } from '../candidate-util';

@Component({
  selector: 'tf-assessments-page',
  imports: [RouterLink, TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.assess.title' | t }}</h1>
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (data(); as d) {
      @if (d.items.length === 0) {
        <p>{{ 'candidate.assess.empty' | t }}</p>
      }
      <ul class="tf-list">
        @for (a of d.items; track a.id) {
          <li>
            <a [routerLink]="['/candidato/avaliacoes', a.id]">{{ a.title }}</a>
            <span>{{ a.jobTitle }} · {{ a.organizationName }} · {{ statusLabel(a.status) }} · {{ 'candidate.assess.due' | t }} {{ date(a.dueAt) }}</span>
          </li>
        }
      </ul>
      <nav [attr.aria-label]="'candidate.pagination' | t">
        <button type="button" (click)="go(d.page - 1)" [disabled]="d.page <= 1">{{ 'common.previous' | t }}</button>
        <button type="button" (click)="go(d.page + 1)" [disabled]="!d.hasMore">{{ 'common.next' | t }}</button>
      </nav>
    }
  `,
})
export class AssessmentsPage implements OnInit {
  private readonly api = inject(CandidateAssessmentsApi);
  protected readonly data = signal<Page<AssessmentSummary> | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.go(1);
  }

  protected statusLabel(status: string): string {
    return label(`candidate.opt.${status}`, status);
  }

  protected date(iso: string): string {
    return formatDateTime(iso);
  }

  protected go(page: number): void {
    this.loading.set(true);
    this.api.list(page).subscribe({
      next: (d) => {
        this.data.set(d);
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.error.set(describeError(error));
        this.loading.set(false);
      },
    });
  }
}
