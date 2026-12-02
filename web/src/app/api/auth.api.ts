import { HttpClient, HttpContext } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';
import { SKIP_AUTH } from '../core/http/http-tokens';
import { UserProfile } from './models';

const API = environment.apiBaseUrl;
const anon = () => ({ context: new HttpContext().set(SKIP_AUTH, true) });

/** Endpoints publicos de /api/auth (login/refresh/logout ficam no AuthService). */
@Injectable({ providedIn: 'root' })
export class AuthApi {
  private readonly http = inject(HttpClient);

  register(body: { email: string; password: string; displayName: string }): Observable<UserProfile> {
    return this.http.post<UserProfile>(`${API}/auth/register`, body, anon());
  }

  confirmEmail(token: string): Observable<{ confirmed: boolean }> {
    return this.http.post<{ confirmed: boolean }>(`${API}/auth/confirm-email`, { token }, anon());
  }

  resendConfirmation(email: string): Observable<{ accepted: boolean }> {
    return this.http.post<{ accepted: boolean }>(`${API}/auth/resend-confirmation`, { email }, anon());
  }
}
