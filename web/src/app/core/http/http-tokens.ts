import { HttpContextToken } from '@angular/common/http';

/** Valor do ETag (com aspas, como o servidor enviou) a ser devolvido em If-Match na mutacao. */
export const IF_MATCH = new HttpContextToken<string | null>(() => null);

/** Marca requisicoes que nunca devem receber Bearer nem disparar refresh (login, refresh, etc.). */
export const SKIP_AUTH = new HttpContextToken<boolean>(() => false);

/** Evita laco: uma requisicao so e reenviada uma vez apos refresh. */
export const AUTH_RETRIED = new HttpContextToken<boolean>(() => false);

/** Endpoints que reautenticam por senha: 401 significa senha errada, nunca token vencido (sem refresh nem reenvio). */
export const SKIP_AUTH_RETRY = new HttpContextToken<boolean>(() => false);
