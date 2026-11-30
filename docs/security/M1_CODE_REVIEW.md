# M1 — Revisão de código de segurança

**Escopo:** revisão somente leitura da implementação do milestone M1 no commit `ff27759bf8aa8f355d66ceadfd683aaa76439c0e` (`feat(m1): identity, JWT refresh rotation, organizations, memberships, tenant isolation`) em `src/TalentFlow.Api`, `src/TalentFlow.Infrastructure`, `src/TalentFlow.Domain`, `tests/`, arquivos de configuração e histórico Git, confrontando com `docs/M1_SPEC.md` (incluindo as decisões vinculantes de `docs/security/M1_DESIGN_REVIEW.md`).

> **Nota sobre estado do working tree:** durante a auditoria somente leitura havia uma modificação local não commitada em `src/TalentFlow.Api/Program.cs` ajustando o handler `OnRejected` do rate limiter. Todos os números de linha e achados abaixo referenciam o commit `ff27759` (`HEAD`), com menção explícita onde a alteração local toca o ponto avaliado.

## Resumo por severidade

- **BLOCKER:** 0
- **IMPORTANT:** 5
- **OPTIONAL:** 5
- **RISCO (hipóteses / riscos condicionais):** 3

## Matriz de verificação dos controles de segurança

| Controle verificado | Status | Evidência (`arquivo:linha`) |
|---|---|---|
| Registro sem autoatribuição de papéis | OK | `src/TalentFlow.Api/Controllers/AuthController.cs:14-15,20-29`; `src/TalentFlow.Infrastructure/Services/AuthService.cs:29-37` (DTO aceita apenas `Email`, `Password`, `DisplayName`; atribui sempre `"Candidate"`). |
| Autorização por `Membership` no banco | PARCIAL (**I1**, **I3**) | `src/TalentFlow.Api/Program.cs:145`; `src/TalentFlow.Api/Controllers/OrganizationsController.cs:62-65,72,84,101,118,132-134` consulta `db.Memberships` sem confiar em claims de org, mas sem policies `IAuthorizationRequirement` (Regra 10 / I3), com TOCTOU em `ChangeRole`/`Remove` e sem validar `Organization.IsActive`. |
| Rota `org` igual ao tenant (`X-Organization-Id`) | OK (com ressalvas **I1**, **O1**) | `src/TalentFlow.Api/Program.cs:137-147` valida `X-Organization-Id` contra membership ativa; `src/TalentFlow.Api/Controllers/OrganizationsController.cs:61,132-134` exige `tenant.OrganizationId == id` em todas as rotas `{id:guid}`. |
| Query filters e uso de `IgnoreQueryFilters` | PARCIAL (**I5**) | `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:61-69` aplica filtro fail-closed (`TenantOrganizationId != null && entity.OrganizationId == TenantOrganizationId`) a todo `ITenantEntity` (`Membership`). Único `IgnoreQueryFilters()` em `src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs:14`, restrito a `m.UserId == userId && m.RemovedAt == null`. Falta o teste automatizado/grep exigido em I3. |
| Atomicidade e replay do refresh token | OK (com **R1**, **O3**) | `src/TalentFlow.Infrastructure/Services/AuthService.cs:65-115`: transação + `SELECT ... FOR UPDATE` (`:72`) + `ExecuteUpdateAsync` condicional (`:87-88`) + revogação total da família em replay/reuso/corrida (`:74-80,89-94`) + revalidação de usuário ativo e `SecurityStampSnapshot` (`:95-101`). |
| Validação JWT (HS256, issuer, audience, lifetime, skew) | OK (com **O5**) | `src/TalentFlow.Api/Program.cs:16-24,58-70`: falha no startup sem `Jwt:SigningKey` fora de `Testing` e se `< 32` bytes UTF-8; `ValidAlgorithms = [HmacSha256]`, `ValidateIssuer`, `ValidateAudience`, `ValidateLifetime`, `ClockSkew = 20s`, `ValidateIssuerSigningKey`, `MapInboundClaims = false`. |
| Checagem de sessão e usuário ativo por request | OK | `src/TalentFlow.Api/Program.cs:73-87`: `OnTokenValidated` consulta PostgreSQL sem cache em toda request autenticada verificando `IsActive`, `SecurityStamp == ssv` e existência de token não revogado e não expirado na família `sid`. |
| Hash do refresh token | OK | `src/TalentFlow.Infrastructure/Services/AuthService.cs:170,174`: 48 bytes via `RandomNumberGenerator.GetBytes(48)` (Base64Url), armazenado somente como SHA-256 hex (`MaxLength(64)`, índice único em `ApplicationDbContext.cs:43,46`). |
| Lockout e resposta genérica de login | OK (com **O4**) | `src/TalentFlow.Api/Program.cs:37-44`: senha mín. 10, lockout 5 falhas / 15 min / `AllowedForNewUsers = true`; `src/TalentFlow.Infrastructure/Services/AuthService.cs:48-53` (`lockoutOnFailure: true`); `src/TalentFlow.Api/Controllers/AuthController.cs:36` retorna 401 genérico. |
| Rate limiting | FALHA (**I2**, **R2**) | `src/TalentFlow.Api/Program.cs:93-111,160-163`: políticas configuradas, porém `OnRejected` (`:98-99`) sobrescreve `Content-Type` para `application/json` em vez de `application/problem+json` e `AuthController.cs:41,51,64,73` compartilha o bucket `"auth-refresh"` entre `/refresh` anônimo e `/logout`/`/logout-all`/`/me` autenticados. |
| Problem Details sem stack trace | PARCIAL (**I2**, **O1**) | `src/TalentFlow.Api/Program.cs:50-55,120`: `AddProblemDetails` remove `exception` e (fora de Dev) `traceId`; `UseExceptionHandler()` não expõe stack trace em produção; `/health/live` e `/health/ready` (`:153-154`) sem detalhes; OpenAPI restrito a Development (`:155`). Porém 429 (`:98-99`) e 404 do middleware de tenant (`:142,146`) fogem do contrato `application/problem+json`. |
| PII / tokens em logs e auditoria | OK (com **O3**) | Nenhum `ILogger`/`Console.Write` em `src/`; `EnableSensitiveDataLogging` não habilitado (`Program.cs:31-32`); `AuditEvent` (`AuthService.cs:45,51,59,77,123,131`; `OrganizationsController.cs:39,92,110,127`) grava apenas GUIDs, ação e IP — sem e-mail, senha ou tokens. Refresh trafega apenas no corpo JSON. |
| Segredos no repo e histórico Git | OK | Varredura nos 4 commits (`c762fe3`..`ff27759`) e arquivos rastreados: nenhum segredo real; `.env` ignorado em `.gitignore:8-10` e ausente do histórico; `.env.example:3` tem apenas placeholder; `docker-compose.yml:7` exige variável externa; testes geram chave aleatória em runtime (`tests/TalentFlow.IntegrationTests/AuthFlowTests.cs:21`). |
| CORS fail-closed e security headers | OK (com **O3**) | `src/TalentFlow.Api/appsettings.json:12-14` (`AllowedOrigins: []`); `src/TalentFlow.Api/Program.cs:113-117` não libera origens quando vazio e não chama `AllowCredentials()`; `Program.cs:121-131` injeta `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer` e `Cache-Control: no-store` em `/api/auth`. |
| Migration inicial | OK (com **O2**) | `src/TalentFlow.Infrastructure/Migrations/20261130121102_InitialM1.cs:13-365`: reproduzível e reversível (`Down` respeita ordem de FKs); índices únicos cobrem `NormalizedEmail`, `Slug`, `TokenHash` e `(UserId, OrganizationId) WHERE "RemovedAt" IS NULL`. Faltam FKs em `Memberships` e `Organizations.CreatedByUserId`. |

---

## BLOCKER

Nenhum finding `BLOCKER` confirmado no commit `ff27759`.

---

## IMPORTANT

### I1 — Autorização de organização ad-hoc (sem policies de requirement/recurso) e condição de corrida TOCTOU em `ChangeRole`/`Remove`

**Evidência:**
- `docs/M1_SPEC.md:22,52` (Regra 10 e Decisão I3) exige policies baseadas em requirement + recurso (`OrganizationMemberRequirement`, `OrganizationAdminRequirement`) vinculando `routeOrgId == tenant resolvido` e `Membership` ativa.
- `src/TalentFlow.Api/Program.cs:90-91` registra apenas `FallbackPolicy` (`RequireAuthenticatedUser()`), sem nenhuma policy/handler de organização.
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:61,72,84,100-104,118-121,132-134` aplica autorização manualmente via métodos privados `TenantMatches` e `IsAdminAsync`.
- Em `ChangeRole` (`OrganizationsController.cs:100-104`) e `Remove` (`OrganizationsController.cs:118-121`), `IsAdminAsync(id, ct)` é executado **antes** de abrir a transação e adquirir o lock `LockOrganizationAsync` (`SELECT ... FOR UPDATE`).
- Em `ChangeRole` (`OrganizationsController.cs:100-101`), `TryRole(request.Role, out var role)` executa **antes** de `IsAdminAsync(id, ct)`, retornando `400 ValidationProblem` em vez de `404` para um chamador sem permissão ou cross-tenant que envie `role` inválida.

**Impacto:**
1. **Janela TOCTOU de autorização:** em uma organização com 3 administradores (A, B, C) ou 2 administradores e 1 recrutador (A, B, R), se A remover/rebaixar B concorrentemente enquanto B solicita remover R ou rebaixar C, ambos passam em `IsAdminAsync` antes do lock; após A commitar a remoção de B, B adquire o lock e conclui a mutação privilegiada mesmo já não sendo membro/admin ativo. (O invariante do último admin continua protegido no caso de 2 admins porque a contagem roda dentro do lock.)
2. **Falha aberta por omissão futura:** sem policies declarativas no pipeline de autorização, novas actions/controllers em M2+ dependem de disciplina manual para chamar `TenantMatches`/`IsAdminAsync`.
3. **Inconsistência de resposta cross-tenant:** `PATCH /api/organizations/{id}/members/{membershipId}` diferencia erro `400` antes de validar autorização/tenant.

**Correção sugerida:**
- Implementar `OrganizationMemberRequirement` e `OrganizationAdminRequirement` com `IAuthorizationHandler` que valide `routeOrgId == ICurrentTenant.OrganizationId`, `Organization.IsActive` e `Membership` ativa no banco, retornando `404` de forma consistente.
- Dentro da transação após `LockOrganizationAsync` em `ChangeRole` e `Remove` (e opcionalmente em `AddMember`), revalidar que o `UserId()` chamador continua com `Membership` ativa de `OrganizationAdmin`.
- Em `ChangeRole`, validar autorização/tenant antes de validar o campo `role`.

**Teste de regressão:**
- Em PostgreSQL (Testcontainers), com 2 admins (A, B) e 1 recrutador (R): sincronizar A removendo B e B removendo R (ou rebaixando um 3º admin C); validar que, se A vencer o lock, a operação de B falha com `404` e R permanece ativo.
- Enviar `PATCH /api/organizations/{orgB}/members/{anyId}` com `{ "role": "invalid" }` autenticado apenas na org A; confirmar `404` (não `400`).

---

### I2 — Rate Limiter: `Content-Type` incorreto em 429 no commit `feat(m1)` e bucket `"auth-refresh"` compartilhado entre `/refresh` anônimo e `/logout`/`/logout-all`/`/me` autenticados

**Evidência:**
- `src/TalentFlow.Api/Program.cs:96-105` (no commit `ff27759`):
  ```csharp
  context.HttpContext.Response.ContentType = "application/problem+json";
  await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails { ... }, cancellationToken: token);
  ```
  `HttpResponseJsonExtensions.WriteAsJsonAsync` sem o parâmetro `contentType` sobrescreve `Response.ContentType` para `application/json; charset=utf-8` e não inclui `Retry-After`. *(Há uma alteração local não commitada em `Program.cs` no working tree endereçando este trecho, mas o commit `ff27759` auditado contém o defeito.)*
- `src/TalentFlow.Api/Program.cs:108` e `src/TalentFlow.Api/Controllers/AuthController.cs:41,51,64,73`: a mesma política `"auth-refresh"` (`20/min` por IP) é aplicada ao endpoint anônimo `POST /api/auth/refresh` (`:41`) e aos endpoints autenticados `POST /api/auth/logout` (`:51`), `POST /api/auth/logout-all` (`:64`) e `GET /api/auth/me` (`:73`).

**Impacto:**
1. Respostas `429` no commit `ff27759` violam o contrato `application/problem+json` (`docs/M1_SPEC.md:20`, `docs/API_CONTRACTS.md:3`).
2. **DoS sobre revogação de sessão em IP compartilhado (NAT/escritório):** 20 requisições anônimas inválidas em `POST /api/auth/refresh` a partir do mesmo IP esgotam a janela de `"auth-refresh"` e bloqueiam com `429` usuários legítimos tentando chamar `POST /api/auth/logout` ou `POST /api/auth/logout-all` (impedindo contenção imediata de sessão comprometida), além de chamadas normais a `GET /api/auth/me` competirem pela mesma cota de refresh.

**Correção sugerida:**
- Usar `IProblemDetailsService.TryWriteAsync` (ou passar `contentType: "application/problem+json"` / `JsonSerializer.SerializeAsync`) em `OnRejected` e emitir o cabeçalho `Retry-After` a partir de `MetadataName.RetryAfter`.
- Separar políticas de rate limit distintas para `/api/auth/refresh` (anônimo, por IP), `/api/auth/logout` + `/api/auth/logout-all` (autenticado, particionado por `userId` com fallback de IP) e `/api/auth/me` (cota de leitura separada).

**Teste de regressão:**
- Exceder o limite em `/api/auth/login` e validar `429`, `Content-Type: application/problem+json` (media type) e presença de `Retry-After` e payload Problem Details sem stack trace.
- Esgotar `POST /api/auth/refresh` com requisições anônimas do mesmo IP e confirmar que um usuário autenticado ainda consegue executar `POST /api/auth/logout` e `POST /api/auth/logout-all` com `204`.

---

### I3 — Organização desativada (`Organization.IsActive == false`) continua acessível no middleware de tenant e nos endpoints `/members*`

**Evidência:**
- `src/TalentFlow.Domain/Organization.cs:23,33` define `IsActive` e `Deactivate()`.
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:50,64` filtra `o.IsActive` em `GET /api/organizations` (`Mine`) e `GET /api/organizations/{id}` (`Get`).
- `src/TalentFlow.Api/Program.cs:145` (middleware de tenant) verifica apenas `db.Memberships.AnyAsync(m => m.UserId == uid && m.OrganizationId == oid && m.RemovedAt == null)`, sem checar `Organization.IsActive`.
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:70-136` (`Members`, `AddMember`, `ChangeRole`, `Remove`, `IsAdminAsync`, `LockOrganizationAsync`) nunca verifica `Organization.IsActive`.

**Impacto:**
Uma organização desativada retorna `404` em `GET /api/organizations/{id}`, mas continua aceitando `X-Organization-Id` e permitindo listar, adicionar, alterar papéis e remover membros via `/api/organizations/{id}/members*`, quebrando o estado de desativação do tenant e permitindo mutações administrativas em organizações inativas.

**Correção sugerida:**
- Exigir `Organization.IsActive == true` no middleware/handler de resolução de tenant (`Program.cs:145`), em `IsAdminAsync` e em `LockOrganizationAsync` (`WHERE "Id" = {id} AND "IsActive" = TRUE FOR UPDATE`).

**Teste de regressão:**
- Desativar uma organização no banco (`IsActive = false`) e tentar `GET/POST /api/organizations/{id}/members`, `PATCH` e `DELETE` com um `OrganizationAdmin` da própria org; confirmar `404` em todas as rotas.

---

### I4 — Combinação de onboarding aberto (B1) com `AddMember` direto por e-mail expõe `UserId`/`DisplayName` de contas ativas e força associação sem consentimento

**Evidência:**
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:26-43`: qualquer conta recém-registrada (`Candidate`) pode criar até 3 organizações e receber `OrganizationAdmin` imediatamente (conforme B1).
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:81-95`: `POST /api/organizations/{id}/members` recebe qualquer `Email`, consulta globalmente `users.FindByEmailAsync(request.Email)` (`:86`), verifica `user.IsActive` (`:87`), cria `Membership` ativa sem convite/aceite (`:90-93`) e retorna `201 Created` com `new MemberResponse(membership.Id, user.Id, user.Email!, user.DisplayName, ...)` (`:94`).

**Impacto:**
Embora a spec M1 (regra 3) tenha previsto adição direta por e-mail sem fluxo de convites nesta etapa, a combinação com B1 permite que qualquer usuário malicioso autenticado crie uma organização descartável e use `POST /api/organizations/{id}/members` (`30 req/min`) como:
1. **Oráculo de contas ativas e coleta de PII:** distingue contas ativas vs inexistentes/inativas e extrai `UserId` e `DisplayName` de qualquer usuário da plataforma (candidatos, recrutadores de outras empresas ou `PlatformAdmin`).
2. **Associação não consensual:** força terceiros a aparecerem como membros da organização do atacante (inclusive poluindo o retorno de `GET /api/organizations` da vítima).

**Correção sugerida:**
- Evoluir a gestão de equipe para convite assíncrono com token/aceite explícito pelo convidado (sem expor `UserId`/`DisplayName` nem criar `Membership` antes do aceite) ou, se o fluxo direto sem convite permanecer aceito temporariamente no M1, restringir o escopo/disclosure da resposta, bloquear adição de `PlatformAdmin` se aplicável e documentar formalmente o risco aceito e o prazo de correção em `docs/SECURITY.md`.

**Teste de regressão:**
- Após migrar para convite (ou aplicar restrição): validar que `POST /api/organizations/{id}/members` não revela `DisplayName`/`UserId` de terceiros antes do aceite e que o alvo não aparece com membership ativa sem consentimento.

---

### I5 — Ausência da barreira automatizada contra `IgnoreQueryFilters` exigida pela decisão vinculante I3 (e ausência de guarda de escrita tenant no `ApplicationDbContext`)

**Evidência:**
- `docs/M1_SPEC.md:52` (Decisão I3 vinculante): *"`IgnoreQueryFilters` proibido fora de uma classe única e auditada (teste de arquitetura/grep garante)."*
- `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs:1-58` valida apenas `ProjectReference` e `PackageReference` nos `.csproj`; não há nenhum teste verificando ocorrências de `IgnoreQueryFilters` (nem de `FromSqlRaw`/`ExecuteSqlRaw`).
- `.github/workflows/ci.yml:1-15` executa apenas `dotnet build` e `dotnet test`, sem verificação de grep no pipeline.
- `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:9-70` não faz override de `SaveChanges`/`SaveChangesAsync` para garantir que gravações em `ITenantEntity` não alterem `OrganizationId` nem gravem fora do `TenantOrganizationId` quando um tenant está ativo.

**Impacto:**
No M1 atual, o único uso de `IgnoreQueryFilters()` está corretamente restrito a `MembershipQueries.cs:14` e toda gravação de `Membership` atribui `OrganizationId` no servidor; entretanto, sem o teste de arquitetura/CI exigido por I3, regressões em M2+ podem introduzir `IgnoreQueryFilters()` ou escrita cross-tenant silenciosamente sem quebrar o build.

**Correção sugerida:**
- Adicionar teste em `tests/TalentFlow.ArchitectureTests/` escaneando todos os arquivos `.cs` de `src/` para garantir que `IgnoreQueryFilters` apareça exclusivamente em `MembershipQueries.cs` (e opcionalmente bloquear `FromSqlRaw`/`ExecuteSqlRaw` fora de lista auditada).
- Considerar override defensivo de `SaveChanges`/`SaveChangesAsync` em `ApplicationDbContext` para impedir mutação de `OrganizationId` em entidades `ITenantEntity` já persistidas e validar consistência com `TenantOrganizationId` (com exceção controlada apenas na criação de nova organização).

**Teste de regressão:**
- Teste de arquitetura falhando imediatamente caso qualquer arquivo em `src/` diferente de `MembershipQueries.cs` contenha `IgnoreQueryFilters`.

---

## OPTIONAL

### O1 — Resposta `404` do middleware de tenant sem Problem Details e acoplamento ao prefixo `/api/organizations`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:137-147`: quando `X-Organization-Id` é inválido ou pertence a outra org, o middleware define `context.Response.StatusCode = StatusCodes.Status404NotFound; return;` sem escrever corpo `application/problem+json` (e `UseStatusCodePages()` não está registrado).
- `src/TalentFlow.Api/Program.cs:137` condiciona a resolução de tenant a `context.Request.Path.StartsWithSegments("/api/organizations")`.

**Impacto:**
Cria discrepância observável entre `404` com corpo vazio (falha no middleware de tenant) e `404` com `application/problem+json` (retornado pelo controller em header ausente ou rota divergente), contrariando `docs/API_CONTRACTS.md:3`, e exigirá manutenção manual ao introduzir rotas multi-tenant fora de `/api/organizations` nos próximos milestones.

**Correção sugerida:**
- Escrever `404` via `IProblemDetailsService.TryWriteAsync` no middleware (ou consolidar a validação no handler de autorização) e desacoplar a resolução de tenant do prefixo literal `/api/organizations` usando metadata/atributos de endpoint.

**Teste de regressão:**
- Comparar `StatusCode`, `Content-Type` (`application/problem+json`) e estrutura JSON de `GET /api/organizations/{orgB}` com header `X-Organization-Id: orgB` vs `X-Organization-Id: orgA` vs sem header; confirmar respostas indistinguíveis.

---

### O2 — Integridade referencial incompleta na migration `InitialM1`

**Evidência:**
- `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:26-39` e `src/TalentFlow.Infrastructure/Migrations/20261130121102_InitialM1.cs:75-105`:
  - `Memberships` não declara Foreign Keys para `AspNetUsers(Id)` nem `Organizations(Id)`.
  - `Organizations.CreatedByUserId` não declara Foreign Key para `AspNetUsers(Id)` nem índice (apesar de `OrganizationsController.cs:35` executar `CountAsync(x => x.CreatedByUserId == userId)` a cada criação).

**Impacto:**
O banco não garante integridade referencial para `Memberships` e `Organizations.CreatedByUserId` (possibilitando registros órfãos em operações administrativas/migrations futuras) e faz scan em `Organizations` ao contar organizações por criador.

**Correção sugerida:**
- Adicionar FKs em `Memberships` (`UserId -> AspNetUsers`, `OrganizationId -> Organizations`) e `Organizations.CreatedByUserId -> AspNetUsers` (com `DeleteBehavior.Restrict`), além de índice em `Organizations.CreatedByUserId`, em uma migration subsequente.

**Teste de regressão:**
- Verificar no banco de integração que a inserção direta de `Membership` com `OrganizationId` ou `UserId` inexistente é rejeitada por constraint de FK.

---

### O3 — Hardening de validação de entrada, CORS, auditoria de replay e logs de produção

**Evidência:**
- `src/TalentFlow.Api/Controllers/AuthController.cs:16-18`: `LoginRequest.Password`, `RefreshRequest.RefreshToken` e `LogoutRequest.RefreshToken` têm `[Required]`, mas não definem `[StringLength]` / `[MaxLength]` (ao contrário de `RegisterRequest.Password` em `:15`).
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:89-94`: quando `consumed != 1` (colisão/replay), revoga a família mas não grava `AuditEvent` `"auth.refresh.replay"` (diferente de `:77`).
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:88-93`: `AddMember` não captura `DbUpdateException` caso duas requisições concorrentes adicionem o mesmo usuário à mesma organização, resultando em `500` em vez de `409`.
- `src/TalentFlow.Api/Program.cs:113-117`: `Cors:AllowedOrigins` não valida na inicialização a rejeição explícita de entradas como `"*"`, `"null"` ou URLs inválidas.
- `src/TalentFlow.Api/appsettings.json:4,15`: `"Default": "Information"` faz `Microsoft.EntityFrameworkCore.Database.Command` logar SQL em produção (sem parâmetros, pois `EnableSensitiveDataLogging` está desligado), e `"AllowedHosts": "*"` está aberto.
- `src/TalentFlow.Api/Program.cs:79`: `OnTokenValidated` usa `TimeProvider.System.GetUtcNow()` diretamente em vez de resolver `TimeProvider` via DI.

**Impacto:**
Baixo impacto isolado; reduz defesa em profundidade contra payloads longos em PBKDF2, lacuna pontual de trilha de auditoria e ruído de configuração em produção.

**Correção sugerida:**
- Limitar tamanho máximo em `LoginRequest.Password` (`128`), `RefreshToken` (`256`); auditar `auth.refresh.replay` também no ramo `consumed != 1`; capturar `DbUpdateException` em `AddMember` para retornar `409`; rejeitar `"*"`/`"null"` em `Cors:AllowedOrigins` no startup; definir `Microsoft.EntityFrameworkCore: Warning` e restringir `AllowedHosts` no ambiente de produção; resolver `TimeProvider` via DI em `OnTokenValidated`.

---

### O4 — Side-channel de temporização no login para e-mail inexistente

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:41-48`: quando `users.FindByEmailAsync(email)` retorna `null`, o método grava o `AuditEvent` e retorna `null` sem executar verificação PBKDF2 (`CheckPasswordSignInAsync` só roda na linha 48 quando o usuário existe).

**Impacto:**
Diferença mensurável de latência entre e-mail cadastrado e não cadastrado em `POST /api/auth/login` permite enumeração por tempo (risco reduzido porque a enumeração no registro já foi aceita em O1 e há rate limit de 10/min por IP).

**Correção sugerida:**
- Executar uma verificação dummy de hash PBKDF2 (via `IPasswordHasher<ApplicationUser>`) quando `user is null` para aproximar o tempo de resposta.

---

### O5 — Fallback de connection string local fora de `Testing` e acesso inconsistente a `Jwt:Issuer`/`Jwt:Audience`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:25-26`: fora de `Testing`, a ausência de `ConnectionStrings:DefaultConnection` não falha explicitamente na validação de configuração — cai em `"Host=localhost;Database=talentflow;Username=talentflow"`.
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:153-154`: usa `configuration["Jwt:Issuer"]!` e `configuration["Jwt:Audience"]!` sem o fallback `"TalentFlow"` / `"TalentFlow.Api"` presente em `Program.cs:23-24`.

**Impacto:**
Sem impacto explorável direto (não contém senha); pode gerar erro tardio ou `NullReferenceException` se `Jwt:Issuer`/`Audience` forem sobrescritos como vazios em ambiente mal configurado.

**Correção sugerida:**
- Falhar explicitamente no startup fora de Development/Testing se `ConnectionStrings:DefaultConnection` estiver ausente e centralizar `JwtOptions` validado via `IOptions<JwtOptions>` com `ValidateOnStart()`.

---

## RISCO (hipóteses / riscos condicionais)

### R1 — Corrida entre `RefreshAsync` e `LogoutAsync`/`LogoutAllAsync` sob `READ COMMITTED` no PostgreSQL (RISCO)

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:68-109` (`RefreshAsync`) bloqueia apenas a linha do refresh token atual (`SELECT ... FOR UPDATE` em `:72`) e insere uma nova linha `next` na mesma família (`:104`).
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:117-132` (`LogoutAsync` e `LogoutAllAsync`) executam `ExecuteUpdateAsync` sobre `RefreshTokens` sem lock de família ou da linha do usuário (`AspNetUsers FOR UPDATE`).

**Impacto potencial:**
Sob o nível de isolamento padrão `READ COMMITTED` do PostgreSQL, se `Logout`/`LogoutAll` iniciar a varredura de `UPDATE` enquanto `RefreshAsync` ainda está inserindo `next`, a nova linha commitada pelo `RefreshAsync` pode não ser alcançada pelo `UPDATE` do logout, mantendo a sessão ativa mesmo após `204 No Content`. (Hipótese de concorrência dependente de escalonamento; não reproduzida experimentalmente nesta revisão estática.)

**Correção sugerida:**
- Serializar `RefreshAsync`, `LogoutAsync` e `LogoutAllAsync` bloqueando a linha do usuário (`AspNetUsers FOR UPDATE`) ou uma tabela/registro dedicado de `SessionFamily` com coluna `RevokedAt` (eliminando a necessidade de atualizar múltiplas linhas de token para revogar a família).

---

### R2 — Particionamento de rate limit por `RemoteIpAddress` atrás de proxy reverso e `/health/ready` anônimo sem throttling (RISCO)

**Evidência:**
- `src/TalentFlow.Api/Program.cs:160-163` particiona todos os rate limiters por `httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"`, sem configuração de `UseForwardedHeaders`.
- `src/TalentFlow.Api/Program.cs:154` expõe `GET /health/ready` anonimamente consultando PostgreSQL (`AddDbContextCheck`) sem rate limiting.

**Impacto potencial:**
1. Em produção atrás de proxy reverso/load balancer (Nginx, Cloudflare, ALB, Ingress), `RemoteIpAddress` será o IP interno do proxy para todos os clientes, colapsando todos os usuários em um único bucket (10 logins inválidos derrubam o login global).
2. Se `/health/ready` ficar exposto à internet pública sem proteção no edge, requisições anônimas em massa podem pressionar o pool de conexões do PostgreSQL.

**Correção sugerida:**
- Configurar `ForwardedHeadersOptions` com `KnownProxies`/`KnownNetworks` explícitos antes do deploy atrás de proxy reverso e manter `/health/ready` restrito à rede interna / probes de infraestrutura (ou aplicar rate limit/cache curto).

---

### R3 — Riscos residuais já aceitos/documentados para M1 (RISCO)

**Evidência:**
- `src/TalentFlow.Api/Program.cs:93-111` (rate limiter em memória, single-instance); `src/TalentFlow.Api/Controllers/AuthController.cs:38,48` (refresh token no corpo JSON); `src/TalentFlow.Domain/AuditEvent.cs:18` e `src/TalentFlow.Infrastructure/Identity/RefreshToken.cs:15` (armazenamento de IP sem política de retenção).
- Documentados em `docs/SECURITY.md:8,20,22,24` e `docs/adr/0003-refresh-token-rotation.md:22-24` conforme decisões I6, I7, O2 e O4.

**Impacto potencial:**
Escalar horizontalmente sem rate limiter distribuído multiplica cotas; eventual XSS no frontend pode exfiltrar refresh tokens de 14 dias; retenção indefinida de IP exige política de privacidade/expurgo no M8; rotação de `Jwt:SigningKey` ainda invalida todos os access tokens ativos.
