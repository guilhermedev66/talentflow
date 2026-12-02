import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export interface AuditEventItem { at: string; action: string; targetType: string | null; targetId: string | null; actorUserId: string | null; }
export interface AuditEventsPage { from: string; to: string; items: AuditEventItem[]; nextCursor: string | null; }
export interface AuditQuery { from: string; to: string; cursor?: string; pageSize: number; }
@Injectable({ providedIn: 'root' })
export class AdminAuditApi {
  private readonly http = inject(HttpClient);
  list(orgId: string, query: AuditQuery): Observable<AuditEventsPage> {
    let params = new HttpParams().set('from', query.from).set('to', query.to).set('pageSize', query.pageSize);
    if (query.cursor) params = params.set('cursor', query.cursor);
    return this.http.get<AuditEventsPage>(`${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/audit-events`, { params });
  }
}
