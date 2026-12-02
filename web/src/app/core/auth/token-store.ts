import { Injectable } from '@angular/core';

/**
 * Armazena SOMENTE o refresh token (o access token vive apenas em memoria no AuthService).
 * Decisao (docs/M10_SPEC.md secao 6): o backend devolve o refresh no corpo JSON (sem cookie HttpOnly),
 * entao o SPA precisa guarda-lo para sobreviver a recarregar a pagina. localStorage (e nao sessionStorage)
 * porque abas duplicadas copiariam o mesmo token e a rotacao com deteccao de reuso revogaria a familia.
 * O risco (leitura por XSS) e mitigado por CSP estrita, rotacao a cada uso e revogacao por reuso.
 */
@Injectable({ providedIn: 'root' })
export class TokenStore {
  private static readonly KEY = 'tf.rt';

  read(): string | null {
    try {
      return localStorage.getItem(TokenStore.KEY);
    } catch {
      return null;
    }
  }

  write(refreshToken: string): void {
    try {
      localStorage.setItem(TokenStore.KEY, refreshToken);
    } catch {
      /* armazenamento indisponivel: a sessao dura ate recarregar */
    }
  }

  clear(): void {
    try {
      localStorage.removeItem(TokenStore.KEY);
    } catch {
      /* noop */
    }
  }
}
