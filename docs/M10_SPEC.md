# M10 — Fundação Angular (spec)

Escopo: fundação **funcional** do front em `web/`. A identidade visual definitiva é do Orca; aqui a UI é mínima, neutra e acessível, com tokens centralizados e componentes finos para facilitar o reskin. Fontes de verdade do backend: `docs/API_CONTRACTS.md`, `docs/DOMAIN_RULES.md`, `docs/SECURITY.md`. Em conflito, o backend prevalece; o front só antecipa validações.

## 1. Stack e versões (verificadas no scaffold)

Angular 22.3 (CLI 22.3.0), standalone, **signals**, controle de fluxo `@if/@for`, SCSS, TypeScript strict (`strict`, `noImplicitReturns`, `noPropertyAccessFromIndexSignature`), builder `@angular/build:application`, testes unitários **Vitest** via `ng test` (padrão do CLI 22; Jest/Karma não são necessários), ESLint (`angular-eslint`), Prettier. Sem NgModules, sem SSR (SPA estática; ver §6 e §13). Sem serviços pagos.

## 2. Arquitetura e pastas

```
web/src/app/
  core/            # singletons transversais (sem UI)
    auth/          # AuthService (signals), TokenStore, OrgContext, guards
    http/          # interceptors, ApiError (Problem Details), tokens de HttpContext, mensagens
    i18n/          # catálogo pt-BR tipado + pipe `t`
  api/             # clientes tipados POR DOMÍNIO (auth, public-jobs, ...); models.ts = DTOs
  shared/          # ui/ (componentes finos: field, alert, ...), validators
  features/        # páginas lazy por portal
    public/ auth/ candidate/ recruiter/ (admin da org compartilha o shell de org)
  app.routes.ts    # raiz; portais via loadChildren
styles.scss        # tokens de design (CSS variables) + base
environments/      # sem segredos
```

Regras: páginas nunca chamam `HttpClient` direto; usam `api/*`. `api/*` não conhece UI. Estado de servidor fica em signals do serviço/página (sem store global até haver necessidade; reavaliar no M13). Cada página é `loadComponent`/`loadChildren` (bundle inicial atual ≈ 78 kB transferidos).

## 3. Rotas por portal (pt-BR)

| Portal | Rotas | Proteção |
|---|---|---|
| Público | `/vagas`, `/vagas/:id` (busca `q`, `location`, `workMode`, paginação ≤50, `page×pageSize ≤ 1000`) | nenhuma |
| Autenticação | `/entrar`, `/cadastro`, `/confirmar-email#token=…`, `/aceitar-convite#token=…` | convite exige `authGuard` |
| Candidato | `/candidato/{perfil,candidaturas,avaliacoes,entrevistas,favoritas,privacidade,notificacoes}` | `authGuard` + `candidateGuard` (role global `Candidate`) |
| Recrutador | `/org` (escolha de org), `/org/:orgId/{vagas, vagas/:jobId/pipeline, vagas/:jobId/candidaturas/:applicationId, questionarios, entrevistas, analytics}` | `authGuard` + `orgGuard` (membership ativa) |
| Admin da org | `/org/:orgId/{membros, convites, auditoria}` (+ publicar/arquivar/hire/reopen dentro das telas) | `orgGuard` com `data.orgRoles=['OrganizationAdmin']` |

Guards **só evitam telas inúteis**. Autorização real é sempre do servidor (404 uniforme para "sem direito"). O papel de org vem de `GET /api/organizations` (`OrgContext`), nunca de claim editável, e nunca é enviado como autoridade. `PlatformAdmin` não tem portal de dados (sem bypass no backend); só `/entrar` e conta. `paramsInheritanceStrategy: 'always'` garante `:orgId` nos filhos.

## 4. Interceptors (ordem: o primeiro registrado é o mais externo)

1. `problemDetailsInterceptor` — `HttpErrorResponse` → `ApiError` tipado (`kind`, `status`, `code` estável, `fieldErrors`, `retryAfterSeconds`). Nunca guarda o corpo bruto nem texto de servidor; mensagens exibidas vêm do catálogo pt-BR (`errorMessage`). Fica por fora para o auth ainda ver o 401 cru.
2. `noStoreInterceptor` — GET autenticados com `cache: 'no-store'` (o servidor já responde `no-store`; vagas públicas respeitam o `max-age=30` do servidor).
3. `organizationInterceptor` — `X-Organization-Id` **derivado da própria URL** `/api/organizations/{guid}/…` (nunca de estado global ⇒ não há como o header divergir da rota; o servidor ainda valida `header == route == membership`). Rotas `/api/organizations` (lista/criação) não levam o header.
4. `etagInterceptor` — `If-Match` somente quando a chamada passa `IF_MATCH` no `HttpContext` (valor exato do `ETag` recebido, com aspas). Nada é inventado ou reaproveitado em silêncio. O contrato é: ler com `observe:'response'`, guardar o `ETag` no estado da tela, devolvê-lo na mutação. `428` (faltou) e `412` (velho) → UI "recarregue o item" com botão de recarregar; `409` com `code` → mensagem por código (ex.: `stage_in_use`, `self_application`, `application_already_exists`, `draft_exists`, `conflict_of_interest`).
5. `authInterceptor` — Bearer só para URLs da API (`environment.apiBaseUrl`); requisições com `SKIP_AUTH` (login/refresh/register/confirm) nunca recebem Bearer nem disparam refresh. **Refresh único em voo**: `AuthService.refresh()` compartilha uma só requisição (`shareReplay`), evitando reuso do refresh token rotacionado (replay revoga a família no backend). Renovação proativa a <15 s do vencimento; em `401` reenvia **uma vez** (`AUTH_RETRIED`). Falha no refresh → limpa sessão e vai para `/entrar?motivo=sessao-expirada`.

`429`: nunca há retry automático (evita agravar o limitador). A UI mostra "aguarde Ns" com `Retry-After` (segundos ou data HTTP) e mantém o formulário preenchido; botões de envio ficam desabilitados durante o envio. `413`/`422` têm mensagens próprias (upload e `Idempotency-Key`).

## 5. Cliente da API tipado por domínio

Um serviço por domínio em `api/`, métodos retornam `Observable<DTO>`; DTOs em `models.ts` espelham o contrato (camelCase). Já presentes: `AuthApi`, `PublicJobsApi`, `AuthService` (login/refresh/logout/me), `OrgContext` (organizações). A criar por milestone: `candidate-profile`, `resumes` (multipart; PDF/DOCX ≤ 5 MB), `applications` (com `Idempotency-Key` UUID gerado por tentativa de envio e reutilizado em reenvio), `jobs-admin`, `pipeline`, `evaluations/notes`, `questionnaires/assessments`, `interviews`, `notifications`, `invitations`, `members`, `analytics`, `audit`, `privacy`. DTOs de datas: ISO‑8601 com offset; entrevistas enviam `startsAt` **com offset explícito**.

## 6. Tokens e sessão (decisão e justificativa)

- **Access token: somente em memória** (`signal` privado no `AuthService`). Nunca em `localStorage/sessionStorage`, URL, log ou cookie legível: um XSS pontual não obtém um token que sobrevive ao reload; vida curta.
- **Refresh token: SOMENTE em memória (decisão vinculante, Opção A)** via `TokenStore` (campo privado; sem `localStorage`, `sessionStorage`, cookie legível ou URL). O backend devolve o refresh no corpo JSON (decisão M1), então o front o guarda só enquanto a aba vive. Consequência aceita: **recarregar a página exige novo login** (o bootstrap falha em silêncio como anônimo). Ganhos: nenhuma credencial de 14 dias persistida ao alcance de XSS/perfil do navegador e nenhuma corrida de rotação entre abas (cada aba tem sua própria sessão). `logout` limpa a memória antes da rede e revoga no servidor sem refresh/reenvio; `logoutAll` (`POST /api/auth/logout-all`) revoga todas as famílias. `OrgContext` é limpo em qualquer fim de sessão ou troca de usuário. Endpoints que reautenticam por senha (`data-export`, `deletion-request`) usam `SKIP_AUTH_RETRY`: `401` = senha errada, sem refresh nem reenvio, e a página descarta a senha. Evolução futura (exige backend): refresh em cookie `HttpOnly; Secure; SameSite=Strict` com caminho `/api/auth`, para manter a sessão entre reloads sem expor o token ao JS.
- Restauração no bootstrap: `provideAppInitializer(AuthService.restore)` → refresh → `GET /api/auth/me`. Falha silenciosa ⇒ anônimo, sem redirecionar (`refresh({ redirectOnFailure: false })`); com refresh só em memória, após reload normalmente não há o que restaurar.
- **Tokens de e-mail** (confirmação/convite) chegam no **fragment** (`#token=`), nunca em query; a página lê, apaga o fragment com `history.replaceState` antes de qualquer navegação, faz POST com o token no corpo e descarta (≤128 chars). Mensagens de falha são uniformes (o backend também é).
- Open redirect: `?retorno=` só aceito se começa com `/` e não com `//`; rejeita `\`, caracteres de controle, `#` e `/entrar`. `authGuard` remove o fragment de `state.url` antes de montar `retorno`; a rota `/aceitar-convite` **não** usa `authGuard` (a própria página oferece login embutido), para o `#token=` nunca chegar a `?retorno=`.
- Senhas nunca vão para logs, estado persistente ou mensagens de erro; `autocomplete` correto (`username`, `current-password`, `new-password`). Export/exclusão de dados do titular pedem a senha no momento e não a guardam.
- **Sem segredos no bundle**: `environment*.ts` só contém `production` e `apiBaseUrl: '/api'` (mesma origem). Nenhuma chave de API, DSN ou credencial; CI deve rodar secret scan sobre `dist/`.

## 7. CSP, XSS e cabeçalhos (hospedagem)

- Texto de candidatos/vagas é **texto puro**: render só por interpolação (`{{ }}`); **proibido `[innerHTML]`, `bypassSecurityTrust*`, `eval`** (impostos no `eslint.config.js`: `no-eval`, `no-implied-eval`, `no-new-func`, `no-restricted-properties` para `innerHTML`/`outerHTML`/`insertAdjacentHTML`/`document.write` e `no-restricted-syntax` para `bypassSecurityTrust*`; `[innerHTML]` em templates segue por revisão/grep no CI). Quebras com `white-space: pre-wrap`. Links vindos do backend (credenciais, redes) só `http/https` e com `rel="noopener noreferrer nofollow"`.
- Build CSP-friendly: sem scripts/handlers inline, `inlineCritical: false` em produção (evita `onload` inline do CSS crítico), sem fontes/CDNs externos. CSP recomendada para o host estático: `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'` (o `'unsafe-inline'` de estilo é por estilos de componente do Angular; substituível por nonce via `autoCsp`/`ngCspNonce` no M11) + `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, HSTS. `<meta name="referrer" content="no-referrer">` já presente.
- **CSP no host (obrigatória em produção)**: como não há mais token persistente, a CSP protege sobretudo o access token em memória; o reverse proxy deve emitir a política acima, HSTS, `X-Content-Type-Options` e `Referrer-Policy`. Evoluir para `ngCspNonce` no M11 para remover `'unsafe-inline'` de `style-src`.
- **Mesma origem**: em dev o proxy (`web/proxy.conf.json`: `/api`, `/health` → `http://localhost:5026`) e em produção um reverse proxy servem SPA e API sob o mesmo host ⇒ sem CORS (o backend é fail-closed: `Cors:AllowedOrigins` vazio). Se um dia houver origens separadas, listar a origem exata (sem curinga, sem credenciais).
- `PublicBaseUrl` de e-mail deve apontar para a origem do SPA (`/confirmar-email`, `/aceitar-convite`).

## 8. Formulários, validação e i18n pt-BR

- Reactive Forms `nonNullable`; validação do cliente **alinhada ao backend** mas nunca substitui: e-mail (≤254), senha 10–128, textos com limites do contrato (cover letter ≤2000, notas ≤2000, motivo ≤300…). Erros de servidor (`ValidationProblemDetails`, chaves PascalCase/camelCase) são normalizados para camelCase e exibidos por campo (`tf-field`). Valores enviados jamais são ecoados em mensagens. Rótulo ligado ao input (`for/id`), erro com `role="alert"`, foco no primeiro inválido (a implementar com o shell definitivo).
- i18n: um idioma (pt-BR). Catálogo tipado `core/i18n/pt-br.ts` + pipe `t` (chaves inexistentes não compilam), `LOCALE_ID=pt-BR` e `registerLocaleData(pt)` para datas/moeda (`currency` com o código do backend). Sem `@angular/localize`/build por locale (um idioma). Novo idioma = novo catálogo + seletor.
- `<html lang="pt-BR">`; títulos de rota (`title`) por página.

## 9. Páginas por milestone (mapa backend → tela)

| Backend | Telas | Notas de UX/segurança |
|---|---|---|
| M1 auth | login, cadastro, confirmação de e-mail, reenvio (`202` sempre igual), logout / logout-all, "criar organização" (até 3) | login uniforme; cadastro mostra `409` de e-mail existente (aceito no contrato) |
| M2 perfil | perfil (ETag/If-Match; criação sem If-Match), formação/experiência/certificações/skills/idiomas/links (limites 20/30/30/50/15/10), currículo (upload PDF/DOCX ≤5 MB, lista, definir atual, baixar, excluir) | texto puro; visibilidade `Private`/`VisibleToApplied` explicada |
| M3 vagas | público: lista/busca/detalhe/favoritas; recrutador: CRUD com If-Match, requisitos, publicar/pausar/retomar/fechar/arquivar (admin), histórico | vaga publicada edita só descrição/`closesAt` |
| M4 candidaturas | candidatar (consentimentos `shareContactInfo/shareProfileDetails`, `Idempotency-Key`), minhas candidaturas, retirar (If-Match), lista/detalhe do recrutador (RevealTo: Details só se permitido) | tratar `self_application`, `application_withdrawn`, `429` 30/24h |
| M5 pipeline | Kanban (colunas por etapa, mover/rejeitar/contratar/reabrir, motivos fechados), configuração de etapas, avaliações (anti-ancoragem), notas (Author/Team) | **sem ranking/score/ordenação automática**; mover = botão/menu acessível, drag opcional |
| M6 avaliações | admin: questionários/versões (Draft→Publish→Retire); recrutador: atribuir/cancelar/ver resultado (`reveal`); candidato: aviso, iniciar, responder (rascunho com If-Match), enviar (Idempotency-Key), cronômetro **só informativo** (servidor decide) | gabarito só na tela recrutador |
| M7 entrevistas/convites/notificações | agendar/remarcar/cancelar/concluir; candidato confirma/recusa; convites (admin; aceitar por token); caixa de notificações e preferências (só `StageChanged` opcional) | `startsAt` com offset; payload de notificação só ids/códigos |
| M8 analytics/admin/LGPD | analytics (overview, funil, tempos, entrevistas; **supressão k=5 ⇒ mostrar "dados insuficientes"**), membros, auditoria (cursor), export (`POST data-export` com senha) e exclusão/cancelamento (`deletion-request`) | agregados apenas; sem tabela de pessoas |

Todo `404` é tratado como "não encontrado ou sem acesso" (nunca diferenciar 403/404 na UI).

## 10. Acessibilidade e UI mínima

Tokens em `styles.scss` (cores com contraste ≥ 4.5:1, foco visível de 3 px, `prefers-reduced-motion`), link "pular para o conteúdo", landmarks (`header`, `nav aria-label`, `main#conteudo`), mensagens dinâmicas em `aria-live`/`role="alert"`, tabelas semânticas, tudo operável por teclado (inclusive Kanban). Componentes finos em `shared/ui` (`tf-field`, `tf-alert`; a criar: botão, tabela, modal acessível, paginação, badge de status) isolam o reskin: o Orca troca tokens e estilos desses componentes sem tocar nas páginas.

## 11. Estratégia de testes

- **Unitários (Vitest, `ng test`)**: interceptors (org por URL, If-Match explícito, refresh único em voo, reenvio único, sem laço, falha limpa sessão, renovação proativa), `ApiError`/Retry-After, guards, validadores, páginas com `HttpTestingController`. Meta: toda regra de segurança do front tem teste.
- **E2E (Playwright, a criar no M10‑B/M11)** contra a **API real**: subir `docker compose` (Postgres + API + Mailpit; ClamAV opcional) ou Testcontainers via script, com `Email:RequireConfirmation=true` e Mailpit para ler o token do e-mail. Cenários mínimos: cadastro→confirmação→login; candidatar-se; recrutador move candidato (412 em aba concorrente); convite→aceite; isolamento entre orgs (URL manipulada ⇒ 404); 429 com contagem regressiva; sessão expirada. Contas e dados descartáveis; sem carga agressiva.
- **A11y**: `@axe-core/playwright` nas páginas principais (0 violações sérias) + lint de template do `angular-eslint` (regras de acessibilidade ativas).
- **Lint/Formatação**: `ng lint` (regras `angular-eslint` + `typescript-eslint`), Prettier. **Build** de produção com orçamentos (`500 kB` aviso / `1 MB` erro).
- **CI** (a acrescentar no M11): `npm ci`, `ng lint`, `ng test --watch=false`, `ng build`, `npm audit --omit=dev`, secret scan do `dist/`, Playwright E2E.

## 12. Resiliência e erros

`provideBrowserGlobalErrorListeners()`; erros nunca exibem stack/`detail` do servidor. `status 0` → "sem conexão". Estados de tela explícitos (carregando/vazio/erro/sucesso). Requisições de leitura não são repetidas automaticamente; botão "tentar novamente".

## 13. Fora do escopo do M10 (e riscos registrados)

Identidade visual (Orca); páginas além das listadas como "feitas" (§9: no scaffold, auth + vagas públicas funcionam; o restante é placeholder roteado e guardado); SSR/SEO das vagas públicas (SPA agora; reavaliar prerender/SSR no M11 se SEO for requisito); refresh em cookie HttpOnly (exige backend, §6); CSP com nonce (§7).

## 14. Como rodar

```
cd web
npm ci
npm start            # ng serve + proxy para http://localhost:5026 (API: dotnet run em src/TalentFlow.Api)
npm run build        # produção (dist/talentflow-web)
npm test -- --watch=false
npm run lint
```
