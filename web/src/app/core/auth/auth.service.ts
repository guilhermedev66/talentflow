import { HttpClient, HttpContext } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { Observable, catchError, finalize, firstValueFrom, map, of, shareReplay, switchMap, tap, throwError } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthResult, UserProfile } from '../../api/models';
import { SKIP_AUTH } from '../http/http-tokens';
import { TokenStore } from './token-store';

const API = environment.apiBaseUrl;
/** Renova um pouco antes de expirar para nao depender de um 401. */
const EXPIRY_SKEW_MS = 15_000;

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private readonly store = inject(TokenStore);

  /** Access token: SO em memoria. Nunca em storage, URL ou log. */
  private readonly token = signal<string | null>(null);
  private expiresAt = 0;
  private inFlight: Observable<void> | null = null;

  readonly user = signal<UserProfile | null>(null);
  readonly isAuthenticated = computed(() => this.user() !== null);
  readonly isCandidate = computed(() => this.user()?.globalRole === 'Candidate');

  accessToken(): string | null {
    return this.token();
  }

  isAccessTokenExpiring(now = Date.now()): boolean {
    return this.token() !== null && now >= this.expiresAt - EXPIRY_SKEW_MS;
  }

  /** Chamado uma vez no bootstrap (provideAppInitializer): restaura a sessao pelo refresh token. */
  async restore(): Promise<void> {
    if (!this.store.read()) return;
    try {
      await firstValueFrom(this.refresh().pipe(switchMap(() => this.loadMe())));
    } catch {
      this.clearSession();
    }
  }

  login(email: string, password: string): Observable<UserProfile> {
    return this.http
      .post<AuthResult>(`${API}/auth/login`, { email, password }, { context: new HttpContext().set(SKIP_AUTH, true) })
      .pipe(
        tap((result) => this.apply(result)),
        map((result) => result.user),
      );
  }

  /** Refresh unico em voo: chamadas concorrentes compartilham a MESMA requisicao (evita reuso do token rotacionado). */
  refresh(): Observable<void> {
    if (this.inFlight) return this.inFlight;
    const refreshToken = this.store.read();
    if (!refreshToken) {
      this.clearSession();
      return throwError(() => new Error('no_refresh_token'));
    }
    this.inFlight = this.http
      .post<AuthResult>(`${API}/auth/refresh`, { refreshToken }, { context: new HttpContext().set(SKIP_AUTH, true) })
      .pipe(
        tap((result) => this.apply(result)),
        map(() => undefined),
        catchError((error: unknown) => {
          this.clearSession();
          void this.router.navigate(['/entrar'], { queryParams: { motivo: 'sessao-expirada' } });
          return throwError(() => error);
        }),
        finalize(() => (this.inFlight = null)),
        shareReplay({ bufferSize: 1, refCount: false }),
      );
    return this.inFlight;
  }

  logout(): Observable<void> {
    const refreshToken = this.store.read();
    const done = () => {
      this.clearSession();
      void this.router.navigate(['/']);
    };
    if (!refreshToken) {
      done();
      return of(undefined);
    }
    return this.http.post<void>(`${API}/auth/logout`, { refreshToken }).pipe(
      catchError(() => of(undefined)),
      map(() => undefined),
      finalize(done),
    );
  }

  private loadMe(): Observable<void> {
    return this.http.get<UserProfile>(`${API}/auth/me`).pipe(
      tap((user) => this.user.set(user)),
      map(() => undefined),
    );
  }

  private apply(result: AuthResult): void {
    this.token.set(result.tokens.accessToken);
    this.expiresAt = Date.parse(result.tokens.accessTokenExpiresAt);
    this.store.write(result.tokens.refreshToken);
    this.user.set(result.user ?? this.user());
  }

  private clearSession(): void {
    this.token.set(null);
    this.expiresAt = 0;
    this.user.set(null);
    this.store.clear();
  }
}
