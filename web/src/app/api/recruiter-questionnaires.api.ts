import { HttpClient, HttpContext, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { IF_MATCH } from '../core/http/http-tokens';
import {
  AssignmentDetail,
  AssignmentSummary,
  CreateQuestionnaireResponse,
  QuestionnaireDetail,
  QuestionnairePage,
  QuestionnaireQuestionInput,
  QuestionnaireVersionDetail,
  QuestionnaireVersionSummary,
  WithEtag,
} from './recruiter-models';

function withEtag<T>(res: HttpResponse<T>): WithEtag<T> {
  return { data: res.body as T, etag: res.headers.get('ETag') };
}

function ifMatchContext(etag: string): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

/** Cliente tipado de questionarios, versoes e atribuicoes de avaliacao (M6). */
@Injectable({ providedIn: 'root' })
export class RecruiterQuestionnairesApi {
  private readonly http = inject(HttpClient);

  private qBase(orgId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/questionnaires`;
  }

  private assessBase(orgId: string, jobId: string, applicationId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/jobs/${encodeURIComponent(jobId)}/applications/${encodeURIComponent(applicationId)}/assessments`;
  }

  // ---------- questionnaires & versions ----------

  list(
    orgId: string,
    query: { includeArchived?: boolean; page?: number; pageSize?: number } = {},
  ): Observable<QuestionnairePage> {
    let params = new HttpParams();
    if (query.includeArchived) params = params.set('includeArchived', 'true');
    if (query.page) params = params.set('page', query.page);
    if (query.pageSize) params = params.set('pageSize', query.pageSize);
    return this.http.get<QuestionnairePage>(this.qBase(orgId), { params });
  }

  get(orgId: string, questionnaireId: string): Observable<QuestionnaireDetail> {
    return this.http.get<QuestionnaireDetail>(`${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}`);
  }

  create(
    orgId: string,
    body: { title: string; timeLimitMinutes: number | null; questions: QuestionnaireQuestionInput[] },
  ): Observable<WithEtag<CreateQuestionnaireResponse>> {
    return this.http
      .post<CreateQuestionnaireResponse>(this.qBase(orgId), body, { observe: 'response' })
      .pipe(map(withEtag));
  }

  archive(orgId: string, questionnaireId: string): Observable<{ id: string; archivedAt: string }> {
    return this.http.post<{ id: string; archivedAt: string }>(
      `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/archive`,
      null,
    );
  }

  createDraft(
    orgId: string,
    questionnaireId: string,
    copyFromVersionId?: string | null,
  ): Observable<WithEtag<QuestionnaireVersionDetail>> {
    return this.http
      .post<QuestionnaireVersionDetail>(
        `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions`,
        copyFromVersionId ? { copyFromVersionId } : {},
        { observe: 'response' },
      )
      .pipe(map(withEtag));
  }

  getVersion(
    orgId: string,
    questionnaireId: string,
    versionId: string,
  ): Observable<WithEtag<QuestionnaireVersionDetail>> {
    return this.http
      .get<QuestionnaireVersionDetail>(
        `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions/${encodeURIComponent(versionId)}`,
        { observe: 'response' },
      )
      .pipe(map(withEtag));
  }

  replaceVersion(
    orgId: string,
    questionnaireId: string,
    versionId: string,
    body: { title: string; timeLimitMinutes: number | null; questions: QuestionnaireQuestionInput[] },
    etag: string,
  ): Observable<WithEtag<QuestionnaireVersionDetail>> {
    return this.http
      .put<QuestionnaireVersionDetail>(
        `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions/${encodeURIComponent(versionId)}`,
        body,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  discardDraft(orgId: string, questionnaireId: string, versionId: string, etag: string): Observable<void> {
    return this.http.delete<void>(
      `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions/${encodeURIComponent(versionId)}`,
      { context: ifMatchContext(etag) },
    );
  }

  publishVersion(
    orgId: string,
    questionnaireId: string,
    versionId: string,
    etag: string,
  ): Observable<WithEtag<QuestionnaireVersionSummary>> {
    return this.http
      .post<QuestionnaireVersionSummary>(
        `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions/${encodeURIComponent(versionId)}/publish`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  retireVersion(
    orgId: string,
    questionnaireId: string,
    versionId: string,
    etag: string,
  ): Observable<WithEtag<QuestionnaireVersionSummary>> {
    return this.http
      .post<QuestionnaireVersionSummary>(
        `${this.qBase(orgId)}/${encodeURIComponent(questionnaireId)}/versions/${encodeURIComponent(versionId)}/retire`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  // ---------- application assessments ----------

  listAssessments(orgId: string, jobId: string, applicationId: string): Observable<AssignmentSummary[]> {
    return this.http.get<AssignmentSummary[]>(this.assessBase(orgId, jobId, applicationId));
  }

  assignAssessment(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: { versionId: string; dueInDays: number },
  ): Observable<WithEtag<AssignmentSummary>> {
    return this.http
      .post<AssignmentSummary>(this.assessBase(orgId, jobId, applicationId), body, { observe: 'response' })
      .pipe(map(withEtag));
  }

  getAssessment(
    orgId: string,
    jobId: string,
    applicationId: string,
    assignmentId: string,
  ): Observable<WithEtag<AssignmentDetail>> {
    return this.http
      .get<AssignmentDetail>(
        `${this.assessBase(orgId, jobId, applicationId)}/${encodeURIComponent(assignmentId)}`,
        { observe: 'response' },
      )
      .pipe(map(withEtag));
  }

  cancelAssessment(
    orgId: string,
    jobId: string,
    applicationId: string,
    assignmentId: string,
    etag: string,
  ): Observable<WithEtag<AssignmentSummary>> {
    return this.http
      .post<AssignmentSummary>(
        `${this.assessBase(orgId, jobId, applicationId)}/${encodeURIComponent(assignmentId)}/cancel`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }
}
