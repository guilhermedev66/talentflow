import { HttpClient, HttpContext, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { IF_MATCH } from '../core/http/http-tokens';
import {
  AddStageRequest,
  ApplicationStateResult,
  ApplicationStatus,
  JobStage,
  KanbanBoard,
  MoveReasonCode,
  PipelineSort,
  RejectionReasonCode,
  ReopenReasonCode,
  UpdateStageRequest,
  WithEtag,
} from './recruiter-models';

function withEtag<T>(res: HttpResponse<T>): WithEtag<T> {
  return { data: res.body as T, etag: res.headers.get('ETag') };
}

function ifMatchContext(etag: string): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

/** Cliente tipado de etapas, Kanban e acoes de pipeline (M5). Sem ranking ou ordenacao por pontuacao. */
@Injectable({ providedIn: 'root' })
export class RecruiterPipelineApi {
  private readonly http = inject(HttpClient);

  private jobBase(orgId: string, jobId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/jobs/${encodeURIComponent(jobId)}`;
  }

  // ---------- stages ----------

  listStages(orgId: string, jobId: string): Observable<WithEtag<JobStage[]>> {
    return this.http
      .get<JobStage[]>(`${this.jobBase(orgId, jobId)}/stages`, { observe: 'response' })
      .pipe(map(withEtag));
  }

  addStage(orgId: string, jobId: string, body: AddStageRequest, etag: string): Observable<WithEtag<JobStage>> {
    return this.http
      .post<JobStage>(`${this.jobBase(orgId, jobId)}/stages`, body, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map(withEtag));
  }

  updateStage(
    orgId: string,
    jobId: string,
    stageId: string,
    body: UpdateStageRequest,
    etag: string,
  ): Observable<WithEtag<JobStage>> {
    return this.http
      .put<JobStage>(`${this.jobBase(orgId, jobId)}/stages/${encodeURIComponent(stageId)}`, body, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map(withEtag));
  }

  removeStage(orgId: string, jobId: string, stageId: string, etag: string): Observable<{ etag: string | null }> {
    return this.http
      .delete<void>(`${this.jobBase(orgId, jobId)}/stages/${encodeURIComponent(stageId)}`, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map((res) => ({ etag: res.headers.get('ETag') })));
  }

  reorderStages(orgId: string, jobId: string, stageIds: string[], etag: string): Observable<WithEtag<JobStage[]>> {
    return this.http
      .put<JobStage[]>(
        `${this.jobBase(orgId, jobId)}/stages/order`,
        { stageIds },
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  // ---------- kanban ----------

  kanban(
    orgId: string,
    jobId: string,
    query: { status?: ApplicationStatus; sort?: PipelineSort; page?: number; pageSize?: number } = {},
  ): Observable<KanbanBoard> {
    let params = new HttpParams();
    if (query.status) params = params.set('status', query.status);
    if (query.sort) params = params.set('sort', query.sort);
    if (query.page) params = params.set('page', query.page);
    if (query.pageSize) params = params.set('pageSize', query.pageSize);
    return this.http.get<KanbanBoard>(`${this.jobBase(orgId, jobId)}/pipeline`, { params });
  }

  // ---------- application actions (If-Match obrigatorio) ----------

  move(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: { targetStageId: string; reasonCode?: MoveReasonCode | null; note?: string | null },
    etag: string,
  ): Observable<WithEtag<ApplicationStateResult>> {
    return this.http
      .post<ApplicationStateResult>(
        `${this.jobBase(orgId, jobId)}/applications/${encodeURIComponent(applicationId)}/move`,
        {
          targetStageId: body.targetStageId,
          reasonCode: body.reasonCode || null,
          note: body.note?.trim() || null,
        },
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  reject(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: { reasonCode?: RejectionReasonCode | null; note?: string | null },
    etag: string,
  ): Observable<WithEtag<ApplicationStateResult>> {
    return this.http
      .post<ApplicationStateResult>(
        `${this.jobBase(orgId, jobId)}/applications/${encodeURIComponent(applicationId)}/reject`,
        { reasonCode: body.reasonCode || null, note: body.note?.trim() || null },
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  hire(orgId: string, jobId: string, applicationId: string, etag: string): Observable<WithEtag<ApplicationStateResult>> {
    return this.http
      .post<ApplicationStateResult>(
        `${this.jobBase(orgId, jobId)}/applications/${encodeURIComponent(applicationId)}/hire`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  reopen(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: { reasonCode?: ReopenReasonCode | null; note?: string | null },
    etag: string,
  ): Observable<WithEtag<ApplicationStateResult>> {
    return this.http
      .post<ApplicationStateResult>(
        `${this.jobBase(orgId, jobId)}/applications/${encodeURIComponent(applicationId)}/reopen`,
        { reasonCode: body.reasonCode || null, note: body.note?.trim() || null },
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }
}
