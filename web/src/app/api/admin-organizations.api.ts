import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';
import { Organization } from './models';

export interface OrganizationCreateRequest { name: string; slug: string; }

@Injectable({ providedIn: 'root' })
export class AdminOrganizationsApi {
  private readonly http = inject(HttpClient);
  list(): Observable<Organization[]> { return this.http.get<Organization[]>(`${environment.apiBaseUrl}/organizations`); }
  create(request: OrganizationCreateRequest): Observable<Organization> {
    return this.http.post<Organization>(`${environment.apiBaseUrl}/organizations`, request);
  }
}
