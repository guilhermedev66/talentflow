import { HttpClient, HttpContext, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { IF_MATCH } from '../core/http/http-tokens';
import {
  InterviewerPage,
  RecruiterInterviewView,
  RescheduleInterviewRequest,
  ScheduleInterviewRequest,
  WithEtag,
} from './recruiter-models';

function withEtag<T>(res: HttpResponse<T>): WithEtag<T> {
  return { data: res.body as T, etag: res.headers.get('ETag') };
}

function ifMatchContext(etag: string): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

/**
 * Cliente tipado de entrevistas e diretorio minimo de entrevistadores (M7).
 * Rotas de entrevistas possuem [StrictQuery] no backend: nenhuma query string e enviada.
 */
@Injectable({ providedIn: 'root' })
export class RecruiterInterviewsApi {
  private readonly http = inject(HttpClient);

  private base(orgId: string, jobId: string, applicationId: string): string {
    return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/jobs/${encodeURIComponent(jobId)}/applications/${encodeURIComponent(applicationId)}/interviews`;
  }

  listInterviewers(orgId: string, page = 1, pageSize = 50): Observable<InterviewerPage> {
    const params = new HttpParams().set('page', page).set('pageSize', pageSize);
    return this.http.get<InterviewerPage>(
      `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/interviewers`,
      { params },
    );
  }

  list(orgId: string, jobId: string, applicationId: string): Observable<RecruiterInterviewView[]> {
    return this.http.get<RecruiterInterviewView[]>(this.base(orgId, jobId, applicationId));
  }

  get(
    orgId: string,
    jobId: string,
    applicationId: string,
    interviewId: string,
  ): Observable<WithEtag<RecruiterInterviewView>> {
    return this.http
      .get<RecruiterInterviewView>(`${this.base(orgId, jobId, applicationId)}/${encodeURIComponent(interviewId)}`, {
        observe: 'response',
      })
      .pipe(map(withEtag));
  }

  schedule(
    orgId: string,
    jobId: string,
    applicationId: string,
    body: ScheduleInterviewRequest,
  ): Observable<WithEtag<RecruiterInterviewView>> {
    return this.http
      .post<RecruiterInterviewView>(this.base(orgId, jobId, applicationId), body, { observe: 'response' })
      .pipe(map(withEtag));
  }

  reschedule(
    orgId: string,
    jobId: string,
    applicationId: string,
    interviewId: string,
    body: RescheduleInterviewRequest,
    etag: string,
  ): Observable<WithEtag<RecruiterInterviewView>> {
    return this.http
      .post<RecruiterInterviewView>(
        `${this.base(orgId, jobId, applicationId)}/${encodeURIComponent(interviewId)}/reschedule`,
        body,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  cancel(
    orgId: string,
    jobId: string,
    applicationId: string,
    interviewId: string,
    etag: string,
  ): Observable<WithEtag<RecruiterInterviewView>> {
    return this.http
      .post<RecruiterInterviewView>(
        `${this.base(orgId, jobId, applicationId)}/${encodeURIComponent(interviewId)}/cancel`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }

  complete(
    orgId: string,
    jobId: string,
    applicationId: string,
    interviewId: string,
    etag: string,
  ): Observable<WithEtag<RecruiterInterviewView>> {
    return this.http
      .post<RecruiterInterviewView>(
        `${this.base(orgId, jobId, applicationId)}/${encodeURIComponent(interviewId)}/complete`,
        null,
        { observe: 'response', context: ifMatchContext(etag) },
      )
      .pipe(map(withEtag));
  }
}
