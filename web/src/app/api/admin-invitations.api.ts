import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export interface Invitation { id: string; email: string; role: string; status: string; expiresAt: string; createdAt: string; }
export interface InvitationPage { items: Invitation[]; page: number; pageSize: number; hasMore: boolean; }
export interface CreateInvitationRequest { email: string; role: 'Recruiter'; }
@Injectable({ providedIn: 'root' })
export class AdminInvitationsApi {
  private readonly http = inject(HttpClient);
  private orgBase(orgId: string): string { return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/invitations`; }
  list(orgId: string, page = 1, pageSize = 20): Observable<InvitationPage> {
    return this.http.get<InvitationPage>(this.orgBase(orgId), { params: new HttpParams().set('page', page).set('pageSize', pageSize) });
  }
  create(orgId: string, request: CreateInvitationRequest): Observable<Invitation> { return this.http.post<Invitation>(this.orgBase(orgId), request); }
  revoke(orgId: string, invitationId: string): Observable<Invitation> {
    return this.http.post<Invitation>(`${this.orgBase(orgId)}/${encodeURIComponent(invitationId)}/revoke`, {});
  }
  accept(token: string): Observable<{ accepted: boolean }> {
    return this.http.post<{ accepted: boolean }>(`${environment.apiBaseUrl}/invitations/accept`, { token });
  }
}
