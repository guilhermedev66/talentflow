import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { ApplicationDetail, ApplicationSummary, ApplyInput, Page, Versioned, ifMatch, versioned } from './candidate-types';

const API = environment.apiBaseUrl;

/** UUID por tentativa de envio; reutilizado em reenvio do MESMO formulario (backend: 24h, escopo usuario+vaga). */
export function newIdempotencyKey(): string {
  return crypto.randomUUID();
}

@Injectable({ providedIn: 'root' })
export class CandidateApplicationsApi {
  private readonly http = inject(HttpClient);

  apply(jobId: string, input: ApplyInput, idempotencyKey: string): Observable<ApplicationSummary> {
    return this.http.post<ApplicationSummary>(`${API}/jobs/${encodeURIComponent(jobId)}/applications`, input, {
      headers: new HttpHeaders({ 'Idempotency-Key': idempotencyKey }),
    });
  }

  list(page = 1, pageSize = 20, status?: 'Active' | 'Withdrawn'): Observable<Page<ApplicationSummary>> {
    let params = new HttpParams().set('page', page).set('pageSize', pageSize);
    if (status) params = params.set('status', status);
    return this.http.get<Page<ApplicationSummary>>(`${API}/candidates/me/applications`, { params });
  }

  get(id: string): Observable<Versioned<ApplicationDetail>> {
    return this.http
      .get<ApplicationDetail>(`${API}/candidates/me/applications/${encodeURIComponent(id)}`, { observe: 'response' })
      .pipe(map(versioned));
  }

  withdraw(id: string, etag: string | null, reason: string | null): Observable<Versioned<ApplicationSummary>> {
    return this.http
      .post<ApplicationSummary>(
        `${API}/candidates/me/applications/${encodeURIComponent(id)}/withdraw`,
        { reason },
        { observe: 'response', context: ifMatch(etag) },
      )
      .pipe(map(versioned));
  }
}
