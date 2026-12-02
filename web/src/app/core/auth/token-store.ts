import { Injectable } from '@angular/core';

/**
 * Guarda o refresh token SOMENTE em memoria (decisao vinculante M10, docs/M10_SPEC.md secao 6, Opcao A).
 * Nada em localStorage/sessionStorage: um XSS ou acesso ao perfil do navegador nao encontra credencial
 * persistente, e abas diferentes nunca compartilham (nem rotacionam em corrida) o mesmo token.
 * Consequencia aceita: recarregar a pagina exige novo login. Evolucao futura: cookie HttpOnly (backend).
 */
@Injectable({ providedIn: 'root' })
export class TokenStore {
  private refreshToken: string | null = null;

  read(): string | null {
    return this.refreshToken;
  }

  write(refreshToken: string): void {
    this.refreshToken = refreshToken;
  }

  clear(): void {
    this.refreshToken = null;
  }
}
