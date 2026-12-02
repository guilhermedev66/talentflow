# Revisão Independente de Segurança — Frontend Angular (M10)

- **Escopo analisado:** `web/src/**`, `web/angular.json`, `web/eslint.config.js`, `web/package.json`, `web/proxy.conf.json`, `.github/workflows/ci.yml` (commits `e65e489..6230bcd`).
- **Referências normativas:** `docs/M10_SPEC.md`, `docs/SECURITY.md`.
- **Metodologia:** Auditoria estática read-only linha a linha de todos os portais (Público, Autenticação, Candidato, Recrutador, Admin), núcleo de autenticação/interceptors/guards, configuração de build/lint/CI e verificação por testes de regressão Vitest (arquivos novos `web/src/app/**/m10-review-*.spec.ts`). Nenhuma alteração foi feita em `src/` ou em arquivos existentes de `web/`.
- **Limitação de ambiente (audit de dependências):** o sandbox não possui acesso de rede ao registro npm (`getaddrinfo EAI_AGAIN registry.npmjs.org` ao rodar `npm audit --omit=dev`). As dependências diretas de produção foram inspecionadas em `web/package.json` (apenas `@angular/*` 22.3.0, `rxjs` ~7.8.0 e `tslib` ^2.3.0) e o job CI já executa `npm audit --omit=dev --audit-level=high` (`.github/workflows/ci.yml:142`); a execução online de `npm audit` e `npm test -- --watch=false` deve ser confirmada no host/CI.

---

## Resumo Executivo

| Severidade | Quantidade | IDs |
|---|---|---|
| **BLOCKER** | 2 | **F1**, **F2** |
| **IMPORTANT** | 4 | **F3**, **F4**, **F5**, **F6** |
| **OPTIONAL** | 7 | **O1** – **O7** |

**Veredito:** **REPROVADO PARA RELEASE** até fechamento de **F1–F2 (BLOCKER)** e **F3–F6 (IMPORTANT)** (ou formalização explícita de aceite de risco com fechamento integral das mitigações pendentes no caso de F2).

---

## Matriz de Verificação do Checklist

| Item verificado | Resultado | Evidência principal |
|---|---|---|
| Armazenamento de tokens (sem access/refresh em `localStorage`/`sessionStorage`; refresh single-flight; logout) | **FALHA (F2, F4, F5, F6)** | Access token só em memória (`auth.service.ts:21`), mas refresh token gravado em `localStorage` (`token-store.ts:12-24`, viola `SECURITY.md:8`); single-flight existe por aba (`auth.service.ts:57-78`), mas colide entre abas; `restore()` redireciona em erro (F5); `logoutAll()` ausente e `logout()` dispara refresh espúrio (F6). |
| XSS (`innerHTML`, `bypassSecurityTrust*`, `[href]` dinâmico, `javascript:` URLs, `#token=` e limpeza de histórico) | **FALHA (F1)** / OK no restante | Zero ocorrências de `[innerHTML]`, `outerHTML`, `bypassSecurityTrust*`, `eval`, `new Function`, `document.write`. Apenas 2 `[href]` dinâmicos em `web/src`, ambos filtrados por `safeHttpUrl()` (`http:`/`https:`, sem `\`) e `rel="noopener noreferrer nofollow"` (`recruiter-application-detail.page.ts:154-157`, `recruiter-interviews-panel.ts:60-64`). `/confirmar-email` limpa `#token=` imediatamente (`confirm-email.ts:30`), **porém** `/aceitar-convite#token=` vaza o token para `?retorno=` via `authGuard` (**F1**). |
| CSRF / CORS | **OK** | Mesma origem em dev (`proxy.conf.json:2-3`) e prod (`environment.ts:4`, `apiBaseUrl: '/api'`); autenticação somente por header `Authorization: Bearer` (sem cookie → imune a CSRF clássico); `authInterceptor` não envia Bearer para origens externas (`http-interceptors.ts:17-19, 46`); backend CORS fail-closed. |
| Open redirect em `?retorno=` pós-login | **OK (O1)** | `LoginPage.safeReturnUrl()` (`login.ts:63-66`) exige prefixo `/`, bloqueia `//` e `\`, e usa `router.navigateByUrl()` (History API same-origin). Hardening adicional (caracteres de controle, `#`, loop `/entrar`) em **O1**. |
| Guards apenas como UX (autorização real no servidor) | **PARCIAL (F3)** | `authGuard`, `candidateGuard` e `orgGuard` (`guards.ts:7-28`) apenas redirecionam na UI; o servidor impõe RBAC/ownership/tenant real. Porém `OrgContext` não é limpo ao expirar sessão ou trocar de usuário (**F3**), vazando papéis/organizações em memória entre usuários na mesma sessão SPA. |
| Exposição de dados em mensagens de erro / telemetria | **OK** | `toApiError` (`api-error.ts:77-101`) descarta `detail`/corpo bruto/stack trace; UI renderiza catálogo pt-BR (`error-message.ts`, `admin-page-support.ts`, `candidate-util.ts`, `recruiter-errors.ts`); `fieldErrors` interpolados como texto puro em `field.ts:15`; zero `console.*` ou telemetria vazando segredos/PII. |
| `X-Organization-Id` vindo somente do contexto/URL | **OK** | `organizationInterceptor` (`http-interceptors.ts:30-35`) deriva o header exclusivamente do GUID na própria URL `/api/organizations/{guid}/...`, nunca de estado global mutável. Zero atribuições manuais fora do interceptor. |
| `ETag` / `If-Match` | **OK** | `etagInterceptor` (`http-interceptors.ts:38-42`) só envia `If-Match` quando `IF_MATCH` é passado explicitamente no `HttpContext` em métodos não-GET; nunca fabrica ETags. Portais candidato e recrutador observam `ETag` e oferecem recarregar em `412`/`428`. |
| Upload de currículo (cliente não é confiança) | **OK** | `validateResumeFile()` (`resumes-section.ts:12-16`) faz apenas pré-validação de UX (`.pdf`/`.docx`, ≤ 5 MB) documentando que o servidor valida conteúdo/magic bytes; downloads usam nome local seguro (`resumes-section.ts:121-127`, `recruiter-applications.api.ts:27-31`) e revogam `ObjectURL`. |
| Segredos no bundle / `environments` | **OK (O2)** | `environment.ts` e `environment.development.ts` contêm apenas `production` e `apiBaseUrl: '/api'`. Nenhum segredo, chave ou DSN encontrado em `web/src/` ou `web/public/`. Falta secret scan do `dist/` no CI (**O2**). |
| Dependências (`npm audit`) | **NÃO VERIFICADO OFFLINE (O2)** | Apenas 8 dependências diretas de produção (`web/package.json:15-24`). `npm audit` requer rede (bloqueada no sandbox); job `frontend` do CI executa `npm audit --omit=dev --audit-level=high` (`.github/workflows/ci.yml:142`). |
| CSP-friendly (sem inline scripts / `eval`) | **OK (O2, O7)** | `angular.json:58-61` define `inlineCritical: false` e `fonts.inline: false`; `index.html` sem scripts inline e com `<meta name="referrer" content="no-referrer">`; zero `eval`/`Function`. Regras ESLint anti-XSS e cabeçalho CSP/nonce no host estático pendentes para M11 (**O2**, **O7**). |
| Enumeração de contas na UI | **OK (O5)** | Login (`login.ts:55-56`), confirmação de e-mail (`confirm-email.ts:19`), aceite de convite (`accept-invite.ts:12`) e criação de convites (`invitations.ts:29`) usam mensagens uniformes. Cadastro mostra `409` genérico (trade-off aceito em `SECURITY.md:22`). Unificação 403/404 em `error-message.ts` em **O5**. |
| `Idempotency-Key` | **OK** | `ApplyFormComponent` (`apply-form.ts:75-104`) e `AssessmentRunPage` (`assessment-run.page.ts:124-125, 234-238`) geram UUID via `crypto.randomUUID()`, reutilizam em reenvio com corpo idêntico e rotacionam ao alterar qualquer campo. |
| Privacidade do recrutador (`RevealTo`: `details`/`contact`) e ausência de ranking automático | **OK** | `RecruiterApplicationDetailPage` (`recruiter-application-detail.page.ts:107-164`) exibe `contact` e `details` apenas quando presentes na resposta filtrada pelo servidor, e respeita anti-ancoragem nas avaliações. `RecruiterPipelinePage` (`recruiter-pipeline.page.ts:33-57`) ordena apenas por `stageEnteredAt` ou `appliedAt`; zero score/ranking automático ou `minScore` no frontend. |

---

## Findings — BLOCKER

### F1 (`BLOCKER`) — Vazamento do token de convite (`#token=`) para a query string `?retorno=` e histórico do navegador via `authGuard`

- **Arquivos e linhas:**
  - `web/src/app/app.routes.ts:14`
  - `web/src/app/core/auth/guards.ts:7-11`
  - `web/src/app/features/admin/accept-invite.ts:14-19, 28-30`
- **Evidência concreta:**
  - Em `web/src/app/app.routes.ts:14`, a rota `/aceitar-convite` está protegida por `canActivate: [authGuard]`:
    ```ts
    { path: 'aceitar-convite', title: 'Aceitar convite', canActivate: [authGuard], loadComponent: () => import('./features/admin/accept-invite').then((m) => m.AcceptInvitePage) },
    ```
  - Em `web/src/app/core/auth/guards.ts:10`, quando o usuário não está autenticado, `authGuard` redireciona copiando `state.url` integralmente para o parâmetro de query `retorno`:
    ```ts
    return inject(Router).createUrlTree(['/entrar'], { queryParams: { retorno: state.url } });
    ```
  - No Angular Router, `RouterStateSnapshot.url` serializa a árvore de URL **incluindo o fragment** (`#token=...`). Assim, quando um convidado não autenticado abre o link do e-mail `/aceitar-convite#token=<SEGREDO>`, o navegador é imediatamente redirecionado para:
    `/entrar?retorno=%2Faceitar-convite%23token%3D<SEGREDO>`
  - Além disso, o formulário de login embutido e a limpeza imediata `history.replaceState` já implementados em `AcceptInvitePage` (`web/src/app/features/admin/accept-invite.ts:14-19, 28-30`) **nunca chegam a executar** para usuários não autenticados porque o guard bloqueia o componente antes da ativação.
- **Impacto:**
  - Promove uma credencial de uso único de 256 bits do **fragment** (`#token=`, que nunca sai do navegador em requisições HTTP) para um **parâmetro de query** (`?retorno=...`).
  - O token em texto claro fica **persistido permanentemente no histórico do navegador** (acessível por `history.back()` mesmo após o aceite), exposto em `window.location.search`, e enviado em requisições HTTP / logs de acesso de reverse proxy caso o usuário recarregue ou salve a página `/entrar`.
  - Viola diretamente `docs/M10_SPEC.md:59` (*"Tokens de e-mail (confirmação/convite) chegam no fragment (`#token=`), nunca em query; a página lê, apaga o fragment com `history.replaceState`, faz POST com o token no corpo e descarta"*) e `docs/SECURITY.md:176-177`.
  - Adicionalmente, `authGuard` promove qualquer `#fragment` de qualquer rota protegida para `?retorno=`.
- **Correção recomendada:**
  1. Remover `canActivate: [authGuard]` da rota `aceitar-convite` em `web/src/app/app.routes.ts:14` para que `AcceptInvitePage` seja carregada diretamente, remova `#token=` via `history.replaceState` antes de qualquer navegação e mantenha o token apenas em memória durante o fluxo de login embutido.
  2. Como defesa em profundidade em `web/src/app/core/auth/guards.ts:10`, remover qualquer fragment de `state.url` antes de montar `retorno` (`const retorno = state.url.split('#')[0];`) e rejeitar `#` em `LoginPage.safeReturnUrl()` (`web/src/app/features/auth/login.ts:65`).
- **Teste de regressão (falhando):** `web/src/app/core/auth/m10-review-invite-token-leak.spec.ts`.

---

### F2 (`BLOCKER`) — Refresh token de longa duração (14 dias) persistido em `localStorage` (`tf.rt`), contrariando `docs/SECURITY.md:8`, com mitigações incompletas

- **Arquivos e linhas:**
  - `web/src/app/core/auth/token-store.ts:12-36`
  - `web/src/app/core/auth/auth.service.ts:57-78, 107`
- **Evidência concreta:**
  - `TokenStore.write()` (`web/src/app/core/auth/token-store.ts:12, 24`) grava o refresh token em `localStorage.setItem('tf.rt', refreshToken)` e `TokenStore.read()` (`:16`) o recupera de `localStorage`.
  - Embora `docs/M10_SPEC.md:57` tente registrar isso como risco residual aceito em M10 (pois o backend M1 retorna o refresh token no corpo JSON), essa implementação:
    1. Viola diretamente `docs/SECURITY.md:8` (*"JavaScript-accessible storage carries an XSS theft risk; deploy a frontend with a strict content security policy and avoid persistent local storage"*) e o requisito desta revisão (*"nada de access/refresh em localStorage/sessionStorage"*).
    2. Não entrega as próprias mitigações compensatórias listadas em `docs/M10_SPEC.md:57`: `logout-all` não existe (ver **F6**), não há cabeçalho CSP nem regras ESLint anti-XSS no repositório (ver **O2**, **O7**).
    3. Mantém corrida de revogação entre abas: `AuthService.inFlight` (`auth.service.ts:23`) é isolado por aba em memória, então duas abas abertas lendo o mesmo `localStorage['tf.rt']` ainda disparam `POST /api/auth/refresh` concorrentes com o mesmo token, acionando detecção de reuso e revogação da família no backend.
- **Impacto:**
  - Qualquer XSS transitório ou acesso local ao perfil do navegador em máquina compartilhada permite exfiltrar uma credencial persistente válida por até 14 dias, sobrevivendo ao fechamento da aba/navegador.
  - Corridas entre abas causam revogação indevida da família de sessão (DoS de sessão do usuário).
- **Correção recomendada:**
  - **Opção A (somente frontend, conformidade estrita imediata):** manter `TokenStore` exclusivamente em memória (sem gravar em `localStorage`/`sessionStorage`), aceitando reautenticação após reload até a entrega do cookie `HttpOnly`.
  - **Opção B (recomendada para produção — backend + frontend):** migrar o transporte do refresh token no backend (mesma origem) para cookie `HttpOnly; Secure; SameSite=Strict` com caminho restrito a `/api/auth`, removendo completamente o token do alcance de JavaScript.
  - Em ambos os casos, implementar `logoutAll()` (**F6**) e configurar CSP + regras ESLint anti-XSS (**O2**, **O7**).
- **Teste de regressão (falhando):** `web/src/app/core/auth/m10-review-token-storage.spec.ts`.

---

## Findings — IMPORTANT

### F3 (`IMPORTANT`) — Vazamento de cache cross-user no `OrgContext` após expiração de sessão, `AuthService.logout()` direto ou troca de conta

- **Arquivos e linhas:**
  - `web/src/app/core/auth/org-context.ts:11-28`
  - `web/src/app/core/auth/auth.service.ts:47-54, 80-95, 111-116`
  - `web/src/app/app.ts:35-38`
- **Evidência concreta:**
  - `OrgContext.organizations` (`org-context.ts:11-15`) mantém a lista de organizações e papéis (`OrganizationAdmin` / `Recruiter`) em cache indefinido até que `reset()` ou `load(true)` seja chamado.
  - O único ponto em todo o projeto que chama `org.reset()` é o clique no botão de logout do cabeçalho em `web/src/app/app.ts:36`.
  - `AuthService.clearSession()` (`auth.service.ts:111-116`), `AuthService.logout()` (`:80-95`) e `AuthService.login()` (`:47-54`) **nunca resetam `OrgContext`**.
- **Impacto:**
  - Se a sessão do Usuário A (`OrganizationAdmin` da Org 1) expira via falha no `refresh()` (`auth.service.ts:70`) ou é encerrada via `AuthService.logout()` fora de `App.logout()`, e o Usuário B faz login na mesma instância do SPA (ex.: máquina compartilhada ou troca de conta em `/entrar` ou `/aceitar-convite`):
    - `OrgContext.organizations()` continua expondo em memória os nomes, slugs, IDs e papéis das organizações do Usuário A.
    - `orgGuard` (`guards.ts:26`), `AdminNavComponent` (`admin-nav.ts:24`) e páginas de recrutador leem o papel `OrganizationAdmin` cacheado do Usuário A sem consultar `GET /api/organizations`, permitindo que o Usuário B passe pelos guards de rotas administrativas da Org 1 e veja controles administrativos na UI (o backend ainda bloqueia com 404, evitando mutação real, mas há vazamento de metadados de tenant e quebra de isolamento de estado de sessão no cliente).
- **Correção recomendada:**
  - Injetar `OrgContext` em `AuthService` e chamar `this.orgContext.reset()` dentro de `clearSession()` e ao concluir `login()` (ou em `apply()` sempre que o `user.id` mudar).
  - Adicionalmente, invalidar `OrgContext` após `OrgPickerPage.create()` (`org-picker.ts:73`) e `AcceptInvitePage.accept()` (`accept-invite.ts:43`) para evitar cache desatualizado ao abrir uma organização recém-criada ou recém-ingressada.
- **Teste de regressão (falhando):** `web/src/app/core/auth/m10-review-session-lifecycle.spec.ts`.

---

### F4 (`IMPORTANT`) — `authInterceptor` faz refresh e reenvio automático em `401` nos endpoints LGPD protegidos por senha (`/data-export`, `/deletion-request`), dobrando lockout/rate-limit, e `PrivacyPage` retém senha em erro

- **Arquivos e linhas:**
  - `web/src/app/core/http/http-interceptors.ts:57-72`
  - `web/src/app/api/candidate-profile.api.ts:70-76`
  - `web/src/app/features/candidate/engagement.pages.ts:340-399`
- **Evidência concreta:**
  - `POST /api/candidates/me/data-export` e `POST /api/candidates/me/deletion-request` validam a senha atual do candidato com `CheckPasswordSignInAsync(lockoutOnFailure: true)` e retornam `401 Unauthorized` em senha incorreta, sob limites estritos de taxa (`3/h` exportação, `3/dia` exclusão — `docs/SECURITY.md:48-49`).
  - `authInterceptor` (`http-interceptors.ts:58-69`) intercepta **qualquer** resposta `401` quando `auth.accessToken() !== null && !AUTH_RETRIED`, dispara `POST /api/auth/refresh` e **reenvia automaticamente a mesma requisição com a mesma senha incorreta**.
  - Em `web/src/app/features/candidate/engagement.pages.ts:396-399`, `PrivacyPage.fail()` não chama `this.clearPassword()` em caso de erro, mantendo a senha digitada no controle de formulário (contrariando `docs/M10_SPEC.md:61`: *"pedem a senha no momento e não a guardam"*).
- **Impacto:**
  - Um único erro de digitação da senha gera **2 tentativas falhas** contabilizadas contra o lockout do Identity e consome **2 das 3 tentativas diárias** de exclusão (ou 3/hora de exportação), além de rotacionar desnecessariamente o refresh token (e derrubar a sessão para `/entrar?motivo=sessao-expirada` se o refresh colidir ou falhar).
  - A senha em texto claro permanece no campo após falha da operação.
- **Correção recomendada:**
  1. Criar um `HttpContextToken<boolean>` (ex.: `SKIP_AUTH_RETRY`, padrão `false`) verificado em `authInterceptor` (`http-interceptors.ts:58-63`) para não executar `refresh()` nem reenvio em `401`, e ativá-lo em `CandidateProfileApi.exportData()` e `CandidateProfileApi.requestDeletion()` (`candidate-profile.api.ts:70-76`).
  2. Chamar `this.clearPassword()` também em `PrivacyPage.fail()` (`engagement.pages.ts:396-399`).
- **Teste de regressão (falhando):** `web/src/app/features/candidate/m10-review-privacy-reauth.spec.ts`.

---

### F5 (`IMPORTANT`) — `AuthService.restore()` no bootstrap redireciona para `/entrar?motivo=sessao-expirada` ao falhar com token expirado em vez de falhar silenciosamente como anônimo

- **Arquivos e linhas:**
  - `web/src/app/core/auth/auth.service.ts:38-45, 69-73`
  - `web/src/app/app.config.ts:34`
- **Evidência concreta:**
  - `docs/M10_SPEC.md:58` determina explicitamente: *"Restauração no bootstrap: `provideAppInitializer(AuthService.restore)` → refresh → `GET /api/auth/me`. **Falha silenciosa ⇒ anônimo.**"*
  - Contudo, `AuthService.restore()` (`auth.service.ts:41`) chama `this.refresh()` sem suprimir o redirecionamento, e `refresh()` (`:69-73`) executa incondicionalmente:
    ```ts
    catchError((error: unknown) => {
      this.clearSession();
      void this.router.navigate(['/entrar'], { queryParams: { motivo: 'sessao-expirada' } });
      return throwError(() => error);
    })
    ```
- **Impacto:**
  - Qualquer visitante com um refresh token expirado/revogado em `TokenStore` que abra uma rota pública (`/vagas`, `/vagas/:id`) ou um link sensível vindo de e-mail (`/confirmar-email#token=...`, `/aceitar-convite#token=...`) tem a navegação sequestrada para `/entrar?motivo=sessao-expirada` durante o `provideAppInitializer`.
  - No caso de `/confirmar-email#token=...`, desviar o bootstrap antes de `ConfirmEmailPage` montar interrompe a confirmação e a limpeza imediata de `#token=` no histórico.
- **Correção recomendada:**
  - Adicionar opção `{ redirectOnFailure?: boolean }` em `AuthService.refresh()` (padrão `true`) e passar `{ redirectOnFailure: false }` a partir de `restore()`, limpando a sessão silenciosamente sem chamar `router.navigate`.
- **Teste de regressão (falhando):** `web/src/app/core/auth/m10-review-session-lifecycle.spec.ts`.

---

### F6 (`IMPORTANT`) — `AuthService.logoutAll()` ausente e `AuthService.logout()` dispara `refresh()` espúrio e mantém tokens ativos durante a requisição

- **Arquivos e linhas:**
  - `web/src/app/core/auth/auth.service.ts:80-95`
  - `web/src/app/core/http/http-interceptors.ts:45-74`
- **Evidência concreta:**
  - `docs/M10_SPEC.md:57, 81` e `docs/SECURITY.md:9` exigem suporte a `logout-all` (`POST /api/auth/logout-all`) para revogar todas as famílias de sessão em outros dispositivos — inclusive citado como mitigação compensatória em `M10_SPEC.md:57`. Não existe nenhum método `logoutAll()` em `AuthService` nem ação correspondente na UI.
  - Em `AuthService.logout()` (`auth.service.ts:80-95`), a requisição `POST /api/auth/logout` passa pelo `authInterceptor` sem `SKIP_AUTH` e `clearSession()` só é executado no `finalize(done)` após a resposta HTTP:
    - Se o access token estiver a <15 s do vencimento (`isAccessTokenExpiring() === true`) ou já revogado (`401`), `authInterceptor` dispara `POST /api/auth/refresh` durante o logout (podendo inclusive falhar e disparar `router.navigate(['/entrar'], { queryParams: { motivo: 'sessao-expirada' } })`).
    - Enquanto o `POST /api/auth/logout` está em voo (ou se travar por rede), tanto o access token em memória quanto o refresh token no `TokenStore` permanecem presentes.
- **Impacto:**
  - Em caso de suspeita de comprometimento de dispositivo/token, o usuário não consegue revogar todas as sessões ativas pelo frontend.
  - Logout próximo da expiração gera tráfego espúrio de refresh, rotação desnecessária e janela onde as credenciais locais permanecem válidas enquanto a chamada HTTP não conclui.
- **Correção recomendada:**
  1. Em `AuthService.logout()`, capturar `accessToken` e `refreshToken` em variáveis locais, executar imediatamente `clearSession()` (incluindo `orgContext.reset()`) e enviar `POST /api/auth/logout` com header `Authorization: Bearer <captured>` explícito e `SKIP_AUTH: true`, impedindo refresh/retry durante logout.
  2. Implementar `AuthService.logoutAll(): Observable<void>` chamando `POST /api/auth/logout-all` com o mesmo padrão seguro e expor a ação na interface autenticada.
- **Teste de regressão (falhando):** `web/src/app/core/auth/m10-review-session-lifecycle.spec.ts`.

---

## Findings — OPTIONAL (Defesa em Profundidade / Hardening M11)

- **O1 — Endurecimento de `LoginPage.safeReturnUrl()` (`web/src/app/features/auth/login.ts:63-66`):**
  Embora `router.navigateByUrl()` opere via History API (same-origin), `safeReturnUrl()` atualmente aceita caracteres de controle ASCII (`\t`, `\r`, `\n`), fragmentos (`#...`) e auto-redirecionamento para `/entrar`. Rejeitar `/[\u0000-\u001f\u007f#]/` e prefixo `/entrar` elimina loops e discrepâncias de parser.
- **O2 — Guardrails estáticos de XSS no ESLint e secret scan do bundle `dist/` no CI (`web/eslint.config.js:1-41`, `.github/workflows/ci.yml:121-142`):**
  Não há nenhum uso inseguro hoje no código, mas `web/eslint.config.js` ainda não possui regras bloqueando `bypassSecurityTrust*`, `[innerHTML]`, `eval` e `new Function` (previstas para M11 em `M10_SPEC.md:66`). No CI (`.github/workflows/ci.yml:121-142`), adicionar `gitleaks` sobre `web/dist/` após `npm run build` (`M10_SPEC.md:62, 102`) e acompanhar também vulnerabilidades `moderate` no `npm audit`.
- **O3 — `PublicJobsApi` envia `Authorization: Bearer` em rotas públicas anônimas (`web/src/app/api/public-jobs.api.ts:19-29`):**
  Adicionar `SKIP_AUTH: true` em `GET /api/jobs` e `GET /api/jobs/:id` evita envio desnecessário de JWT em consultas públicas e preserva o cache `max-age=30` do backend (`SECURITY.md:64`).
- **O4 — Endurecimento de `safeHttpUrl()` para `meetingUrl` (`web/src/app/features/recruiter/recruiter-validators.ts:44-54`, `recruiter-interviews-panel.ts:60-65`):**
  Rejeitar URLs com credenciais (`uri.username || uri.password`) em `safeHttpUrl()` e exigir exclusivamente `https:` ao renderizar `meetingUrl`, espelhando `MeetingUrlRules` do backend.
- **O5 — Unificação de mensagem `403`/`404` em `errorMessage()` (`web/src/app/core/http/error-message.ts:14-15`, `web/src/app/core/i18n/pt-br.ts:40-41`):**
  `admin-page-support.ts:9` já unifica `not_found` e `forbidden`, enquanto `pt-br.ts:40-41` diferencia os textos. Unificar alinha 100% com `docs/M10_SPEC.md:90`.
- **O6 — Limpeza da senha em `AcceptInvitePage.loginAndAccept()` (`web/src/app/features/admin/accept-invite.ts:35-39`) e invalidação de `OrgContext` pós-mutação (`org-picker.ts:73`, `accept-invite.ts:43`):**
  Resetar `loginForm.controls.password` após submit (sucesso ou erro) e chamar `orgContext.reset()` após criar organização ou aceitar convite.
- **O7 — Política CSP no host estático / reverse proxy e migração para `ngCspNonce` (`web/angular.json:58`, `web/src/index.html:8`):**
  O build já é CSP-friendly (`inlineCritical: false`, `fonts.inline: false`, zero scripts inline). Garantir em deploy que o reverse proxy emita os cabeçalhos CSP/HSTS/`X-Content-Type-Options`/`Referrer-Policy` de `docs/M10_SPEC.md:67`, evoluindo para `ngCspNonce`/`autoCsp` no M11 para remover `'unsafe-inline'` em `style-src`.

---

## Testes de Regressão Criados (devem falhar antes das correções)

1. `web/src/app/core/auth/m10-review-invite-token-leak.spec.ts` — cobre **F1 (BLOCKER)**.
2. `web/src/app/core/auth/m10-review-token-storage.spec.ts` — cobre **F2 (BLOCKER)**.
3. `web/src/app/core/auth/m10-review-session-lifecycle.spec.ts` — cobre **F3, F5, F6 (IMPORTANT)**.
4. `web/src/app/features/candidate/m10-review-privacy-reauth.spec.ts` — cobre **F4 (IMPORTANT)**.

Comando para validação no host:
```bash
cd web && npm test -- --watch=false
```

---

## Reverificação final

- **Commit analisado:** `18f298d` (diff `e65e489..18f298d`, com foco nas correções de `6230bcd..18f298d` em `web/`, `docs/M10_SPEC.md` e `docs/SECURITY.md`).
- **Veredito:** **PASS — 0 BLOCKER / 0 IMPORTANT** (O1 também foi fechado; O2–O7 permanecem como hardening opcional de M11).

### Verificação item a item (F1–F6)

| ID | Severidade original | Status | Evidência verificada no código (`18f298d`) |
|---|---|---|---|
| **F1** | BLOCKER | **FECHADO** | `canActivate: [authGuard]` removido de `/aceitar-convite` em `web/src/app/app.routes.ts:14` (o componente `AcceptInvitePage` já lê `#token=`, apaga imediatamente o fragment via `history.replaceState` e exibe login embutido se anônimo). `authGuard` agora remove `#fragment` antes de montar `?retorno=` (`web/src/app/core/auth/guards.ts:10`: `state.url.split('#')[0]`). `LoginPage.safeReturnUrl()` (`web/src/app/features/auth/login.ts:63-70`) também fecha **O1**, rejeitando `//`, `\`, caracteres de controle, `#` e loops em `/entrar`. |
| **F2** | BLOCKER | **FECHADO** | `TokenStore` (`web/src/app/core/auth/token-store.ts:10-24`) mantém o refresh token exclusivamente em campo privado em memória (`private refreshToken: string | null = null`). Varredura global em `web/src/` (excluindo `*.spec.ts`) confirma **zero** usos de `localStorage`, `sessionStorage`, `indexedDB`, `document.cookie`, `caches` ou logging de tokens (`console.error` existe apenas no bootstrap em `web/src/main.ts:6`). `docs/M10_SPEC.md:57-60` e `docs/SECURITY.md:272-275` documentam a decisão vinculante (Opção A) e a evolução futura para cookie `HttpOnly`. |
| **F3** | IMPORTANT | **FECHADO** | `AuthService` injeta `OrgContext` (`web/src/app/core/auth/auth.service.ts:20`), executa `this.orgContext.reset()` em `clearSession()` (`:134` — cobrindo `logout`, `logoutAll`, falha de `refresh`, ausência de refresh token e falha de `restore`) e também em `login()` sempre que `this.user()?.id !== result.user?.id` (`:55`). `App.logout()` (`web/src/app/app.ts:34-36`) delega integralmente ao `AuthService`. |
| **F4** | IMPORTANT | **FECHADO** | `SKIP_AUTH_RETRY` criado em `web/src/app/core/http/http-tokens.ts:13`, checado em `authInterceptor` (`web/src/app/core/http/http-interceptors.ts:63`) para bloquear `refresh()`/reenvio em `401`, e aplicado em `CandidateProfileApi.exportData()` e `requestDeletion()` (`web/src/app/api/candidate-profile.api.ts:71-80`). `PrivacyPage.fail()` (`web/src/app/features/candidate/engagement.pages.ts:397`) agora executa `this.clearPassword()` também em erro. |
| **F5** | IMPORTANT | **FECHADO** | `AuthService.restore()` (`web/src/app/core/auth/auth.service.ts:43`) chama `this.refresh({ redirectOnFailure: false })`, e `refresh()` (`:63-80`) só navega para `/entrar?motivo=sessao-expirada` quando `redirect === true`. Falha no bootstrap cai silenciosamente em anônimo sem interromper rotas públicas nem links de e-mail. |
| **F6** | IMPORTANT | **FECHADO** | `AuthService.logout()` e `AuthService.logoutAll()` (`web/src/app/core/auth/auth.service.ts:88-113`) capturam `accessToken`/`refreshToken`, limpam memória e `OrgContext` imediatamente via `clearSession()`, navegam para `/` e enviam `POST /api/auth/logout` ou `POST /api/auth/logout-all` com `SKIP_AUTH: true` e header `Authorization: Bearer <accessToken>` explícito (sem disparar `refresh()` nem retry). Ação `Sair de todos os dispositivos` exposta no cabeçalho (`web/src/app/app.ts:21, 38-40`, `web/src/app/core/i18n/pt-br.ts:12`). |

### Verificação de regressões e integridade dos testes
- **Regressões:** nenhuma regressão identificada em fluxos de redirecionamento (sem loops em `/entrar` ou `/`), guards (`authGuard`, `candidateGuard`, `orgGuard` preservados; `/aceitar-convite` mantém controle de sessão no componente e autorização real no servidor) ou mensagens de erro (sem exposição de stack/detalhe cru).
- **Integridade dos testes (`git diff --stat 6230bcd..18f298d -- 'web/src/**/*.spec.ts'`):** nenhum teste existente foi modificado ou afrouxado; os 4 arquivos `m10-review-*.spec.ts` foram incorporados exatamente como escritos na revisão original, preservando todas as asserções de F1–F6.
- **Pendências remanescentes:** **0 BLOCKER, 0 IMPORTANT**. Apenas itens `OPTIONAL` (**O2–O7**) registrados para hardening de M11 (regras ESLint anti-XSS, secret scan do `dist/` no CI, `SKIP_AUTH` em `PublicJobsApi`, endurecimento de `safeHttpUrl` para `meetingUrl`, unificação 403/404 em `pt-br.ts`, limpeza da senha em `AcceptInvitePage` / invalidação pós-criação de org, e cabeçalhos CSP/`ngCspNonce` em deploy).

