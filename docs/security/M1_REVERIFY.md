# M1 — Reverificação de segurança

**Escopo:** reverificação independente (somente leitura em `src/` e `tests/`) das correções presentes no working tree em relação ao commit `ff27759bf8aa8f355d66ceadfd683aaa76439c0e` (`HEAD`), cobrindo todos os achados de [M1_CODE_REVIEW.md](file:///mnt/c/dev/TalentFlow/docs/security/M1_CODE_REVIEW.md) (`I1`–`I5`, `R1`, `O1`–`O4`), os testes em `tests/TalentFlow.ArchitectureTests` e `tests/TalentFlow.IntegrationTests/Adversarial/`, e a busca por regressões ou novos problemas introduzidos pelas correções.

## Tabela de reverificação (`finding -> status`)

| Finding | Status | Evidência (`arquivo:linha`) | Cobertura de testes |
|---|---|---|---|
| **I1** | **CORRIGIDO** *(gerou regressão **N1**)* | `src/TalentFlow.Api/Authorization/OrganizationAuthorization.cs:9-38`; `src/TalentFlow.Api/Program.cs:94-99`; `src/TalentFlow.Api/Controllers/OrganizationsController.cs:23,63,74,86,107-111,126-129,141-144` | **Sim (parcial):** `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:105-116` (`404` antes de validar `role`) e `tests/TalentFlow.IntegrationTests/Adversarial/MembershipAdversarialTests.cs:27-62` (corrida 2 admins exercita rechecagem dentro do lock; não há teste do cenário com 3 membros/recrutador). |
| **I2** | **CORRIGIDO** *(novo ponto **N2**)* | `src/TalentFlow.Api/Program.cs:104-128,190-193`; `src/TalentFlow.Api/Controllers/AuthController.cs:41,51,64,73` | **Sim:** `tests/TalentFlow.IntegrationTests/Adversarial/AuthenticationAdversarialTests.cs:86-104` (isolamento `/refresh` vs `/logout`/`/logout-all`) e `:160-174` (`429` + `application/problem+json`; não verifica `Retry-After`). |
| **I3** | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:165-167`; `src/TalentFlow.Api/Authorization/OrganizationAuthorization.cs:18,33`; `src/TalentFlow.Api/Controllers/OrganizationsController.cs:145-146` | **Sim:** `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:119-137` (`GET`/`POST`/`PATCH`/`DELETE /members*` retornam `404` em org desativada). |
| **I4** | **CORRIGIDO** *(risco aceito)* | `src/TalentFlow.Api/Controllers/OrganizationsController.cs:26,101` (`MemberCreatedResponse` sem `userId`/`displayName`); `docs/SECURITY.md:16` (risco residual aceito até M6 e plano de convite no M7 documentados) | **Sim:** `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:140-152` (confirma ausência de `userId` e `displayName` no retorno de `POST /members`). |
| **I5** | **CORRIGIDO** | `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs:60-92`; `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:75-117` (`ValidateTenantWrites`) | **Parcial:** teste de arquitetura cobre `IgnoreQueryFilters`/`FromSqlRaw`/`ExecuteSqlRaw`; **não há** teste exercitando diretamente as exceções de `ValidateTenantWrites()`. |
| **R1** | **CORRIGIDO** | `src/TalentFlow.Infrastructure/Services/AuthService.cs:76,125-133,138-144,189-190` (`LockUserAsync` em `RefreshAsync`, `LogoutAsync` e `LogoutAllAsync`, mesma ordem `AspNetUsers -> RefreshTokens`, sem ciclo de deadlock) | **Não:** existem testes sequenciais de logout (`AuthenticationAdversarialTests.cs:61-83`) e concorrência `Refresh` vs `Refresh` (`:135-143`), mas **não há** teste concorrente `Refresh` vs `Logout`/`LogoutAll`. |
| **O1** | **PARCIAL** | `src/TalentFlow.Api/Program.cs:161,169,195-205` (`WriteTenantNotFoundAsync` emite `404` com `application/problem+json`), porém `:156` segue acoplado ao prefixo literal `/api/organizations` e com `type`/`title` diferentes do `NotFound()` do controller (**N3**) | **Sim (404 Problem Details):** `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:38-51`. |
| **O2** | **CORRIGIDO** | `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:31-32,39-40`; `src/TalentFlow.Infrastructure/Migrations/20261130124438_AddOrganizationMembershipForeignKeys.cs:11-62`; `ApplicationDbContextModelSnapshot.cs:255,447-469` (sincronizado e reversível) | **Indireto:** migration é aplicada em PostgreSQL limpo pelos testes de integração (`Program.cs:215`), mas **não há** teste dedicado validando rejeição de inserção órfã pelas novas FKs. |
| **O3** | **PARCIAL** | Corrigidos: `AuthController.cs:16-18` (`StringLength` em `Password`/`RefreshToken`), `AuthService.cs:94-99` (audit replay em `consumed != 1`), `OrganizationsController.cs:95-100` (`DbUpdateException -> 409`), `Program.cs:131-132` (rejeita `*`/`null` em CORS), `appsettings.json:6` (`Microsoft.EntityFrameworkCore: Warning`), `Program.cs:83,213,228` (`TimeProvider` via DI). Pendentes: `appsettings.json:16` (`AllowedHosts: "*"`), `LoginRequest.Email` sem `StringLength`, validação de itens nulos/vazios em CORS (**N4**). | **Parcial:** `AuthenticationAdversarialTests.cs:107-119` (register password > 128 e refresh token > 256) e `MembershipAdversarialTests.cs:81-98` (`AddMember` concorrente -> 201 + 409). Sem testes para login password > 128, CORS startup nem ramo `consumed != 1`. |
| **O4** | **CORRIGIDO** | `src/TalentFlow.Infrastructure/Services/AuthService.cs:28-30,46-51` (`VerifyHashedPassword` contra hash PBKDF2 dummy quando `user is null`) | **Parcial:** `tests/TalentFlow.IntegrationTests/Adversarial/AuthenticationAdversarialTests.cs:177-185` valida equivalência de status/corpo (sem teste de timing). |

### Nota sobre I4 (risco residual)
As duas condições definidas para o risco aceito foram cumpridas: `POST /api/organizations/{id}/members` não retorna `userId` nem `displayName` (`OrganizationsController.cs:26,101`) e `docs/SECURITY.md:16` documenta o risco aceito até M6 e a substituição por convite no M7. Ressalva operacional: como o admin da organização recém-criada ainda pode chamar `GET /api/organizations/{id}/members` (`OrganizationsController.cs:71-80`), que retorna `MemberResponse(m.Id, u.Id, u.Email!, u.DisplayName, ...)`, `userId` e `displayName` do alvo continuam acessíveis em duas requisições até que o fluxo de convite entre no M7.

---

## Novos problemas e regressões identificados

### Contagem de novos problemas por severidade
- **BLOCKER:** 0
- **IMPORTANT:** 2 (**N1**, **N2**)
- **OPTIONAL:** 2 (**N3**, **N4**)
- **RISCO:** 1 (**N5**)

---

### IMPORTANT

#### N1 — Regressão de RBAC: `GET /api/organizations/{id}/members` foi relaxado de `OrganizationAdmin` para qualquer membro (`Recruiter`)

**Evidência:**
- No commit `ff27759` (`HEAD`), `src/TalentFlow.Api/Controllers/OrganizationsController.cs:72` exigia `if (!await IsAdminAsync(id, ct)) return NotFound();`.
- No working tree atual, `src/TalentFlow.Api/Controllers/OrganizationsController.cs:71-81` alterou a checagem para `if (!await IsOrganizationMemberAsync(id)) return NotFound();`.
- `docs/API_CONTRACTS.md:23` define explicitamente: `GET /api/organizations/{id}/members` → **`OrganizationAdmin only.`**; `docs/M1_SPEC.md:35` estabelece `"Recruiter não gerencia membros; OrganizationAdmin só na própria org."`.
- `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:92-94` passou a asserir `HttpStatusCode.OK` para `Recruiter` listando `/members`, consolidando o relaxamento contra o contrato documentado.

**Impacto:**
Qualquer usuário com papel `Recruiter` na organização passou a obter a lista completa de membros com `UserId`, `Email`, `DisplayName`, `Role` e `CreatedAt` de todos os usuários da organização (incluindo administradores), reduzindo o princípio do menor privilégio que já estava aplicado em `HEAD` e divergindo de `docs/API_CONTRACTS.md:23`.

**Correção sugerida:**
- Restaurar `if (!await IsOrganizationAdminAsync(id)) return NotFound();` em `OrganizationsController.cs:74` e atualizar `AuthorizationAndTenantTests.cs:92-94` para exigir `404` para `Recruiter` (ou, se a decisão de produto realmente for liberar leitura de membros a `Recruiter`, registrar formalmente a mudança em `docs/M1_SPEC.md`, `docs/API_CONTRACTS.md:23` e `docs/SECURITY.md:14`).

**Teste de regressão:**
- Chamar `GET /api/organizations/{id}/members` autenticado como `Recruiter` da mesma organização e confirmar `404` (quando o contrato `OrganizationAdmin only` for mantido).

---

#### N2 — Rate limit `AddUserOrIpPolicy` sem teto encadeado por IP e execução de 2–4 queries no PostgreSQL antes de `UseRateLimiter()`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:124-125,190-193`: `AddUserOrIpPolicy` particiona `"auth-session-write"` (20/min) e `"auth-me"` (60/min) exclusivamente por `httpContext.User.FindFirstValue("sub")` quando o usuário está autenticado (fallback por IP apenas quando anônimo), sem usar `PartitionedRateLimiter.CreateChained` com teto por IP.
- `src/TalentFlow.Api/Program.cs:153-175`: `app.UseAuthentication()` (que executa `OnTokenValidated` com 2 queries no PostgreSQL em `:85-89`) e o middleware de tenant (que executa 2 queries adicionais em `:165-166`) rodam **antes** de `app.UseRateLimiter()` (`:175`).

**Impacto:**
1. **Amplificação de cota por múltiplas contas:** embora `sub` venha de JWT verificado (não forjável), um atacante com várias contas registradas a partir do mesmo IP multiplica linearmente o limite efetivo de `/api/auth/me` (60/min × N contas) e `/logout`/`/logout-all` (20/min × N contas) sem barreira por IP.
2. **Custo de banco em requisições já limitadas:** mesmo após atingir `429 Too Many Requests`, toda requisição subsequente autenticada para `/api/auth/me`, `/logout*` ou `/api/organizations/*` continua executando de 2 a 4 consultas no PostgreSQL antes de ser rejeitada pelo rate limiter.

**Correção sugerida:**
- Encadear um limite secundário por IP (mais amplo, ex.: via `PartitionedRateLimiter.CreateChained`) nas políticas `AddUserOrIpPolicy` para conter amplificação multi-conta do mesmo IP sem restaurar o DoS de `/refresh` anônimo sobre `/logout`.
- Mover o middleware de tenant para depois de `UseRateLimiter()` (ou integrar sua validação apenas após o rate limiter) para evitar consultas de organização/membership em requisições já bloqueadas com `429`.

**Teste de regressão:**
- Confirmar que múltiplas contas a partir do mesmo IP ainda respeitam um teto agregado de proteção por IP e que requisições rejeitadas com `429` em `/api/organizations/{id}/members` não disparam queries do middleware de tenant.

---

### OPTIONAL

#### N3 — Divergência de payload `404` entre middleware e controller e validação de modelo antes de autorização em `AddMember`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:195-205` (`WriteTenantNotFoundAsync`) retorna `{"type":"https://httpstatuses.com/404","title":"Resource not found.","status":404}`, enquanto `OrganizationsController` (`return NotFound()`) retorna o `ProblemDetails` padrão RFC 9110 (`type: "https://tools.ietf.org/html/rfc9110#section-15.5.5"`, `title: "Not Found"`).
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:22`: `AddMemberRequest` mantém `[Required, EmailAddress]` no DTO (diferente de `ChangeRoleRequest` em `:23`), de modo que `[ApiController]` retorna `400` antes de `IsOrganizationAdminAsync` (`:86`) quando um `Recruiter` (na própria org) ou um chamador com `X-Organization-Id: orgA` e rota `orgB` envia um e-mail malformado.

**Impacto:**
Pequena discrepância de contrato/side-channel entre respostas `404` do middleware vs controller (ambas retornam `404` `application/problem+json` sem vazar dados) e `400` antes de `404` em `AddMember` com payload inválido.

**Correção sugerida:**
- Usar `IProblemDetailsService.TryWriteAsync` no middleware de tenant (ou unificar o formato de `404` Problem Details) e alinhar a ordem de validação de `AddMember` com `ChangeRole` se desejado.

---

#### N4 — Validação de `Cors:AllowedOrigins` suscetível a item nulo/vazio e `AddMember` sem lock transacional da organização

**Evidência:**
- `src/TalentFlow.Api/Program.cs:130-132`: `origins.Any(origin => origin.Trim() == "*" ...)` lança `NullReferenceException` se houver item nulo na configuração e não rejeita strings vazias/espaços ou URIs inválidas.
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:84-102`: diferentemente de `ChangeRole` (`:109-111`) e `Remove` (`:127-129`), `AddMember` não adquire `LockOrganizationAsync` nem revalida `IsOrganizationAdminAsync` dentro de transação.

**Impacto:**
Falha de startup pouco clara em configuração malformada de CORS; janela TOCTOU residual estreita em `AddMember` caso um admin seja removido ou a organização seja desativada concorrentemente durante a inserção de um novo membro.

**Correção sugerida:**
- Validar `string.IsNullOrWhiteSpace(origin)` e `Uri.TryCreate` (esquema `http`/`https`, sem path/query/wildcard) em `Cors:AllowedOrigins`.
- Envolver `AddMember` em transação com `LockOrganizationAsync` + rechecagem de `IsOrganizationAdminAsync`, mantendo o tratamento de conflito `409`.

---

### RISCO

#### N5 — Lacunas de testes diretos nas novas garantias e desatualização documental em `docs/API_CONTRACTS.md` (RISCO)

**Evidência:**
- Não há testes diretos cobrindo: (a) exceções de rejeição em `ApplicationDbContext.ValidateTenantWrites()` (`ApplicationDbContext.cs:92-117`); (b) corrida `RefreshAsync` vs `LogoutAsync`/`LogoutAllAsync` (`AuthService.cs:76,125-144`); (c) violação de FK da nova migration `20261130124438_AddOrganizationMembershipForeignKeys.cs`.
- `docs/API_CONTRACTS.md:23-24` ainda documenta `GET /members` como `OrganizationAdmin only` (conflitando com **N1**) e `POST /members` como `201 member` (sem refletir `MemberCreatedResponse` com `{ membershipId, role, email }`).
- Nota adicional sobre locks e migration: a análise estática das transações (`RefreshAsync`, `LogoutAsync`, `LogoutAllAsync`, `Create`, `ChangeRole`, `Remove`) **não** encontrou ciclos de deadlock (lock order consistente `AspNetUsers -> RefreshTokens`; `Organizations` nunca trava `AspNetUsers` nem `RefreshTokens`), e os handlers `OrganizationMemberHandler`/`OrganizationAdminHandler` (`OrganizationAuthorization.cs:12-38`) **falham fechado** mesmo quando usados via atributo `[Authorize(Policy = ...)]`. A nova migration (`20261130124438_AddOrganizationMembershipForeignKeys.cs`) é segura em banco limpo/consistente, mas falhará se aplicada em banco pré-existente com linhas órfãs em `Memberships` ou `Organizations`.


---

## Rodada 2

**Escopo:** reverificação independente (somente leitura em `src/` e `tests/`) das correções aplicadas no working tree para `N1`, `N2a`, `N2b`, `N3`, `N4` (CORS e `AddMember`), `AllowedHosts` e `N5`, bem como busca por regressões introduzidas nesta rodada (handlers de autorização, ordem de middleware, rate limit encadeado, `GET /members`, locks e `appsettings*.json`).

### Tabela de reverificação — Rodada 2

| Item | Status | Evidência (`arquivo:linha`) | Teste que cobre |
|---|---|---|---|
| **N1** (`GET /members` admin-only) | **CORRIGIDO** | `src/TalentFlow.Api/Controllers/OrganizationsController.cs:71-81` (`IsOrganizationAdminAsync`); `docs/API_CONTRACTS.md:23` | `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:92-94`; `tests/TalentFlow.IntegrationTests/Adversarial/RbacAndRateLimitRound2Tests.cs:22-46` |
| **N2a** (Teto agregado por IP em `AddUserOrIpPolicy`) | **PARCIAL** *(contornável → **N6**)* | `src/TalentFlow.Api/Program.cs:130-132,197-216`: `GlobalLimiter` encadeado (`60/min` em logout/logout-all, `120/min` em `/me`), porém o match por string exata em `httpContext.Request.Path.Value` (`:206-210`) é contornável com barra final (`/api/auth/me/`, `/api/auth/logout/`, `/api/auth/logout-all/`). | `tests/TalentFlow.IntegrationTests/Adversarial/RbacAndRateLimitRound2Tests.cs:49-73` (cobre `/api/auth/me` sem barra final; não testa `/logout`/`/logout-all` nem trailing slash). |
| **N2b** (`UseRateLimiter` antes do middleware de tenant) | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:160-183` (`UseAuthentication` → `UseRateLimiter` → middleware de tenant → `UseAuthorization`). | `tests/TalentFlow.IntegrationTests/Adversarial/RbacAndRateLimitRound2Tests.cs:76-106` (confirma 0 queries em `Organizations`/`Memberships` quando rejeitado com `429`). |
| **N3** (404 via `IProblemDetailsService` + `AddMember` autoriza antes de validar) | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:232-247` (`IProblemDetailsService.TryWriteAsync`, RFC 9110 `type`/`title`); `src/TalentFlow.Api/Controllers/OrganizationsController.cs:22,84-89` (`IsOrganizationAdminAsync` antes de validar `Role`/`Email`). | `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:38-51` (`404` Problem Details do middleware; sem teste específico para payload inválido em `POST /members` por Recruiter/cross-tenant). |
| **N4 — CORS** (Validação estrita de `Cors:AllowedOrigins`) | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:137-139,218-230` (`IsValidCorsOrigin` rejeita `null`, vazio/espaços, `*`, `null` literal, esquemas não-HTTP(S), `UserInfo`, path, query e fragment). | `tests/TalentFlow.IntegrationTests/Adversarial/CorsStartupRound2Tests.cs:10-43` (11 origens inválidas + `*` isolado + origens válidas). |
| **N4 — AddMember** (Lock transacional + rechecagem de admin) | **CORRIGIDO** | `src/TalentFlow.Api/Controllers/OrganizationsController.cs:92-110` (`BeginTransactionAsync`, `LockOrganizationAsync`, rechecagem de `IsOrganizationAdminAsync`, rollback e detach em `DbUpdateException`; sem ciclo de deadlock com `Create`/`ChangeRole`/`Remove`/`Refresh`/`Logout`). | `tests/TalentFlow.IntegrationTests/Adversarial/IntegrityAndConcurrencyRound2Tests.cs:18-96` (admin removido e org desativada enquanto aguardam o `FOR UPDATE`). |
| **AllowedHosts** | **CORRIGIDO** *(sem teste → **N7**)* | `src/TalentFlow.Api/appsettings.json:1-16` (`AllowedHosts: "*"` removido); `src/TalentFlow.Api/appsettings.Development.json:8` (`AllowedHosts: "*"` isolado em Development); `src/TalentFlow.Api/Program.cs:31-36` (falha no startup em `Production` se ausente, vazio ou `*`). | **Não há** teste automatizado verificando a rejeição de `AllowedHosts` em `Production` (**N7**). |
| **N5** (Testes diretos + atualização de `API_CONTRACTS.md`) | **CORRIGIDO** | `docs/API_CONTRACTS.md:23-24` atualizado (`GET /members` admin-only e `POST /members` `201 { membershipId, role, email }`). | `tests/TalentFlow.IntegrationTests/Adversarial/IntegrityAndConcurrencyRound2Tests.cs:101-194` (`ValidateTenantWrites`), `:206-237` (FKs da migration), `:256-317` (corridas `Refresh` vs `Logout`/`LogoutAll`). |

### Verificação de regressões da Rodada 2
- **Handlers de autorização (`src/TalentFlow.Api/Authorization/OrganizationAuthorization.cs:12-38`):** inalterados e fail-closed (validam `tenant.OrganizationId == routeOrgId`, `sub` GUID válido, `Organization.IsActive` e `Membership` ativa / `OrganizationAdmin`).
- **Ordem de middleware (`src/TalentFlow.Api/Program.cs:158-184`):** `UseRouting` → `UseCors` → `UseAuthentication` → `UseRateLimiter` → middleware de tenant → `UseAuthorization` → `MapControllers`. Sem regressão de autenticação, CORS ou isolamento de tenant; elimina queries de tenant em requisições `429`.
- **Locks e deadlocks:** `AddMember` (`OrganizationsController.cs:92-110`) trava apenas `Organizations(id) FOR UPDATE` (e `INSERT INTO Memberships` adquire apenas `FOR KEY SHARE` em `AspNetUsers`), mantendo ausência de ciclo com `Create`/`Refresh`/`Logout`/`LogoutAll` (que travam `AspNetUsers` e nunca travam `Organizations` existentes).
- **`appsettings.json` e `appsettings.Development.json`:** nenhuma configuração enfraquece produção (`appsettings.json` mantém `Microsoft.EntityFrameworkCore: Warning`, `Cors:AllowedOrigins: []` e sem `AllowedHosts: "*"`; `appsettings.Development.json` aplica-se apenas a `Development`).

### Novos problemas identificados na Rodada 2

#### Contagem por severidade
- **BLOCKER:** 0
- **IMPORTANT:** 1 (**N6**)
- **OPTIONAL:** 2 (**N7**, **N8**)
- **RISCO:** 0

---

#### IMPORTANT

##### N6 — Contorno do rate limit encadeado por IP via barra final (`/api/auth/me/`, `/api/auth/logout/`, `/api/auth/logout-all/`)

**Evidência:**
- `src/TalentFlow.Api/Program.cs:204-215`:
  ```csharp
  var path = httpContext.Request.Path.Value;
  var applies = name == "auth-session-write"
      ? string.Equals(path, "/api/auth/logout", StringComparison.OrdinalIgnoreCase)
          || string.Equals(path, "/api/auth/logout-all", StringComparison.OrdinalIgnoreCase)
      : string.Equals(path, "/api/auth/me", StringComparison.OrdinalIgnoreCase);
  if (!applies) return RateLimitPartition.GetNoLimiter<string>("not-applicable");
  ```
- O roteamento MVC do ASP.NET Core (`AuthController` com `[Route("api/auth")]`, `[HttpGet("me")]`, `[HttpPost("logout")]`, `[HttpPost("logout-all")]`) aceita normalmente caminhos com barra final (`/api/auth/me/`, `/api/auth/logout/`, `/api/auth/logout-all/`), para os quais `httpContext.Request.Path.Value` inclui a barra final (`"/api/auth/me/"`), fazendo `string.Equals` retornar `false` e o `GlobalLimiter` retornar `GetNoLimiter`.

**Impacto:**
O teto agregado por IP (`120 req/min` em `/api/auth/me` e `60 req/min` em `/api/auth/logout` e `/api/auth/logout-all`) é completamente contornado com uma simples barra final na URL, restaurando a amplificação linear de cota via múltiplas contas a partir de um único IP (o problema **N2a** original).

**Correção sugerida:**
- Em vez de comparar `Request.Path.Value` por string literal, verificar o metadata do endpoint já resolvido por `UseRouting()` (`Program.cs:158`):
  `httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == name`.
  Assim, qualquer variação de URL roteada para o endpoint (`trailing slash`, maiúsculas/minúsculas, etc.) passa obrigatoriamente pelo limiter encadeado por IP.

**Teste de regressão:**
- Reexecutar o cenário de `N2a` (`3 contas × 50 requisições`) apontando para `/api/auth/me/` (com barra final) confirmando `120 OK` e `30 TooManyRequests`, e adicionar teste equivalente confirmando o teto agregado de `60/min` em `/api/auth/logout/` e `/api/auth/logout-all/`.

---

#### OPTIONAL

##### N7 — `AllowedHosts` sem teste de startup em `Production` e fallback implícito para `*` em ambientes intermediários (ex.: `Staging`)

**Evidência:**
- `src/TalentFlow.Api/Program.cs:31-36` valida `AllowedHosts` somente quando `builder.Environment.IsProduction()`. Em ambientes como `Staging` (não-Development, não-Testing, não-Production), `appsettings.json` não define `AllowedHosts` e o `HostFilteringMiddleware` padrão do ASP.NET Core faz fallback implícito para `*`.
- Não existe teste automatizado validando que a ausência de `AllowedHosts` ou o valor `"*"` derruba o startup em `Production`.

**Correção sugerida:**
- Estender a guarda para `!builder.Environment.IsDevelopment() && !testing` (ou documentar a exigência explícita para `Staging`) e adicionar teste de startup para `AllowedHosts` em `Production` (análogo a `CorsStartupRound2Tests`).

---

##### N8 — Pequena divergência de campo `Detail` no 404 do middleware e `docs/SECURITY.md` desatualizado

**Evidência:**
- `src/TalentFlow.Api/Program.cs:243` inclui `Detail = "Resource not found."` no `ProblemDetails` de `WriteTenantNotFoundAsync`, campo ausente no `NotFound()` padrão do `OrganizationsController`.
- `docs/SECURITY.md:14,21` ainda descreve apenas `"Organization admin mutations"` (sem mencionar `GET /members` como admin-only) e não documenta os tetos agregados por IP (`60/min` logout, `120/min` `/me`) nem a exigência de `AllowedHosts` em produção.

**Correção sugerida:**
- Atualizar `docs/SECURITY.md:14,21` para refletir `GET /members` admin-only, os limites encadeados por IP e `AllowedHosts` em produção; alinhar opcionalmente a presença de `Detail` entre middleware e controller.


---

## Rodada 3

**Escopo:** reverificação curta independente (somente leitura em `src/` e `tests/`) das correções finais do working tree para `N6`, `N7` e `N8`, além de verificação de regressão do `GlobalLimiter` sobre `/api/auth/login`, `/api/auth/register` e `/api/auth/refresh`.

### Tabela de reverificação — Rodada 3

| Item | Status | Evidência (`arquivo:linha`) | Teste que cobre |
|---|---|---|---|
| **N6** (Teto por IP em `AddUserOrIpPolicy` sem comparação literal frágil de path) | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:130-132,158-161,197-213`: `GlobalLimiter` consulta `httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName` após `UseRouting()` (`:158`), aplicando o teto agregado por IP a qualquer variação de URL roteada ao endpoint (barra final, caixa, ponto-e-vírgula/`%2F`). | `tests/TalentFlow.IntegrationTests/Adversarial/RateLimitPathBypassN6Tests.cs:19-81` (cobre `/me`, `/logout` e `/logout-all` com variações de barra final, caixa e combinações mistas); `tests/TalentFlow.IntegrationTests/Adversarial/RbacAndRateLimitRound2Tests.cs:49-73`. |
| **N7** (`AllowedHosts` obrigatório e sem `*` fora de `Development`/`Testing` + teste) | **PARCIAL** *(código corrigido; sem teste)* | `src/TalentFlow.Api/Program.cs:31-36` rejeita `AllowedHosts` ausente, vazio ou com segmento `""`/`"*"` no startup para qualquer ambiente fora de `Development` e `Testing` (cobrindo `Staging` e `Production`); `appsettings.json` sem `AllowedHosts` e `appsettings.Development.json:8` isolado em `Development`. | **Nenhum teste automatizado** em `tests/` cobrindo a falha de startup de `AllowedHosts` fora de `Development`/`Testing`. |
| **N8** (`Detail` do 404 alinhado e `docs/SECURITY.md` fiel ao estado real) | **CORRIGIDO** | `src/TalentFlow.Api/Program.cs:229-243` removeu `Detail`, igualando o payload `404` RFC 9110 (`status`, `title: "Not Found"`, `type`) ao `NotFound()` do controller; `docs/SECURITY.md:14,21,25` atualizado para refletir `GET /members` admin-only, tetos agregados por IP (`60/min` logout, `120/min` `/me`) e exigência de `AllowedHosts` fora de `Development`/`Testing`. | `tests/TalentFlow.IntegrationTests/Adversarial/AuthorizationAndTenantTests.cs:38-53` (`404` `application/problem+json` sem dados da org). |

### Verificação de regressões da Rodada 3
- **Impacto do `GlobalLimiter` em `/api/auth/login`, `/api/auth/register` e `/api/auth/refresh`:** **nenhuma regressão.** Os três endpoints usam respectivamente `"auth-login"`, `"auth-register"` e `"auth-refresh"` (`src/TalentFlow.Api/Controllers/AuthController.cs:20,31,41`), portanto `string.Equals(endpointPolicy, name, StringComparison.Ordinal)` em `Program.cs:207` retorna `false` tanto para `"auth-session-write"` quanto para `"auth-me"`, devolvendo `RateLimitPartition.GetNoLimiter` e mantendo intactas as políticas individuais de `login` (`10/min`), `register` (`10/min`) e `refresh` (`20/min`).
- **Ordem de middleware e isolamento:** `UseRouting` (`:158`) → `UseCors` (`:159`) → `UseAuthentication` (`:160`) → `UseRateLimiter` (`:161`) → middleware de tenant (`:162`) → `UseAuthorization` (`:183`) permanece íntegra; `GetEndpoint()` já está populado quando `UseRateLimiter()` executa.

### Novos problemas identificados na Rodada 3
- **BLOCKER:** 0
- **IMPORTANT:** 0
- **OPTIONAL:** 0 *(permanece apenas a lacuna de teste de startup de `AllowedHosts` já registrada em **N7**)*
- **RISCO:** 0
