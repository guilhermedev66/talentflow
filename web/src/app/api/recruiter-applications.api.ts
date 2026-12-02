import { HttpClient, HttpContext, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { IF_MATCH } from '../core/http/http-tokens';
import {
  ApplicationNoteItem,
  ApplicationStatus,
  CriterionScore,
  EvaluationItem,
  EvaluationListResponse,
  NoteVisibility,
  Recommendation,
  RecruiterApplicationDetail,
  RecruiterApplicationPage,
  WithEtag,
} from './recruiter-models';

function withEtag<T>(res: HttpResponse<T>): WithEtag<T> {
  return { data: res.body as T, etag: res.headers.get('ETag') };
}

function ifMatchContext(etag: string): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

function parseFilename(contentDisposition: string | null): string {
  if (!contentDisposition) return 'curriculo.pdf';
  const match = /filename="?([A-Za-z0-9._-]+)"?/i.exec(contentDisposition);
  return match?.[1] ?? 'curriculo.pdf';
}

/** Cliente tipado de candidaturas, curriculo, notas internas e avaliacoes (M4/M5). */
@Injectable({ providedIn: 'root' })
export class RecruiterApplicationsApi {
  private readonly http = inject(HttpClient);

  private appsBase(orgId: string, jobId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/jobs/${encodeURIComponent(jobId)}/applications`;
  }

  list(
    orgId: string,
    jobId: string,
    query: { status?: ApplicationStatus | ''; page?: number; pageSize?: number } = {},
  ): Observable<RecruiterApplicationPage> {
    let params = new HttpParams();
    if (query.status) params = params.set('status', query.status);
    if (query.page) params = params.set('page', query.page);
    if (query.pageSize) params = params.set('pageSize', query.pageSize);
    return this.http.get<RecruiterApplicationPage>(this.appsBase(orgId, jobId), { params });
  }

  get(orgId: string, jobId: string, applicationId: string): Observable<WithEtag<RecruiterApplicationDetail>> {
    return this.http
      .get<RecruiterApplicationDetail>(`${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}`, {
        observe: 'response',
      })
      .pipe(map(withEtag));
  }

  downloadResume(
    orgId: string,
    jobId: string,
    applicationId: string,
  ): Observable<{ blob: Blob; filename: string }> {
    return this.http
      .get(`${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/resume`, {
        observe: 'response',
        responseType: 'blob',
      })
      .pipe(
        map((res) => ({
          blob: res.body as Blob,
          filename: parseFilename(res.headers.get('Content-Disposition')),
        })),
      );
  }

  // ---------- notes ----------

  listNotes(orgId: string, jobId: string, applicationId: string): Observable<ApplicationNoteItem[]> {
    return this.http.get<ApplicationNoteItem[]>(
      `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/notes`,
    );
  }

  createNote(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: { text: string; visibility: NoteVisibility },
  ): Observable<WithEtag<ApplicationNoteItem>> {
    return this.http
      .post<ApplicationNoteItem>(
        `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/notes`,
        body,
        { observe: 'response' },
      )
      .pipe(map(withEtag));
  }

  updateNote(
    orgId: string,
    jobId: string,
    applicationId: string,
    noteId: string,
    body: { text: string; visibility: NoteVisibility },
    etag: string,
  ): Observable<WithEtag<ApplicationNoteItem>> {
    return this.http
      .put<ApplicationNoteItem>(
        `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/notes/${encodeURIComponent(noteId)}`,
        body,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  deleteNote(
    orgId: string,
    jobId: string,
    applicationId: string,
    noteId: string,
    etag: string,
  ): Observable<void> {
    return this.http.delete<void>(
      `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/notes/${encodeURIComponent(noteId)}`,
      { context: ifMatchContext(etag) },
    );
  }

  // ---------- evaluations (anti-anchoring) ----------

  listEvaluations(orgId: string, jobId: string, applicationId: string): Observable<EvaluationListResponse> {
    return this.http.get<EvaluationListResponse>(
      `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/evaluations`,
    );
  }

  createEvaluation(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: {
      stageId: string;
      recommendation: Recommendation;
      criteriaScores: CriterionScore[];
      comment: string | null;
    },
  ): Observable<WithEtag<EvaluationItem>> {
    return this.http
      .post<EvaluationItem>(
        `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/evaluations`,
        body,
        { observe: 'response' },
      )
      .pipe(map(withEtag));
  }

  updateEvaluation(
    orgId: string,
    jobId: string,
    applicationId: string,
    evaluationId: string,
    body: {
      recommendation: Recommendation;
      criteriaScores: CriterionScore[];
      comment: string | null;
    },
    etag: string,
  ): Observable<WithEtag<EvaluationItem>> {
    return this.http
      .put<EvaluationItem>(
        `${this.appsBase(orgId, jobId)}/${encodeURIComponent(applicationId)}/evaluations/${encodeURIComponent(evaluationId)}`,
        body,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }
}
