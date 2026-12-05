# TalentFlow — Handoff do Frontend Angular para Reskin (Orca)

Este documento entrega ao **Orca** a fundação funcional completa do frontend em `web/`, construída sobre Angular 22.3 com integração real à API `.NET` (`src/TalentFlow.Api`). O objetivo é permitir a definição e aplicação da identidade visual definitiva (tipografia, paleta, layout, componentes de UI) **sem quebrar contratos de API, regras de domínio, acessibilidade ou invariantes de segurança**.

Fontes de verdade complementares:
- Arquitetura e decisões do frontend: `docs/M10_SPEC.md`
- Contratos REST e códigos de erro: `docs/API_CONTRACTS.md`
- Regras de negócio (anti-ancoragem, sem ranking, privacidade): `docs/DOMAIN_RULES.md`
- Requisitos e limites de segurança: `docs/SECURITY.md` e `docs/security/M10_FRONTEND_REVIEW.md`
- Execução E2E real (Playwright + API + Postgres + Mailpit): `docs/E2E.md`

---

## 1. Visão, Stack, Versões e Como Rodar

### Stack e versões (`web/package.json`)
- **Framework:** Angular `^22.3.0` (CLI `^22.3.0`, builder `@angular/build:application`, standalone components, **signals**, controle de fluxo `@if`/`@for`/`@switch`, sem NgModules, sem SSR).
- **Linguagem e reatividade:** TypeScript `~6.0.2` (`strict`, `noImplicitReturns`, `noPropertyAccessFromIndexSignature`, `noImplicitOverride`), RxJS `~7.8.0`, `tslib ^2.3.0`.
- **Estilos:** SCSS com tokens centralizados em CSS custom properties (`web/src/styles.scss`).
- **Qualidade e testes:**
  - Unitários: **Vitest `^5.0.0`** via `@angular/build:unit-test` (`ng test`) + `jsdom ^31.0.0`.
  - E2E: **Playwright `^1.65.2`** (`web/playwright.config.ts`, `web/e2e/portal.spec.ts`).
  - Lint/formatação: `eslint ^10.14.0`, `angular-eslint 22.8.0` (inclui `templateRecommended` e `templateAccessibility`), `typescript-eslint 8.72.2`, `prettier ^3.8.1`.
- **Node/npm:** `packageManager: npm@12.0.2`, CI rodando em Node `24` (`.github/workflows/ci.yml`).
- **Dependências diretas de produção:** somente 8 pacotes (`@angular/*`, `rxjs`, `tslib`) — sem bibliotecas externas de UI ou CSS carregadas no bundle.

### Ambientes e proxy (mesma origem)
- `web/src/environments/environment.ts` (produção) e `web/src/environments/environment.development.ts` (desenvolvimento) contêm **exclusivamente** `{ production, apiBaseUrl: '/api' }`. Nenhum segredo, chave ou host externo entra no bundle.
- Em desenvolvimento, `web/proxy.conf.json` encaminha `/api` e `/health` para `http://localhost:5026` (`changeOrigin: false`), mantendo SPA e API na mesma origem (sem CORS).
- Em produção, o SPA estático (`web/dist/talentflow-web`) e a API devem ser publicados atrás do mesmo reverse proxy (`/api` → API `.NET`).

### Comandos do dia a dia
```bash
# 1. Instalar dependências
cd web && npm ci

# 2. Subir o dev server (requer API rodando em http://localhost:5026)
npm start

# 3. Lint (TypeScript + templates HTML + acessibilidade)
npm run lint

# 4. Build de produção (orçamentos: 500 kB aviso / 1 MB erro inicial; 4 kB / 8 kB por estilo de componente)
npm run build

# 5. Testes unitários (Vitest)
npm test -- --watch=false

# 6. Auditoria de dependências de produção
npm audit --omit=dev --audit-level=high
```

### E2E real (Playwright + API + Postgres + Mailpit)
Instruções completas em `docs/E2E.md`. Na raiz do repositório:
```bash
# Pré-requisito único para Chromium:
cd web && npx playwright install chromium && cd ..

# Execução isolada e limpa (sobe db-e2e em tmpfs + Mailpit + API + Angular, roda Playwright e limpa tudo):
./scripts/e2e/run.sh
```
> Use `cd web && npm run e2e` somente se API, Angular e Mailpit já estiverem ativos com as mesmas variáveis de ambiente descritas em `docs/E2E.md`.

---

## 2. Mapa de Rotas por Portal, Guards e Roles

Configuração raiz em `web/src/app/app.routes.ts` com `withComponentInputBinding()` e `withRouterConfig({ paramsInheritanceStrategy: 'always' })` (`web/src/app/app.config.ts:27`), garantindo herança de `:orgId` nas rotas filhas.

> **Regra fundamental:** todos os guards (`web/src/app/core/auth/guards.ts`) são **apenas UX** (evitam telas inúteis). A autorização real ocorre sempre no backend (401 sem sessão; 404 uniforme para falta de permissão/tenant).

| Portal | Rota | Arquivo de rotas | Guards | Role / Requisito |
|---|---|---|---|---|
| **Raiz** | `/` → redirect `/vagas` | `app.routes.ts:6` | — | Público |
| **Público** | `/vagas` | `app.routes.ts:8` | — | Público |
| **Público** | `/vagas/:id` | `app.routes.ts:9` | — | Público (form de candidatura exige `Candidate` autenticado) |
| **Autenticação** | `/entrar` (`?retorno=...`, `?motivo=sessao-expirada`) | `app.routes.ts:11` | — | Público |
| **Autenticação** | `/cadastro` | `app.routes.ts:12` | — | Público (cria conta global `Candidate`) |
| **Autenticação** | `/confirmar-email#token=...` | `app.routes.ts:13` | — | Público (lê `#token=`, limpa histórico imediatamente) |
| **Autenticação** | `/aceitar-convite#token=...` | `app.routes.ts:14` | — *(sem `authGuard` de propósito)* | Público/Autenticado (lê `#token=`, limpa histórico e exibe login inline se não autenticado) |
| **Candidato** | `/candidato` → redirect `candidaturas` | `app.routes.ts:16-20`, `candidate.routes.ts:19` | `authGuard`, `candidateGuard` | Role global `Candidate` |
| **Candidato** | `/candidato/perfil` | `candidate.routes.ts:20` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/candidaturas` | `candidate.routes.ts:21` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/candidaturas/:id` | `candidate.routes.ts:22` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/avaliacoes` | `candidate.routes.ts:23` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/avaliacoes/:id` | `candidate.routes.ts:24` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/entrevistas` | `candidate.routes.ts:25` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/favoritas` | `candidate.routes.ts:26` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/notificacoes` | `candidate.routes.ts:27` | `authGuard`, `candidateGuard` | `Candidate` |
| **Candidato** | `/candidato/privacidade` | `candidate.routes.ts:28` | `authGuard`, `candidateGuard` | `Candidate` |
| **Organização** | `/org` | `app.routes.ts:22-26`, `org.routes.ts:10` | `authGuard` | Qualquer autenticado (lista/cria até 3 orgs) |
| **Organização** | `/org/:orgId` → redirect `vagas` | `org.routes.ts:11-18` | `authGuard`, `orgGuard` | Membership ativa (`OrganizationAdmin` ou `Recruiter`) |
| **Recrutador** | `/org/:orgId/vagas` | `recruiter.routes.ts:5-9` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` (arquivar exige Admin) |
| **Recrutador** | `/org/:orgId/vagas/:jobId/etapas` | `recruiter.routes.ts:10-14` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` |
| **Recrutador** | `/org/:orgId/vagas/:jobId/pipeline` | `recruiter.routes.ts:15-19` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` (contratar/reabrir exigem Admin) |
| **Recrutador** | `/org/:orgId/vagas/:jobId/candidaturas/:applicationId` | `recruiter.routes.ts:20-25` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` |
| **Recrutador** | `/org/:orgId/questionarios` | `recruiter.routes.ts:26-30` | `authGuard`, `orgGuard` | `Recruiter` (leitura) / `OrganizationAdmin` (criar, editar, publicar, aposentar, arquivar) |
| **Recrutador** | `/org/:orgId/entrevistas` | `recruiter.routes.ts:31-35` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` |
| **Admin / Analytics** | `/org/:orgId/analytics` | `admin.routes.ts:12` | `authGuard`, `orgGuard` | `Recruiter` ou `OrganizationAdmin` |
| **Admin** | `/org/:orgId/membros` | `admin.routes.ts:13` | `authGuard`, `orgGuard` (`orgRoles: ['OrganizationAdmin']`) | `OrganizationAdmin` |
| **Admin** | `/org/:orgId/convites` | `admin.routes.ts:14` | `authGuard`, `orgGuard` (`orgRoles: ['OrganizationAdmin']`) | `OrganizationAdmin` |
| **Admin** | `/org/:orgId/auditoria` | `admin.routes.ts:15` | `authGuard`, `orgGuard` (`orgRoles: ['OrganizationAdmin']`) | `OrganizationAdmin` |
| **Fallback** | `**` | `app.routes.ts:27` | — | Página de rota não encontrada (`PlaceholderPage`) |

---

## 3. Arquitetura, Sessão/Tokens e Camada HTTP

### Organização de pastas (`web/src/app/`)
- `core/` — singletons transversais sem UI:
  - `core/auth/`: `auth.service.ts` (sessão, signals, single-flight refresh, `logout`, `logoutAll`), `token-store.ts` (refresh token em memória), `org-context.ts` (memberships de `GET /api/organizations`), `guards.ts` (`authGuard`, `candidateGuard`, `orgGuard`).
  - `core/http/`: `http-interceptors.ts`, `http-tokens.ts` (`IF_MATCH`, `SKIP_AUTH`, `AUTH_RETRIED`, `SKIP_AUTH_RETRY`), `api-error.ts`, `error-message.ts`.
  - `core/i18n/`: `i18n.ts` (`t()` e `TranslatePipe`) + catálogos `pt-br.ts`, `pt-br.candidate.ts`, `pt-br.recruiter.ts`, `pt-br.admin.ts`.
- `api/` — clientes tipados por domínio (`auth.api.ts`, `public-jobs.api.ts`, `candidate-*.ts`, `recruiter-*.ts`, `admin-*.ts`, `models.ts`). Regra arquitetural: páginas **nunca** injetam `HttpClient` diretamente; `api/` não importa nada de UI.
- `shared/` — componentes finos reutilizáveis (`shared/ui/alert.ts`, `shared/ui/field.ts`) e validadores comuns (`shared/validators.ts`).
- `features/` — páginas lazy por portal: `public/`, `auth/`, `candidate/`, `recruiter/`, `admin/`, além de `placeholder.ts`.

### Sessão e tokens (SOMENTE em memória)
- **Access token:** vive exclusivamente no `signal` privado `AuthService.token` (`web/src/app/core/auth/auth.service.ts:23`). Nunca é gravado em `localStorage`, `sessionStorage`, cookie legível ou URL.
- **Refresh token:** vive **exclusivamente em memória** em `TokenStore` (`web/src/app/core/auth/token-store.ts:10-24`, campo privado `private refreshToken: string | null = null`).
  - **Decisão vinculante (Opção A, pós-revisão F2 em `docs/security/M10_FRONTEND_REVIEW.md`):** nenhum token vai para `localStorage` ou `sessionStorage`. Isso elimina furto persistente via XSS/máquina compartilhada e evita corridas de rotação entre abas que acionariam revogação da família no backend.
  - **Consequência aceita em M10:** recarregar a página (F5) encerra a memória da aba e exige novo login.
  - **Evolução futura (M11+, requer alteração no backend):** migrar o refresh token para cookie `HttpOnly; Secure; SameSite=Strict` com `Path=/api/auth` na mesma origem, mantendo JavaScript sem acesso ao token e restaurando persistência entre reloads via `AuthService.restore()`.
- **Refresh único em voo (single-flight):** `AuthService.refresh()` (`auth.service.ts:63-85`) compartilha a mesma requisição `inFlight` via `shareReplay({ bufferSize: 1, refCount: false })` e renova proativamente quando faltam `< 15s` para expirar (`EXPIRY_SKEW_MS = 15_000`).
- **Bootstrap silencioso:** `provideAppInitializer(() => inject(AuthService).restore())` (`app.config.ts:34`) passa `{ redirectOnFailure: false }` a `refresh()`, caindo silenciosamente para anônimo se não houver sessão válida (nunca sequestra rotas públicas nem `/confirmar-email`).
- **Logout e Logout-all:** `AuthService.logout()` e `AuthService.logoutAll()` (`auth.service.ts:88-113`) limpam `token`, `user`, `TokenStore` e `OrgContext` **antes** da chamada de rede e enviam `POST /api/auth/logout` ou `POST /api/auth/logout-all` com `SKIP_AUTH: true` e header `Authorization` capturado, evitando refresh espúrio. Ambas as ações já estão no cabeçalho (`web/src/app/app.ts:20-21`).
- **Isolamento de `OrgContext`:** `AuthService.clearSession()` e `AuthService.login()` (quando muda `user.id`) chamam `orgContext.reset()`, impedindo vazamento de organizações/papéis entre usuários na mesma instância do SPA.

### Cadeia de interceptors (`web/src/app/app.config.ts:31`, `web/src/app/core/http/http-interceptors.ts`)
Ordem de registro (o primeiro é o mais externo):
1. `problemDetailsInterceptor` — converte `HttpErrorResponse` em `ApiError` tipado (`kind`, `status`, `code`, `title`, `fieldErrors`, `retryAfterSeconds`). Nunca expõe corpo bruto ou stack trace; fica por fora para `authInterceptor` enxergar o `401` cru.
2. `noStoreInterceptor` — define `cache: 'no-store'` em todo `GET` para `/api/*`, exceto `/api/jobs*` (vagas públicas respeitam o `Cache-Control: public, max-age=30` do servidor).
3. `organizationInterceptor` — deriva `X-Organization-Id` **exclusivamente do GUID presente na própria URL** `/api/organizations/{guid}/...` (nunca de estado global mutável). Rotas `/api/organizations` (lista/criação) não recebem o header.
4. `etagInterceptor` — envia `If-Match` apenas quando a chamada passa `IF_MATCH` no `HttpContext` e o método não é `GET`. Nenhum ETag é inventado ou reaproveitado silenciosamente.
5. `authInterceptor` — anexa `Authorization: Bearer <token>` somente para requisições à API (`isApiRequest`), ignorando URLs externas e requisições com `SKIP_AUTH`. Renova proativamente (<15s) e, em `401`, tenta **um único** refresh + reenvio (`AUTH_RETRIED`), **exceto** quando `SKIP_AUTH_RETRY` está ativo (endpoints LGPD que reautenticam por senha: `POST /api/candidates/me/data-export` e `POST /api/candidates/me/deletion-request` em `web/src/app/api/candidate-profile.api.ts:71-79`).

### Concorrência (`ETag`/`If-Match`), Idempotência (`Idempotency-Key`) e Erros HTTP
- **`ETag` / `If-Match`:** clientes usam `{ observe: 'response' }` para ler o header `ETag` (com aspas originais) e devolvem-no via `new HttpContext().set(IF_MATCH, etag)` nas mutações de perfil, retirada de candidatura, rascunho de avaliação, vagas, etapas, pipeline, notas, avaliações do recrutador, questionários e entrevistas.
- **`Idempotency-Key`:** UUID v4 (`crypto.randomUUID()`, `web/src/app/api/candidate-applications.api.ts:10-12`) enviado em:
  - Candidatura (`POST /api/jobs/{id}/applications` — `web/src/app/features/candidate/applications/apply-form.ts:75-104`).
  - Envio final de avaliação (`POST /api/candidates/me/assessments/{id}/submit` — `web/src/app/features/candidate/assessments/assessment-run.page.ts:124-125, 231-238`).
  - Mesma chave é reutilizada em reenvio com corpo idêntico (falha de rede/duplo clique) e regenerada automaticamente quando o payload muda (evitando `422`).
- **Tratamento padronizado de status HTTP:**
  - `401` (`unauthorized`): refresh único em voo + 1 reenvio; se falhar, limpa sessão e navega para `/entrar?motivo=sessao-expirada`. Em `/data-export` e `/deletion-request` (`SKIP_AUTH_RETRY`), exibe erro de senha incorreta e limpa o campo imediatamente.
  - `404` (`not_found`): exibido como recurso indisponível / não encontrado (o backend usa 404 uniforme para negar acesso cross-tenant e de papel).
  - `409` (`conflict`): traduzido por `ApiError.code` estável (`self_application`, `stage_in_use`, `draft_exists`, `conflict_of_interest`, `interview_conflict`, `last_admin`, `invitation_pending`, `already_member`, `limit_reached`, etc.).
  - `412` (`precondition_failed`) e `428` (`precondition_required`): exibe alerta de item desatualizado com botão explícito para recarregar do servidor.
  - `429` (`rate_limited`): **nunca** faz retry automático; exibe `Retry-After` em segundos (`parseRetryAfter`), mantém o formulário preenchido e desabilita botões durante envio (`busy()`).
  - `400` (`validation`): normaliza chaves PascalCase/camelCase de `ValidationProblemDetails` para `fieldErrors` exibidos no `<tf-field>`.
  - `0` (`network`) e `5xx` (`server`): mensagens genéricas pt-BR sem expor detalhes internos.

---

## 4. Pontos de Reskin — Liberdade Visual vs. Invariantes Intocáveis

### Onde o Orca deve trabalhar
1. **Tokens de design (única fonte de verdade visual):** `web/src/styles.scss:6-29`
   - Cores: `--color-text`, `--color-text-muted`, `--color-bg`, `--color-surface-alt`, `--color-border`, `--color-primary`, `--color-primary-contrast`, `--color-danger`, `--color-danger-bg`, `--color-focus`.
   - Tipografia: `--font-family`, `--font-size-base`, `--font-size-sm`.
   - Espaçamento, raio e largura: `--space-1`, `--space-2`, `--space-3`, `--space-4`, `--space-6`, `--radius-md`, `--content-width`.
   - Utilitários de layout base em `web/src/styles.scss:31-55`: `.tf-skip`, `.tf-header`, `.tf-brand`, `.tf-row`, `.tf-list`, `.tf-prewrap`, `:focus-visible`, `@media (prefers-reduced-motion: reduce)`.
2. **Componentes compartilhados de UI (`web/src/app/shared/ui/`):**
   - `alert.ts` (`<tf-alert kind="error" | "info">`)
   - `field.ts` (`<tf-field [label] [control] [forId] [serverErrors]>`)
   - O Orca pode evoluir estilos destes componentes e criar novos componentes visuais finos em `web/src/app/shared/ui/` (botões, badges, cards, tabela, paginação, modal acessível, tabs, shell/sidebar).
3. **Shells e barras de navegação:**
   - Cabeçalho global: `web/src/app/app.ts`
   - Subnavegação candidato: `web/src/app/features/candidate/candidate-shell.ts`
   - Navegação recrutador: `web/src/app/features/recruiter/recruiter-nav.ts`
   - Navegação admin: `web/src/app/features/admin/admin-nav.ts`
4. **Estilos inline das páginas em `web/src/app/features/**`:** podem ser substituídos por classes/tokens ou arquivos `.scss` dedicados (respeitando o orçamento de `4 kB` aviso / `8 kB` erro por componente em `web/angular.json:47-51`).

### O que o Orca PODE mudar livremente
- Paleta de cores, tipografia (preferencialmente fontes locais em `web/public/` ou system stack — sem CDN externa para manter CSP `default-src 'self'`), espaçamentos, bordas, sombras, ícones SVG estáticos/inline seguros, responsividade, grids, cards e estrutura visual dos shells.
- Extração de estilos inline para `.scss` dos componentes e criação de componentes de apresentação em `web/src/app/shared/ui/`.
- Reorganização visual de telas (ex.: layout de colunas do Kanban, drawers, abas, cards de vaga, empty states ilustrados), **desde que** preserve controles semânticos, acessibilidade por teclado, `for/id` dos inputs e seletores usados nos testes (ver §7).

### O que o Orca NÃO PODE alterar (invariantes de segurança e domínio)
1. **ZERO `[innerHTML]`, `outerHTML`, `bypassSecurityTrust*`, `eval`, `new Function` ou `document.write`:** todo texto vindo da API (descrições de vaga, currículos, cartas, notas, comentários, perguntas) é texto puro renderizado exclusivamente via interpolação `{{ }}` com `white-space: pre-wrap` (`.tf-prewrap`).
2. **ZERO tokens em `localStorage`, `sessionStorage` ou cookies legíveis por JS:** nunca persistir `accessToken` ou `refreshToken` fora da memória (`AuthService` / `TokenStore`). Não adicionar bibliotecas de telemetria/session-replay que capturem inputs de senha, tokens ou headers.
3. **Links externos sempre filtrados e isolados:** qualquer `<a [href]>` vindo de dados do backend (links do candidato, `meetingUrl`) deve passar por validação estrita de esquema (`safeHttpUrl` em `web/src/app/features/recruiter/recruiter-validators.ts:44-54`, bloqueando `javascript:`, `data:`, `vbscript:`, `\`) e manter `target="_blank" rel="noopener noreferrer nofollow"`.
4. **Tokens de e-mail exclusivamente no `#fragment`:** `/confirmar-email` (`confirm-email.ts:28-30`) e `/aceitar-convite` (`accept-invite.ts:28-30`) leem `#token=`, apagam imediatamente o fragment via `history.replaceState` e enviam o token somente no corpo JSON do `POST`. **Nunca** colocar `authGuard` em `/aceitar-convite`, **nunca** mover token para query string (`?token=` ou `?retorno=`), e **nunca** remover o filtro de `safeReturnUrl()` (`login.ts:63-70`) nem o `split('#')[0]` em `authGuard` (`guards.ts:10`).
5. **Privacidade do recrutador (`RevealTo` e anti-ancoragem):**
   - `RecruiterApplicationDetailPage` (`recruiter-application-detail.page.ts:105-165`) só exibe `contact` e `details` quando presentes na resposta; nunca inferir ou reaproveitar dados de outra tela.
   - Avaliações respeitam o estado `revealed` vindo do servidor (anti-ancoragem: o avaliador não vê pareceres dos colegas antes de enviar o seu).
   - Notas internas com `visibility: 'Author'` ou `'Team'` nunca são expostas ao candidato.
6. **PROIBIDO ranking, score ou ordenação automática de candidatos:**
   - No Kanban (`recruiter-pipeline.page.ts:33-57`) e listagens de candidaturas, ordenar **apenas** por `stageEnteredAt` ou `appliedAt`. Nunca introduzir nota agregada, ranking automático, estrelas de "match", filtro `minScore` ou movimentação/rejeição automática.
7. **K-anonimato em Analytics (`k = 5`):**
   - Em `AnalyticsPage` (`web/src/app/features/admin/analytics.ts:34, 48-51`), toda métrica com `suppressed: true` ou valor ausente deve exibir a mensagem pt-BR de **"dados insuficientes"** (`admin.analytics.insufficient`) — nunca substituir por `0`, barra vazia enganosa ou soma recalculada no cliente.
8. **CSP-friendly e sem recursos externos:**
   - Manter `inlineCritical: false` e `fonts.inline: false` em `web/angular.json:54-63`, `<meta name="referrer" content="no-referrer">` em `web/src/index.html:8`, e zero `<script>` / event handlers inline ou CDNs externas (Google Fonts, CDNs de ícones/JS).
9. **Antienumeração e mensagens de erro seguras:**
   - Nunca renderizar `error.detail`, `error.title` cru ou stack trace do servidor; usar os catálogos pt-BR. Manter mensagens uniformes em login, confirmação de e-mail, aceite de convite e erros 404.
10. **Integridade de senhas em fluxos LGPD:**
    - `PrivacyPage` (`web/src/app/features/candidate/engagement.pages.ts:300-399`) exige senha no momento da exportação/exclusão, envia apenas no corpo JSON com `SKIP_AUTH_RETRY` e limpa o campo tanto em sucesso quanto em erro.

---

## 5. Catálogo de Telas por Portal e Estado Atual

Todas as telas funcionais dos 5 portais estão **prontas e integradas à API real**. O único uso restante de `PlaceholderPage` (`web/src/app/features/placeholder.ts`) é a rota fallback `**` (404).

| Portal | Tela | Componente / Arquivo | Estado |
|---|---|---|---|
| **Público** | Lista e busca de vagas abertas | `JobsListPage` — `web/src/app/features/public/jobs-list.ts` | **Pronta** (ver backlog §8 para filtros `location`/`workMode`) |
| **Público** | Detalhe da vaga + formulário de candidatura | `JobDetailPage` — `web/src/app/features/public/job-detail.ts` + `ApplyFormComponent` (`candidate/applications/apply-form.ts`) | **Pronta** (ver backlog §8 para botão favoritar) |
| **Auth** | Login (com `?retorno=` seguro e aviso de sessão expirada) | `LoginPage` — `web/src/app/features/auth/login.ts` | **Pronta** |
| **Auth** | Cadastro de candidato | `RegisterPage` — `web/src/app/features/auth/register.ts` | **Pronta** |
| **Auth** | Confirmação de e-mail (`#token=`) | `ConfirmEmailPage` — `web/src/app/features/auth/confirm-email.ts` | **Pronta** (atenção ao mismatch de path no e-mail — §8) |
| **Auth** | Aceite de convite (`#token=`, com login inline) | `AcceptInvitePage` — `web/src/app/features/admin/accept-invite.ts` | **Pronta** |
| **Candidato** | Shell e navegação interna | `CandidateShell` — `web/src/app/features/candidate/candidate-shell.ts` | **Pronta** |
| **Candidato** | Meu perfil, coleções (formação, experiência, certificações, skills, idiomas, links) e currículos (upload/download/atual/excluir) | `ProfilePage` (`profile/profile.page.ts`), `CollectionSectionComponent` (`profile/collection-section.ts`), `ResumesSectionComponent` (`profile/resumes-section.ts`) | **Pronta** |
| **Candidato** | Minhas candidaturas (filtro `Active`/`Withdrawn`, paginação) | `ApplicationsPage` — `web/src/app/features/candidate/applications/applications.page.ts` | **Pronta** |
| **Candidato** | Detalhe da candidatura (consentimentos, timeline, retirar com `If-Match`) | `ApplicationDetailPage` — `web/src/app/features/candidate/applications/application-detail.page.ts` | **Pronta** |
| **Candidato** | Lista de avaliações técnicas | `AssessmentsPage` — `web/src/app/features/candidate/assessments/assessments.page.ts` | **Pronta** |
| **Candidato** | Execução de avaliação (aviso, iniciar, cronômetro informativo, rascunho `If-Match`, envio `Idempotency-Key`) | `AssessmentRunPage` — `web/src/app/features/candidate/assessments/assessment-run.page.ts` | **Pronta** |
| **Candidato** | Entrevistas (confirmar/recusar com `If-Match`) | `InterviewsPage` — `web/src/app/features/candidate/engagement.pages.ts` | **Pronta** |
| **Candidato** | Vagas favoritas (listar/remover) | `FavoritesPage` — `web/src/app/features/candidate/engagement.pages.ts` | **Pronta** |
| **Candidato** | Caixa de notificações (não lidas, marcar lida, preferências opcionais) | `NotificationsPage` — `web/src/app/features/candidate/engagement.pages.ts` | **Pronta** |
| **Candidato** | Privacidade LGPD (exportar JSON e solicitar/cancelar exclusão com senha) | `PrivacyPage` — `web/src/app/features/candidate/engagement.pages.ts` | **Pronta** |
| **Organização** | Seleção e criação de organizações (até 3) | `OrgPickerPage` — `web/src/app/features/admin/org-picker.ts` | **Pronta** |
| **Recrutador** | CRUD de vagas (`If-Match`), requisitos, ciclo de vida (publicar/pausar/retomar/fechar/arquivar) e histórico | `RecruiterJobsPage` — `web/src/app/features/recruiter/pages/recruiter-jobs.page.ts` | **Pronta** |
| **Recrutador** | Configuração e reordenação de etapas da vaga (`If-Match`) | `RecruiterStagesPage` — `web/src/app/features/recruiter/pages/recruiter-stages.page.ts` | **Pronta** |
| **Recrutador** | Pipeline Kanban (colunas por etapa, mover/rejeitar/contratar/reabrir por menu acessível, sem ranking) | `RecruiterPipelinePage` — `web/src/app/features/recruiter/pages/recruiter-pipeline.page.ts` | **Pronta** |
| **Recrutador** | Detalhe da candidatura (`RevealTo`, download currículo, notas Author/Team, avaliações anti-ancoragem, questionários, entrevistas) | `RecruiterApplicationDetailPage` — `web/src/app/features/recruiter/pages/recruiter-application-detail.page.ts` | **Pronta** |
| **Recrutador** | Questionários (criar, versionar rascunho, publicar, aposentar, arquivar) | `RecruiterQuestionnairesPage` — `web/src/app/features/recruiter/pages/recruiter-questionnaires.page.ts` | **Pronta** |
| **Recrutador** | Hub de entrevistas da organização + painel reutilizável (agendar/remarcar/cancelar/concluir com offset ISO e `If-Match`) | `RecruiterInterviewsPage` (`pages/recruiter-interviews.page.ts`) + `RecruiterInterviewsPanelComponent` (`recruiter-interviews-panel.ts`) | **Pronta** |
| **Admin / Analytics** | Analytics (visão geral, entrevistas, funil, tempos por etapa com supressão k=5) | `AnalyticsPage` — `web/src/app/features/admin/analytics.ts` | **Pronta** |
| **Admin** | Membros da organização (listar/remover, proteção último admin) | `MembersPage` — `web/src/app/features/admin/members.ts` | **Pronta** |
| **Admin** | Convites de recrutadores (enviar/paginar/revogar, sem exibir token) | `InvitationsPage` — `web/src/app/features/admin/invitations.ts` | **Pronta** |
| **Admin** | Auditoria da organização (janela ≤ 90 dias UTC, paginação por cursor opaco, sem IP/PII) | `AuditPage` — `web/src/app/features/admin/audit.ts` | **Pronta** |
| **Fallback** | Rota inexistente (`**`) | `PlaceholderPage` — `web/src/app/features/placeholder.ts` | **Placeholder** (substituir por página 404 definitiva) |

---

## 6. Acessibilidade e i18n (pt-BR)

### Acessibilidade já implementada (manter e evoluir)
- `<html lang="pt-BR">` (`web/src/index.html:2`) e `title` configurado em todas as rotas.
- Link de salto para conteúdo (`.tf-skip` → `#conteudo`) e landmarks semânticos (`<header>`, `<nav aria-label="...">`, `<main id="conteudo" tabindex="-1">`) em `web/src/app/app.ts:10-28`.
- Foco visível global de `3px solid var(--color-focus)` e respeito a `prefers-reduced-motion: reduce` em `web/src/styles.scss:37, 55`.
- Contraste mínimo WCAG AA (≥ 4.5:1 para texto normal; hoje `#1a1d21`/`#fff` = 16:1 e `#0b5cad`/`#fff` = 6.6:1).
- Formulários com `<label for="...">` acoplado a `id`, mensagens de erro em `role="alert"` (`<tf-field>`, `<tf-alert>`) e status de carregamento em `aria-live="polite"`.
- Ações do Kanban 100% operáveis por teclado via botões e formulários acessíveis (se o Orca adicionar drag-and-drop no futuro, manter sempre os botões/menus de teclado equivalentes).
- ESLint de acessibilidade ativo (`angular.configs.templateAccessibility` em `web/eslint.config.js:38`).

### Catálogos i18n pt-BR (`web/src/app/core/i18n/`)
- Motor tipado: `web/src/app/core/i18n/i18n.ts` (`t(key, params)` e pipe `{{ 'chave' | t }}`), `LOCALE_ID = 'pt-BR'` e `registerLocaleData(localePt)` (`web/src/app/app.config.ts:22, 33`).
- Catálogos por domínio (unificados em `PT_BR`, tipados por `MessageKey` — chaves inválidas não compilam):
  - Base / comum / auth / erros globais: `web/src/app/core/i18n/pt-br.ts`
  - Portal candidato (`candidate.*`): `web/src/app/core/i18n/pt-br.candidate.ts`
  - Portal recrutador (`recruiter.*`): `web/src/app/core/i18n/pt-br.recruiter.ts`
  - Portal admin e analytics (`admin.*`): `web/src/app/core/i18n/pt-br.admin.ts`
- **Atenção ao reskin:** os textos atuais evitam acentuação em várias strings ASCII (`Organizacao`, `Nao encontrado`, `Publicada` etc.). O Orca pode revisar a ortografia pt-BR (acentos) nos arquivos `pt-br*.ts`, **verificando os testes unitários e E2E** que comparam rótulos exatos de botões (ex.: `'Entrar'`, `'Nova vaga'`, `'Salvar'`, `'Adicionar requisito'`, `'Publicar'` em `web/e2e/portal.spec.ts`).

---

## 7. Testes e Portões que o Orca Deve Manter Verdes

### Suíte unitária (Vitest — `cd web && npm test -- --watch=false`)
14 arquivos de teste cobrindo infraestrutura, segurança e portais:
- App/Core/HTTP:
  - `web/src/app/app.spec.ts`
  - `web/src/app/core/http/api-error.spec.ts`
  - `web/src/app/core/http/http-interceptors.spec.ts`
- Regressões de segurança da revisão M10 (invariantes obrigatórias):
  - `web/src/app/core/auth/m10-review-invite-token-leak.spec.ts` (`#token=` nunca vaza em `?retorno=`)
  - `web/src/app/core/auth/m10-review-token-storage.spec.ts` (nenhum token em `localStorage`/`sessionStorage`)
  - `web/src/app/core/auth/m10-review-session-lifecycle.spec.ts` (`OrgContext` isolado entre usuários, `restore()` silencioso, `logout()` sem refresh espúrio, `logoutAll()`)
  - `web/src/app/features/candidate/m10-review-privacy-reauth.spec.ts` (`401` em LGPD sem retry automático e limpeza da senha em erro)
- Portais:
  - `web/src/app/features/candidate/candidate-api.spec.ts`
  - `web/src/app/features/candidate/candidate-components.spec.ts`
  - `web/src/app/features/candidate/candidate-util.spec.ts`
  - `web/src/app/api/recruiter-apis.spec.ts`
  - `web/src/app/features/recruiter/recruiter-validators.spec.ts`
  - `web/src/app/features/recruiter/pages/recruiter-pages.spec.ts`
  - `web/src/app/features/admin/admin-portal.spec.ts`

### Suíte E2E (Playwright — `./scripts/e2e/run.sh`)
- `web/e2e/portal.spec.ts`: executa fluxos reais (sem mocks) contra API + Postgres + Mailpit:
  - Autorização anônima / 404 uniforme;
  - Cadastro de candidato + confirmação via e-mail real no Mailpit;
  - Criação de perfil, upload de currículo e candidatura;
  - Criação e publicação de vaga no portal do recrutador;
  - Acesso ao Kanban e movimentação de candidatura;
  - Verificação básica de labels e landmarks.
- **Cuidado ao mexer em templates:** o E2E localiza elementos por IDs (`#email`, `#password`, `#job-title`, `#job-desc`, `#job-location`, `#req-text`) e roles/nomes acessíveis (`getByRole('button', { name: ... })`). Preservar IDs e rótulos acessíveis evita quebrar a suíte E2E.

### Portão de CI (`.github/workflows/ci.yml:121-142`)
O job `frontend` exige todos verdes em PR/push:
1. `npm ci --no-audit --no-fund`
2. `npm run lint`
3. `npm run build` (com budgets de tamanho)
4. `npm test -- --watch=false`
5. `npm audit --omit=dev --audit-level=high`

---

## 8. Limitações Conhecidas e Backlog de UX

### Integração / Sessão / Segurança pendente para M11
1. **Divergência de rota no e-mail de confirmação (registrada em `docs/E2E.md:29-31`):** o backend (`EmailConfirmationService.Path`) gera links com `/confirm-email#token=...`, enquanto o SPA registra `/confirmar-email`. Necessário alinhar backend ou adicionar rota/redirect preservando `#fragment` no SPA (sem vazar `#token=` para query).
2. **Persistência de sessão no reload (F5):** como os tokens ficam apenas em memória (`token-store.ts`), recarregar o navegador exige novo login até a migração do refresh token para cookie `HttpOnly; Secure; SameSite=Strict` no backend.
3. **Hardening M11 (`docs/security/M10_FRONTEND_REVIEW.md`, O2–O7):**
   - Regras ESLint proibindo `[innerHTML]`, `bypassSecurityTrust*` e `eval` (`web/eslint.config.js`).
   - Secret scan de `web/dist/` no CI (`.github/workflows/ci.yml`).
   - Cabeçalhos CSP/HSTS/`nosniff`/`no-referrer` no reverse proxy de produção + evolução para `ngCspNonce`/`autoCsp` (remover `'unsafe-inline'` de `style-src`).
   - Passar `SKIP_AUTH` em `PublicJobsApi` (`web/src/app/api/public-jobs.api.ts`) para preservar `max-age=30` também para usuários logados.
   - Invalidar `OrgContext` logo após `OrgPickerPage.create()` e `AcceptInvitePage.accept()` e limpar `loginForm.controls.password` em `AcceptInvitePage.loginAndAccept()`.
   - Unificar texto de erro 403/404 em `web/src/app/core/i18n/pt-br.ts:41-42` (alinhando a `admin-page-support.ts:9`).

### Backlog de UX / Reskin (oportunidades para o Orca)
1. **Substituir `window.confirm()` nativo por modal acessível** (`web/src/app/shared/ui/`): hoje usado em retirada de candidatura (`application-detail.page.ts:99`), remoção de itens/currículos (`collection-section.ts:182`, `resumes-section.ts:141`), recusa de entrevista (`engagement.pages.ts:98`) e solicitação de exclusão de conta (`engagement.pages.ts:367`).
2. **Página 404 dedicada:** substituir `PlaceholderPage` na rota `**` (`app.routes.ts:27`) com link de retorno para `/vagas`.
3. **Filtros `location` e `workMode` na listagem pública de vagas:** `PublicJobsApi.list()` já suporta `location` e `workMode` (`public-jobs.api.ts:7-13`), mas `JobsListPage` (`jobs-list.ts:15-19`) atualmente expõe apenas o campo de busca `q`.
4. **Botão "Favoritar vaga" no detalhe público:** `CandidateFavoritesApi.add()` já existe (`candidate-engagement.api.ts:85-87`), mas `JobDetailPage` (`job-detail.ts`) ainda não renderiza o toggle de favorito para candidatos autenticados.
5. **Tela/ação de "Reenviar e-mail de confirmação":** `AuthApi.resendConfirmation()` já existe (`auth.api.ts:24-26`), mas ainda não tem formulário dedicado em `/entrar` ou `/confirmar-email`.
6. **Navegação unificada dentro de `/org/:orgId`:** hoje `RecruiterNavComponent` (`recruiter-nav.ts`) e `AdminNavComponent` (`admin-nav.ts`) são barras separadas; unificá-las em um layout/shell único de organização melhora a navegação entre Vagas, Questionários, Entrevistas, Analytics, Membros, Convites e Auditoria.
7. **Foco automático no primeiro campo inválido** em submissões de formulário (`docs/M10_SPEC.md:73`) e indicadores visuais de contagem regressiva em erros `429`.
8. **Ortografia pt-BR completa (acentuação)** nos catálogos `web/src/app/core/i18n/pt-br*.ts` (mantendo testes sincronizados).
9. **Auditoria `@axe-core/playwright`** nas páginas principais (0 violações sérias/críticas, prevista em `docs/M10_SPEC.md:100`).

---

## 9. Checklist de Aceite do Reskin (Orca)

Antes de considerar o reskin pronto para merge/release, verificar todos os itens:

- [ ] **Tokens centralizados:** todas as cores, fontes, espaçamentos e raios definidos em `web/src/styles.scss` (sem cores/espaços literais espalhados nas páginas).
- [ ] **Qualidade de build e lint:** `npm run lint` e `npm run build` passam com 0 erros e dentro dos budgets (`500 kB` / `1 MB` inicial; `4 kB` / `8 kB` por estilo de componente).
- [ ] **Testes unitários e segurança verdes:** `npm test -- --watch=false` 100% verde, incluindo os 4 arquivos `m10-review-*.spec.ts` sem nenhum teste enfraquecido ou removido.
- [ ] **E2E verde:** `./scripts/e2e/run.sh` executado contra a API real e passando nos fluxos de ponta a ponta.
- [ ] **Zero regressões de XSS / CSP:** nenhum `[innerHTML]`, `outerHTML`, `bypassSecurityTrust*`, `eval`, script inline ou CDN externa; `inlineCritical: false` e `<meta name="referrer" content="no-referrer">` preservados; links externos com `safeHttpUrl` + `rel="noopener noreferrer nofollow"`.
- [ ] **Zero regressões de tokens e privacidade:** nenhum token em `localStorage`/`sessionStorage`; `#token=` limpo imediatamente via `history.replaceState`; `RevealTo` (`contact`/`details`) e anti-ancoragem preservados; `suppressed` em Analytics exibindo "dados insuficientes"; **nenhum** ranking ou pontuação automática de candidatos no Kanban/listas.
- [ ] **Acessibilidade:** contraste ≥ 4.5:1, `:focus-visible` claro, skip link funcional, landmarks corretos, labels acoplados (`for/id`), alertas em `role="alert"`, navegação completa por teclado (inclusive Kanban e modais) e `prefers-reduced-motion` respeitado.
- [ ] **Responsividade:** usável em desktop e mobile (incluindo tabelas de auditoria/analytics, formulários de perfil e colunas do Kanban) sem overflow horizontal quebrando ações críticas.
- [ ] **Dependências limpas:** `npm audit --omit=dev --audit-level=high` sem vulnerabilidades altas/críticas e nenhum segredo introduzido em `web/src/` ou `web/environments/`.

---

## 10. Atualização 2026-12-05 — fundação de design e procedimento de reskin

- **Tokens ampliados** (`web/src/styles.scss`): success/info, escala tipográfica, pesos, `--space-8`, raios sm/lg, sombras, transição. Documento canônico: `/DESIGN.md`.
- **Novos componentes** em `shared/ui`: `tf-state` (loading/empty/error/success), `tf-page` (layout de página); `tf-alert` ganhou `kind="success"`. Aplicados só em `features/public/jobs-list.ts`; migrar as demais páginas é trabalho pendente e mecânico.
- **Arquivos que o Orca pode alterar visualmente:** `web/src/styles.scss`, `web/src/app/shared/ui/*`, `styles:`/`template` dos componentes em `features/**` (sem mexer em lógica, `inject`, formulários, `api/` e `core/`).
- **Dados sintéticos de demonstração:** `scripts/backup/seed-synthetic.sh` / `.sql` (dados fictícios) e as fixtures descartáveis de `scripts/smoke` e `scripts/e2e`.
- **Procedimento para aplicar um design system:** (1) ler `DESIGN.md` e `docs/DESIGN_REFERENCES.md`; (2) trocar tokens; (3) reimplementar `shared/ui` mantendo seletores e inputs; (4) migrar páginas para `tf-state`/`tf-page`; (5) rodar `npm run lint`, `npm test -- --watch=false`, `npm run build`, `./scripts/e2e/run.sh`; (6) atualizar `DESIGN.md`.
- Inventário de páginas: tabela de rotas na §2 e catálogo na §5. Fluxos críticos preservados: login/refresh/logout, convite e confirmação por fragmento, candidatura com Idempotency-Key, avaliação com cronômetro do servidor, pipeline com If-Match, LGPD (exportação/exclusão com reautenticação).
