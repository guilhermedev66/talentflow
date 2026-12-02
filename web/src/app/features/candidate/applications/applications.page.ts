import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { CandidateApplicationsApi } from '../../../api/candidate-applications.api';
import { ApplicationSummary, Page } from '../../../api/candidate-types';
import { TranslatePipe } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { describeError, formatDate, label } from '../candidate-util';

@Component({
  selector: 'tf-applications-page',
  imports: [RouterLink, FormsModule, TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.apps.title' | t }}</h1>
    <label for="app-status">{{ 'candidate.apps.filter' | t }}</label>
    <select id="app-status" [ngModel]="status()" (ngModelChange)="setStatus($event)">
      <option value="">{{ 'candidate.apps.all' | t }}</option>
      <option value="Active">{{ 'candidate.opt.Active' | t }}</option>
      <option value="Withdrawn">{{ 'candidate.opt.Withdrawn' | t }}</option>
    </select>

    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (data(); as d) {
      @if (d.items.length === 0) {
        <p>{{ 'candidate.apps.empty' | t }} <a routerLink="/vagas">{{ 'nav.jobs' | t }}</a></p>
      }
      <ul class="tf-list">
        @for (a of d.items; track a.id) {
          <li>
            <a [routerLink]="['/candidato/candidaturas', a.id]">{{ a.jobTitle }}</a>
            <span>{{ a.organizationName }} · {{ statusLabel(a.status) }} · {{ date(a.appliedAt) }}</span>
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
export class ApplicationsPage implements OnInit {
  private readonly api = inject(CandidateApplicationsApi);
  protected readonly data = signal<Page<ApplicationSummary> | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly status = signal<'' | 'Active' | 'Withdrawn'>('');

  ngOnInit(): void {
    this.go(1);
  }

  protected setStatus(value: '' | 'Active' | 'Withdrawn'): void {
    this.status.set(value);
    this.go(1);
  }

  protected statusLabel(status: string): string {
    return label(`candidate.opt.${status}`, status);
  }

  protected date(iso: string): string {
    return formatDate(iso);
  }

  protected go(page: number): void {
    this.loading.set(true);
    this.error.set(null);
    this.api.list(page, 20, this.status() || undefined).subscribe({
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
