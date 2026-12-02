import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { environment } from '../../../environments/environment';
import { Organization } from '../../api/models';

/** Memberships do usuario (fonte: GET /api/organizations). O papel exibido NUNCA autoriza nada no servidor. */
@Injectable({ providedIn: 'root' })
export class OrgContext {
  private readonly http = inject(HttpClient);
  readonly organizations = signal<Organization[] | null>(null);

  async load(force = false): Promise<Organization[]> {
    const cached = this.organizations();
    if (cached && !force) return cached;
    const list = await firstValueFrom(this.http.get<Organization[]>(`${environment.apiBaseUrl}/organizations`));
    this.organizations.set(list);
    return list;
  }

  async roleIn(orgId: string): Promise<string | null> {
    try {
      const list = await this.load();
      return list.find((o) => o.id === orgId)?.role ?? null;
    } catch {
      return null;
    }
  }

  reset(): void {
    this.organizations.set(null);
  }
}
