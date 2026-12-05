# Arquitetura do frontend (Angular)

Detalhes de rotas, guards, sessão e interceptors com linhas de código estão em `docs/FRONTEND_HANDOFF.md` §2–3 (fonte mais detalhada). Este documento é o mapa de alto nível.

## Stack
Angular ^22.3 (standalone, signals, `@if/@for`, sem NgModules, sem SSR), TypeScript ~6.0, RxJS ~7.8, SCSS. Produção: só `@angular/*`, `rxjs`, `tslib`. Testes: Vitest + jsdom; E2E: Playwright; lint: ESLint + angular-eslint (a11y de templates e regras anti-XSS).

## Diretórios (`web/src/app/`)
- `core/auth` — `AuthService` (sessão em signals, refresh single-flight), `TokenStore` (refresh só em memória), `OrgContext`, `guards.ts`.
- `core/http` — interceptors, `ApiError`, `errorMessage`, tokens de `HttpContext`.
- `core/i18n` — `t()`/`TranslatePipe` e catálogos pt-BR por portal.
- `api/` — um cliente tipado por domínio + `models.ts`. Páginas nunca injetam `HttpClient`.
- `shared/ui` — componentes de apresentação (alert, field, state, page). `shared/validators.ts`.
- `features/` — páginas lazy por portal: `public`, `auth`, `candidate`, `recruiter`, `admin`.

## Rotas e guards
Raiz `/` → `/vagas`. Públicas: `/vagas`, `/vagas/:id`, `/entrar`, `/cadastro`, `/confirmar-email`, `/aceitar-convite`. `/candidato/**` (`authGuard`+`candidateGuard`). `/org/**` e `/org/:orgId/**` (`authGuard`+`orgGuard`, com `orgRoles` onde só Admin). `**` → página não encontrada. Guards são só UX; a autorização real é do backend (401/404 uniforme). Tabela completa: HANDOFF §2.

## Interceptors (ordem)
`problemDetails` → `noStore` → `organization` (X-Organization-Id derivado da URL) → `etag` (If-Match explícito) → `auth` (Bearer + 1 refresh/retry).

## Estado
Sem NgRx. Signals em serviços (`AuthService`, `OrgContext`) e em cada página (`loading/error/data`). Tokens nunca em storage; F5 exige novo login (decisão registrada, ver MEMORY/HANDOFF §3).

## Contrato da API
`docs/API_CONTRACTS.md` (fonte) e `web/src/app/api/*.ts` (clientes). Erros: ProblemDetails normalizado em `ApiError`. Concorrência: ETag/If-Match; idempotência: `Idempotency-Key` em candidatura e envio de avaliação. Mesma origem em dev via `web/proxy.conf.json` (`/api`, `/health` → `localhost:5026`).

## Estilização
Tokens CSS em `web/src/styles.scss` + estilos inline dos componentes de `shared/ui`. Ver `DESIGN.md`.

## Pontos fracos conhecidos
Loading/empty/error ainda duplicados fora de `jobs-list`; sem estilos hover/active; sem ícones; sem tema escuro; o SPA assume a API na mesma origem (`/api`); em produção isso exige rewrite/proxy (`web/vercel.json`) ou `Cors:AllowedOrigins` na API (existe, lista explícita de origens). Ver `docs/DEPLOY.md`.
