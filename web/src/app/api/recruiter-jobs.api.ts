import { HttpClient, HttpContext, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { IF_MATCH } from '../core/http/http-tokens';
import {
  JobRequirement,
  JobRequirementRequest,
  JobStatus,
  JobStatusHistoryItem,
  JobTransitionAction,
  JobWriteRequest,
  PagedResult,
  RecruiterJob,
  RecruiterJobDetail,
  WithEtag,
} from './recruiter-models';

function withEtag<T>(res: HttpResponse<T>): WithEtag<T> {
  return { data: res.body as T, etag: res.headers.get('ETag') };
}

function ifMatchContext(etag: string): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

/** Cliente tipado de vagas da organizacao (M3). X-Organization-Id e derivado da URL pelo interceptor. */
@Injectable({ providedIn: 'root' })
export class RecruiterJobsApi {
  private readonly http = inject(HttpClient);

  private base(orgId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/jobs`;
  }

  list(
    orgId: string,
    query: { page?: number; pageSize?: number; status?: JobStatus | '' } = {},
  ): Observable<PagedResult<RecruiterJob>> {
    let params = new HttpParams();
    if (query.page) params = params.set('page', query.page);
    if (query.pageSize) params = params.set('pageSize', query.pageSize);
    if (query.status) params = params.set('status', query.status);
    return this.http.get<PagedResult<RecruiterJob>>(this.base(orgId), { params });
  }

  get(orgId: string, jobId: string): Observable<WithEtag<RecruiterJobDetail>> {
    return this.http
      .get<RecruiterJobDetail>(`${this.base(orgId)}/${encodeURIComponent(jobId)}`, { observe: 'response' })
      .pipe(map(withEtag));
  }

  create(orgId: string, body: JobWriteRequest): Observable<WithEtag<RecruiterJob>> {
    return this.http
      .post<RecruiterJob>(this.base(orgId), body, { observe: 'response' })
      .pipe(map(withEtag));
  }

  update(orgId: string, jobId: string, body: JobWriteRequest, etag: string): Observable<WithEtag<RecruiterJob>> {
    return this.http
      .put<RecruiterJob>(`${this.base(orgId)}/${encodeURIComponent(jobId)}`, body, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map(withEtag));
  }

  transition(
    orgId: string,
    jobId: string,
    action: JobTransitionAction,
    reason: string | null,
    etag: string,
  ): Observable<WithEtag<RecruiterJob>> {
    return this.http
      .post<RecruiterJob>(
        `${this.base(orgId)}/${encodeURIComponent(jobId)}/${action}`,
        { reason: reason?.trim() || null },
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  history(orgId: string, jobId: string, page = 1, pageSize = 20): Observable<PagedResult<JobStatusHistoryItem>> {
    const params = new HttpParams().set('page', page).set('pageSize', pageSize);
    return this.http.get<PagedResult<JobStatusHistoryItem>>(
      `${this.base(orgId)}/${encodeURIComponent(jobId)}/history`,
      { params },
    );
  }

  addRequirement(
    orgId: string,
    jobId: string,
    body: JobRequirementRequest,
    etag: string,
  ): Observable<WithEtag<JobRequirement>> {
    return this.http
      .post<JobRequirement>(`${this.base(orgId)}/${encodeURIComponent(jobId)}/requirements`, body, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map(withEtag));
  }

  updateRequirement(
    orgId: string,
    jobId: string,
    reqId: string,
    body: JobRequirementRequest,
    etag: string,
  ): Observable<WithEtag<JobRequirement>> {
    return this.http
      .put<JobRequirement>(
        `${this.base(orgId)}/${encodeURIComponent(jobId)}/requirements/${encodeURIComponent(reqId)}`,
        body,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  deleteRequirement(orgId: string, jobId: string, reqId: string, etag: string): Observable<{ etag: string | null }> {
    return this.http
      .delete<void>(`${this.base(orgId)}/${encodeURIComponent(jobId)}/requirements/${encodeURIComponent(reqId)}`, {
        observe: 'response',
        context: ifMatchContext(etag),
      })
      .pipe(map((res) => ({ etag: res.headers.get('ETag') })));
  }
}
