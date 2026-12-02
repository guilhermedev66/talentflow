import { Component, OnInit, inject, signal } from '@angular/core';
import { FormControl, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { CandidateFavoritesApi, CandidateInterviewsApi, CandidateNotificationsApi } from '../../api/candidate-engagement.api';
import { CandidateInterview, FavoriteItem, InboxItem, NotificationPreference, Page } from '../../api/candidate-types';
import { CandidateProfileApi } from '../../api/candidate-profile.api';
import { ApiError } from '../../core/http/api-error';
import { TranslatePipe, t } from '../../core/i18n/i18n';
import { AlertComponent } from '../../shared/ui/alert';
import { DeletionRequest } from '../../api/candidate-types';
import { describeError, formatDate, formatDateTime, isStale, label } from './candidate-util';

// ---------------------------------------------------------------- Entrevistas
@Component({
  selector: 'tf-interviews-page',
  imports: [TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.iv.title' | t }}</h1>
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (data(); as d) {
      @if (d.items.length === 0) {
        <p>{{ 'candidate.iv.empty' | t }}</p>
      }
      <ul class="tf-list">
        @for (i of d.items; track i.id) {
          <li>
            <strong>{{ i.jobTitle }} · {{ i.organizationName }}</strong>
            <span>{{ date(i.startsAt) }} · {{ i.durationMinutes }} min · {{ opt(i.mode) }} · {{ opt(i.status) }}</span>
            @if (i.leadDisplayName) {
              <span>{{ 'candidate.iv.lead' | t }}: {{ i.leadDisplayName }}</span>
            }
            @if (i.location) {
              <span>{{ 'candidate.iv.location' | t }}: {{ i.location }}</span>
            }
            @if (i.meetingUrl) {
              <span>{{ 'candidate.iv.link' | t }}: {{ i.meetingUrl }}</span>
            }
            @if (i.status === 'Proposed' || i.status === 'Confirmed') {
              <span class="tf-actions">
                @if (i.status === 'Proposed') {
                  <button type="button" (click)="respond(i, 'confirm')" [disabled]="busy()">{{ 'candidate.iv.confirm' | t }}</button>
                }
                <button type="button" (click)="respond(i, 'decline')" [disabled]="busy()">{{ 'candidate.iv.decline' | t }}</button>
              </span>
            }
          </li>
        }
      </ul>
      <nav [attr.aria-label]="'candidate.pagination' | t">
        <button type="button" (click)="go(d.page - 1)" [disabled]="d.page <= 1">{{ 'common.previous' | t }}</button>
        <button type="button" (click)="go(d.page + 1)" [disabled]="!d.hasMore">{{ 'common.next' | t }}</button>
      </nav>
    }
  `,
  styles: `.tf-actions { display: flex; gap: var(--space-2); margin-top: var(--space-1); }`,
})
export class InterviewsPage implements OnInit {
  private readonly api = inject(CandidateInterviewsApi);
  protected readonly data = signal<Page<CandidateInterview> | null>(null);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  private page = 1;

  ngOnInit(): void {
    this.go(1);
  }

  protected date(iso: string): string {
    return formatDateTime(iso);
  }

  protected opt(value: string): string {
    return label(`candidate.opt.${value}`, value);
  }

  protected go(page: number): void {
    this.page = page;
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

  /** Busca o ETag atual do item (GET) e responde com If-Match; 412 => recarrega a lista. */
  protected respond(interview: CandidateInterview, action: 'confirm' | 'decline'): void {
    if (action === 'decline' && !window.confirm(t('candidate.iv.decline_confirm'))) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.get(interview.id).subscribe({
      next: ({ etag }) =>
        this.api.respond(interview.id, action, etag).subscribe({
          next: () => {
            this.busy.set(false);
            this.go(this.page);
          },
          error: (error: unknown) => this.failed(error),
        }),
      error: (error: unknown) => this.failed(error),
    });
  }

  private failed(error: unknown): void {
    this.error.set(describeError(error));
    this.busy.set(false);
    if (isStale(error)) this.go(this.page);
  }
}

// ------------------------------------------------------------------ Favoritas
@Component({
  selector: 'tf-favorites-page',
  imports: [RouterLink, TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.fav.title' | t }}</h1>
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else {
      @if (items().length === 0) {
        <p>{{ 'candidate.fav.empty' | t }} <a routerLink="/vagas">{{ 'nav.jobs' | t }}</a></p>
      }
      <ul class="tf-list">
        @for (f of items(); track f.jobId) {
          <li>
            @if (f.available && f.job) {
              <a [routerLink]="['/vagas', f.jobId]">{{ f.job.title }}</a>
              <span>{{ f.job.organization.name }} · {{ f.job.location }}</span>
            } @else {
              <span>{{ 'candidate.fav.unavailable' | t }}</span>
            }
            <button type="button" (click)="remove(f)">{{ 'candidate.remove' | t }}</button>
          </li>
        }
      </ul>
    }
  `,
})
export class FavoritesPage implements OnInit {
  private readonly api = inject(CandidateFavoritesApi);
  protected readonly items = signal<FavoriteItem[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.api.list().subscribe({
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

  protected remove(item: FavoriteItem): void {
    this.api.remove(item.jobId).subscribe({
      next: () => this.items.update((list) => list.filter((f) => f.jobId !== item.jobId)),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }
}

// ------------------------------------------------------------- Notificacoes
@Component({
  selector: 'tf-notifications-page',
  imports: [TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.notif.title' | t }}</h1>
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    <p>
      <label><input type="checkbox" [checked]="unreadOnly()" (change)="setUnread($any($event.target).checked)" /> {{ 'candidate.notif.unread_only' | t }}</label>
    </p>
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else if (data(); as d) {
      @if (d.items.length === 0) {
        <p>{{ 'candidate.notif.empty' | t }}</p>
      }
      <ul class="tf-list">
        @for (n of d.items; track n.id) {
          <li>
            <span [class.tf-unread]="!n.readAt">{{ typeLabel(n.type) }} · {{ date(n.createdAt) }}</span>
            @if (!n.readAt) {
              <button type="button" (click)="read(n)">{{ 'candidate.notif.mark_read' | t }}</button>
            }
          </li>
        }
      </ul>
      <nav [attr.aria-label]="'candidate.pagination' | t">
        <button type="button" (click)="go(d.page - 1)" [disabled]="d.page <= 1">{{ 'common.previous' | t }}</button>
        <button type="button" (click)="go(d.page + 1)" [disabled]="!d.hasMore">{{ 'common.next' | t }}</button>
      </nav>
    }

    <h2>{{ 'candidate.notif.prefs' | t }}</h2>
    <p>{{ 'candidate.notif.prefs_help' | t }}</p>
    @for (p of optionalPrefs(); track p.type) {
      <p>
        <label><input type="checkbox" [checked]="p.enabled" (change)="setPref(p, $any($event.target).checked)" /> {{ typeLabel(p.type) }}</label>
      </p>
    }
  `,
  styles: `.tf-unread { font-weight: 700; }`,
})
export class NotificationsPage implements OnInit {
  private readonly api = inject(CandidateNotificationsApi);
  protected readonly data = signal<Page<InboxItem> | null>(null);
  protected readonly prefs = signal<NotificationPreference[]>([]);
  protected readonly loading = signal(true);
  protected readonly unreadOnly = signal(false);
  protected readonly error = signal<string | null>(null);

  protected optionalPrefs(): NotificationPreference[] {
    // Somente tipos opcionais podem ser desligados; os criticos nao tem controle.
    return this.prefs().filter((p) => p.optional);
  }

  ngOnInit(): void {
    this.go(1);
    this.api.preferences().subscribe({
      next: (list) => this.prefs.set(list),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }

  protected typeLabel(type: string): string {
    return label(`candidate.ntype.${type}`, type);
  }

  protected date(iso: string): string {
    return formatDateTime(iso);
  }

  protected setUnread(value: boolean): void {
    this.unreadOnly.set(value);
    this.go(1);
  }

  protected go(page: number): void {
    this.loading.set(true);
    this.api.list(this.unreadOnly(), page).subscribe({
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

  protected read(item: InboxItem): void {
    this.api.markRead(item.id).subscribe({
      next: () => this.data.update((d) => (d ? { ...d, items: d.items.map((i) => (i.id === item.id ? { ...i, readAt: new Date().toISOString() } : i)) } : d)),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }

  protected setPref(pref: NotificationPreference, enabled: boolean): void {
    this.api.savePreferences([{ type: pref.type, enabled }]).subscribe({
      next: (list) => this.prefs.set(list),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }
}

// -------------------------------------------------------------- Privacidade
@Component({
  selector: 'tf-privacy-page',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent],
  template: `
    <h1>{{ 'candidate.priv.title' | t }}</h1>
    <p>{{ 'candidate.priv.intro' | t }}</p>
    @if (error(); as message) {
      <tf-alert>{{ message }}</tf-alert>
    }
    @if (info(); as message) {
      <tf-alert kind="info">{{ message }}</tf-alert>
    }

    <label for="priv-password">{{ 'candidate.priv.password' | t }}</label>
    <input id="priv-password" type="password" autocomplete="current-password" [formControl]="password" maxlength="128" />
    <p><small>{{ 'candidate.priv.password_help' | t }}</small></p>

    <h2>{{ 'candidate.priv.export' | t }}</h2>
    <p>{{ 'candidate.priv.export_help' | t }}</p>
    <button type="button" (click)="exportData()" [disabled]="busy()">{{ 'candidate.priv.export_btn' | t }}</button>

    <h2>{{ 'candidate.priv.delete' | t }}</h2>
    @if (deletion(); as d) {
      <p>{{ 'candidate.priv.pending' | t }} {{ date(d.scheduledFor) }}</p>
      <button type="button" (click)="cancelDeletion()" [disabled]="busy()">{{ 'candidate.priv.cancel_btn' | t }}</button>
    } @else {
      <p>{{ 'candidate.priv.delete_help' | t }}</p>
      <button type="button" (click)="requestDeletion()" [disabled]="busy()">{{ 'candidate.priv.delete_btn' | t }}</button>
    }
  `,
})
export class PrivacyPage {
  private readonly api = inject(CandidateProfileApi);
  protected readonly password = new FormControl('', { nonNullable: true, validators: [Validators.required, Validators.maxLength(128)] });
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly deletion = signal<DeletionRequest | null>(null);

  protected date(iso: string | null): string {
    return formatDate(iso);
  }

  private needPassword(): boolean {
    this.error.set(null);
    this.info.set(null);
    if (this.password.invalid) {
      this.error.set(t('validation.required'));
      return false;
    }
    return true;
  }

  /** A senha e usada uma vez e descartada do formulario; 401 generico em senha errada (sem oraculo). */
  private clearPassword(): void {
    this.password.reset('');
  }

  protected exportData(): void {
    if (!this.needPassword() || this.busy()) return;
    this.busy.set(true);
    this.api.exportData(this.password.value).subscribe({
      next: (data) => {
        this.clearPassword();
        const blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
        const url = URL.createObjectURL(blob);
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.download = 'meus-dados-talentflow.json';
        anchor.click();
        URL.revokeObjectURL(url);
        this.info.set(t('candidate.priv.exported'));
        this.busy.set(false);
      },
      error: (error: unknown) => this.fail(error),
    });
  }

  protected requestDeletion(): void {
    if (!this.needPassword() || this.busy()) return;
    if (!window.confirm(t('candidate.priv.delete_confirm'))) return;
    this.busy.set(true);
    this.api.requestDeletion(this.password.value).subscribe({
      next: (d) => {
        this.clearPassword();
        this.deletion.set(d);
        this.busy.set(false);
      },
      error: (error: unknown) => this.fail(error),
    });
  }

  protected cancelDeletion(): void {
    this.busy.set(true);
    this.error.set(null);
    this.api.cancelDeletion().subscribe({
      next: () => {
        this.deletion.set(null);
        this.info.set(t('candidate.priv.cancelled'));
        this.busy.set(false);
      },
      error: (error: unknown) => {
        // 404 = nao ha pedido pendente: estado local ja esta obsoleto.
        if (error instanceof ApiError && error.kind === 'not_found') this.deletion.set(null);
        this.fail(error);
      },
    });
  }

  private fail(error: unknown): void {
    this.clearPassword();
    this.error.set(error instanceof ApiError && error.kind === 'unauthorized' ? t('candidate.priv.wrong_password') : describeError(error));
    this.busy.set(false);
  }
}
