import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import {
  AssessmentAnswer,
  AssessmentDetail,
  AssessmentSummary,
  CandidateInterview,
  FavoriteItem,
  InboxItem,
  NotificationPreference,
  Page,
  Versioned,
  ifMatch,
  versioned,
} from './candidate-types';

const API = environment.apiBaseUrl;
const paging = (page: number, pageSize: number) => new HttpParams().set('page', page).set('pageSize', pageSize);

@Injectable({ providedIn: 'root' })
export class CandidateAssessmentsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${API}/candidates/me/assessments`;

  list(page = 1, pageSize = 20): Observable<Page<AssessmentSummary>> {
    return this.http.get<Page<AssessmentSummary>>(this.base, { params: paging(page, pageSize) });
  }

  get(id: string): Observable<Versioned<AssessmentDetail>> {
    return this.http.get<AssessmentDetail>(`${this.base}/${encodeURIComponent(id)}`, { observe: 'response' }).pipe(map(versioned));
  }

  start(id: string): Observable<Versioned<AssessmentDetail>> {
    return this.http
      .post<AssessmentDetail>(`${this.base}/${encodeURIComponent(id)}/start`, { acceptNotice: true }, { observe: 'response' })
      .pipe(map(versioned));
  }

  saveDraft(id: string, answers: AssessmentAnswer[], etag: string | null): Observable<Versioned<AssessmentDetail>> {
    return this.http
      .put<AssessmentDetail>(`${this.base}/${encodeURIComponent(id)}/answers`, { answers }, { observe: 'response', context: ifMatch(etag) })
      .pipe(map(versioned));
  }

  submit(id: string, answers: AssessmentAnswer[], idempotencyKey: string): Observable<{ status: string; submittedAt: string }> {
    return this.http.post<{ status: string; submittedAt: string }>(
      `${this.base}/${encodeURIComponent(id)}/submit`,
      { answers },
      { headers: new HttpHeaders({ 'Idempotency-Key': idempotencyKey }) },
    );
  }
}

@Injectable({ providedIn: 'root' })
export class CandidateInterviewsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${API}/candidates/me/interviews`;

  list(page = 1, pageSize = 20): Observable<Page<CandidateInterview>> {
    return this.http.get<Page<CandidateInterview>>(this.base, { params: paging(page, pageSize) });
  }

  get(id: string): Observable<Versioned<CandidateInterview>> {
    return this.http.get<CandidateInterview>(`${this.base}/${encodeURIComponent(id)}`, { observe: 'response' }).pipe(map(versioned));
  }

  respond(id: string, action: 'confirm' | 'decline', etag: string | null): Observable<Versioned<CandidateInterview>> {
    return this.http
      .post<CandidateInterview>(`${this.base}/${encodeURIComponent(id)}/${action}`, {}, { observe: 'response', context: ifMatch(etag) })
      .pipe(map(versioned));
  }
}

@Injectable({ providedIn: 'root' })
export class CandidateFavoritesApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${API}/candidates/me/favorites`;

  list(): Observable<FavoriteItem[]> {
    return this.http.get<FavoriteItem[]>(this.base);
  }

  add(jobId: string): Observable<void> {
    return this.http.put<void>(`${this.base}/${encodeURIComponent(jobId)}`, {});
  }

  remove(jobId: string): Observable<void> {
    return this.http.delete<void>(`${this.base}/${encodeURIComponent(jobId)}`);
  }
}

@Injectable({ providedIn: 'root' })
export class CandidateNotificationsApi {
  private readonly http = inject(HttpClient);
  private readonly base = `${API}/notifications`;

  list(unread: boolean, page = 1, pageSize = 20): Observable<Page<InboxItem>> {
    return this.http.get<Page<InboxItem>>(this.base, { params: paging(page, pageSize).set('unread', unread) });
  }

  markRead(id: string): Observable<void> {
    return this.http.patch<void>(`${this.base}/${encodeURIComponent(id)}/read`, {});
  }

  preferences(): Observable<NotificationPreference[]> {
    return this.http.get<NotificationPreference[]>(`${this.base}/preferences`);
  }

  savePreferences(preferences: { type: string; enabled: boolean }[]): Observable<NotificationPreference[]> {
    return this.http.put<NotificationPreference[]>(`${this.base}/preferences`, { preferences });
  }
}
