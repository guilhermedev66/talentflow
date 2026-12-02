import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export interface OrganizationMember { id: string; userId: string; email: string; displayName: string; role: string; createdAt: string; }
@Injectable({ providedIn: 'root' })
export class AdminMembersApi {
  private readonly http = inject(HttpClient);
  list(orgId: string): Observable<OrganizationMember[]> {
    return this.http.get<OrganizationMember[]>(`${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/members`);
  }
  remove(orgId: string, membershipId: string): Observable<void> {
    return this.http.delete<void>(`${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}/members/${encodeURIComponent(membershipId)}`);
  }
}
