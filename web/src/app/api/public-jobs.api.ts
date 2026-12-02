import { HttpClient, HttpContext, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';
import { SKIP_AUTH } from '../core/http/http-tokens';
import { PublicJobDetail, PublicJobPage } from './models';

export interface PublicJobQuery {
  page?: number;
  pageSize?: number;
  q?: string;
  location?: string;
  workMode?: string;
}

/** Vagas publicas sao anonimas: sem Bearer, para preservar o cache publico do servidor. */
const anon = () => new HttpContext().set(SKIP_AUTH, true);

@Injectable({ providedIn: 'root' })
export class PublicJobsApi {
  private readonly http = inject(HttpClient);

  list(query: PublicJobQuery = {}): Observable<PublicJobPage> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(query)) {
      if (value !== undefined && value !== '') params = params.set(key, String(value));
    }
    return this.http.get<PublicJobPage>(`${environment.apiBaseUrl}/jobs`, { params, context: anon() });
  }

  get(id: string): Observable<PublicJobDetail> {
    return this.http.get<PublicJobDetail>(`${environment.apiBaseUrl}/jobs/${encodeURIComponent(id)}`, {
      context: anon(),
    });
  }
}
