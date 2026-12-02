# M9 — Revisão independente de desenho de segurança (Hardening)

**Escopo:** revisão somente leitura de `docs/M9_SPEC.md`, confrontada com o código real em `src/`, `.github/workflows/ci.yml`, `docker-compose.yml`, `docs/SECURITY.md` e o inventário consolidado de M1–M8 (`Program.cs`, `appsettings.json`, `appsettings.Development.json`, `AuthController.cs`, `AuthService.cs`, `ApplicationUser.cs`, `InvitationsController.cs`, `InvitationService.cs`, `Delivery.cs`, `Dispatch.cs`, `AnalyticsRateLimiting.cs`, `AdminRateLimiting.cs`, `LocalFileStorage.cs`, `StorageEncryptionOptions.cs`, `ClamAvScanner.cs`, `ResumeScanService.cs`, `ScannerRegistration.cs`, `RecruiterApplicationsController.cs`, `PublicJobsController.cs`, `PublicJobQueries.cs`, `CandidateAssessmentQueries.cs`, `CandidateInterviewQueries.cs`, `Interviews.cs`, `InterviewsController.cs`, `OrganizationsController.cs`, `AuditEventsController.cs`, `RetentionMaintenanceQueries.cs`, `DeletionMaintenanceQueries.cs`, `ApplicationDbContext.cs`, `LayerDependencyTests.cs`, `TalentFlow.Api.csproj`, `TalentFlow.Infrastructure.csproj`). Nenhum arquivo em `src/` ou `tests/` foi alterado. Os itens abaixo são lacunas, conflitos e riscos de **desenho**, anteriores à implementação do M9.

---

## Resumo por severidade

- **BLOCKER:** **6**
  - **B1** — `ForwardedHeaders`/`KnownProxies`/`KnownNetworks` e ordem de middleware ausentes em `Program.cs`: risco de spoofing de IP/esquema/host via `KnownProxies` default (`127.0.0.1`/`::1`) do ASP.NET Core, ausência de chave explícita de topologia (`Direct` vs `ReverseProxy`), perigo de habilitar `X-Forwarded-Host` contra `AllowedHosts`, `ForwardLimit` indefinido e acoplamento com `UseRateLimiter`/HSTS.
  - **B2** — Incompatibilidade estrutural e lacunas críticas na Onda 2 (e-mail, confirmação de endereço e convites): quebra frontal da suíte M1–M8 se `EmailConfirmed` bloquear login/aceite sem estratégia limpa; ausência de entidade/tabela de token de uso único com hash (`EmailConfirmationTokens` não pode ser substituído pelo token stateless do Identity); omissão de `AuthService.cs`, `InvitationService.cs`, `Dispatch.cs`, `DeletionMaintenanceQueries.cs` e `ApplicationDbContext.cs` do escopo da Onda 2; `NotificationDelivery` sem e-mail exigindo lookup filtrado por `IsActive && EmailConfirmed`; e bloqueio atual de `Invitations:Enabled` em `Dispatch.cs:64-66`.
  - **B3** — Sobreposição grave de propriedade de arquivos entre as Ondas 1–4 e conflito garantido de migrations / `ApplicationDbContextModelSnapshot.cs` (`Program.cs`, `ApplicationDbContext.cs`, `InvitationService.cs`, `AuthService.cs`, `Dispatch.cs`, `DeletionMaintenanceQueries.cs`, `docs/SECURITY.md`), além de nomes de arquivos divergentes da árvore real (`INotificationSender.cs` → `Delivery.cs`; `.github/workflows/ci.yml` já existente).
  - **B4** — Rate limiter distribuído sem backend definido (zero pacote Redis nos `.csproj` e zero serviço em `docker-compose.yml`), sem política vinculante de falha/timeout (fail-closed/degradação estrita em rotas sensíveis, nunca fail-open), exigência de preservar seleção por `EnableRateLimitingAttribute` metadata + baldes encadeados usuário/IP nas 34 políticas atuais, falta de mecanismo técnico real para impor `single-instance` (ex.: `pg_try_advisory_lock` de sessão), e `/health/ready` anônimo sem throttling (`Program.cs:294`).
  - **B5** — Isolamento do ClamAV insuficiente em `docker-compose.yml` (tag mutável `:stable`, sem `cap_drop`/`no-new-privileges`/limites de recursos/rede isolada, e `db` exposto em `0.0.0.0:5432`) + bugs reais de integração em `ClamAvScanner.cs:70` (retorna `Error` em vez de `Unavailable` para falha transitória de socket e engole `ct` de shutdown), `ResumeScanService.cs:21` (`_retryAfter` sem limpeza) e `RecruiterApplicationsController.cs:192` (`!IsProduction()` em vez de allowlist `Development`/`Testing`).
  - **B6** — CI atual (`.github/workflows/ci.yml:1-15`) sem `permissions:` mínimas, sem pinning por SHA, sem secret scan, sem dependency scan, sem gate de migration pendente nem ClamAV real; e desenho de backup/restore sem protocolo de consistência DB ↔ disco (`pg_dump` vs `Storage:Root` sob purgas concorrentes) e sem manifesto não-secreto de `KeyId`s segregado do cofre de chaves.
- **IMPORTANT:** **6**
  - **I1** — Conflito de contrato em `AuthController.Register` (`409` atual × "respostas não enumeram contas" da spec) e risco de **account pre-hijacking** em contas com `EmailConfirmed == false`.
  - **I2** — Especificação vinculante do token de confirmação de e-mail (entropia 256 bits, `EmailConfirmationTokens` com `TokenHash char(64) UNIQUE`, TTL 24h, `POST` body-only, uso único sob lock `AspNetUsers FOR UPDATE`, reenvio uniforme + cooldown, domínio canônico `Email:PublicBaseUrl`, expurgo em exclusão/retenção).
  - **I3** — Gaps concretos de startup/headers em `Program.cs`: fallback silencioso de `DefaultConnection` (`Program.cs:31-32`), defaults de `Jwt:Issuer`/`Audience` (`:29-30`), rejeição de `Jwt:SigningKey` fraca, `CSP` global para API JSON (`default-src 'none'; frame-ancestors 'none'`), `HSTS` somente sob HTTPS, e `ProblemDetails` uniforme para `404`/`405` fora de controllers (`M1 O1`).
  - **I4** — Busca pública (`PublicJobQueries.cs:29-67`): escolha entre `pg_trgm` (preserva semântica `ILIKE` M3) vs `tsvector` (quebra busca por substring), pré-requisito de extensão `trusted` no Postgres gerenciado e custo de `COUNT(*)` em termos curtos/genéricos.
  - **I5** — Reconciliação de achados reais confirmados abertos em `src/` (`HEAD = 3c0f23e`): `MeetingUrlRules` aceitando barra invertida `\` (**M7 O6**, risco de phishing/parser confusion), N+1 confirmado em `CandidateInterviewQueries.cs:61-86` e `InterviewsController.cs:54-55` (**M7 O1**), `ExpireDueAsync` cross-tenant em `GET` (**M6 O1**), reaper de poison-pill sem `SKIP LOCKED`/`LIMIT` em `Dispatch.cs:109-112` (**M7 O7**), e `M8 O1/O2/R1/R2/R3`.
  - **I6** — Precedência `401/404 → 413/400` ao adicionar `[RequestSizeLimit]` e validação de query params desconhecidos nas rotas de entrevistas/convites.
- **OPTIONAL:** **4** — **O1** tabela formal de riscos aceitos (dono/limite/gatilho/revisão) em `docs/SECURITY.md`; **O2** hardening adicional de `docker-compose.yml` (`127.0.0.1:5432`, `read_only`/`tmpfs`/digests); **O3** alinhamento documental da `AuditAllowlist` e expurgo de `EmailConfirmationTokens`; **O4** proibição de `Skip` silencioso em testes Linux (symlinks/`0600`) no CI.

Os `BLOCKER` exigem definição explícita antes de iniciar a implementação das ondas.

---

## BLOCKER

### B1 — `ForwardedHeaders`, `KnownProxies`/`KnownNetworks` e ordem de middleware em `Program.cs`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:240-296`: não existe `UseForwardedHeaders(...)` no pipeline. O pipeline atual é `UseExceptionHandler` (`:241`) → middleware de headers (`:242-265`) → `UseRouting` (`:266`) → `UseCors` (`:267`) → `UseAuthentication` (`:268`) → `UseRateLimiter` (`:269`) → tenant middleware (`:270-290`) → `UseAuthorization` (`:291`) → `MapControllers` (`:292`).
- `Program.cs:301-320`, `AnalyticsRateLimiting.cs:24,32`, `AuthController.cs:82`, `OrganizationsController.cs:137`: todas as decisões de rate limit por IP e auditoria/sessão (`AuditEvent.Ip`, `RefreshToken.CreatedByIp`) usam `HttpContext.Connection.RemoteIpAddress`.
- `M9_SPEC.md:25`: exige `ForwardedHeaders` antes de autenticação, rate limiting, redirecionamento e criação de URLs, confiando apenas em `KnownProxies`/`KnownNetworks` explícitos e falhando no startup fora de `Development`/`Testing` se a topologia exigir proxy confiável sem lista configurada.

**Impacto:**
1. **Default implícito perigoso de loopback no ASP.NET Core:** em .NET, `new ForwardedHeadersOptions()` pré-popula `KnownProxies` com `127.0.0.1` e `::1`. Se o código não chamar `options.KnownProxies.Clear(); options.KnownIPNetworks.Clear();` antes de aplicar a configuração — ou se ativar o middleware sem modo explícito — qualquer conexão local/sidecar consegue forjar `X-Forwarded-For` (contornando rate limits por IP e envenenando `AuditEvent.Ip`) e `X-Forwarded-Proto`.
2. **Envenenamento de `Host` / bypass de `AllowedHosts`:** habilitar `ForwardedHeaders.XForwardedHost` interage perigosamente com `HostFilteringMiddleware` (que executa antes de `Program.cs` via `IStartupFilter`). Como a API nunca deve gerar links usando `Request.Host` (Onda 2 usa domínio canônico configurado), aceitar `X-Forwarded-Host` amplia a superfície sem benefício.
3. **Topologia ambígua impede fail-closed:** `M9_SPEC.md:25` diz *"se a topologia exigir proxy confiável"*, mas não define a chave de configuração. Sem um enum explícito (`Proxy:Mode = Direct | ReverseProxy`), o startup não consegue distinguir um deployment direto legítimo de um deployment atrás de proxy cuja lista `KnownProxies`/`KnownNetworks` foi esquecida.
4. **HSTS e `ForwardLimit` mal ordenados:** sem `UseForwardedHeaders` como **primeiro** middleware (antes inclusive do middleware de headers/HSTS e `UseExceptionHandler`), `Request.IsHttps` e `RemoteIpAddress` ficam errados para HSTS, logs de erro e `429`. Sem `ForwardLimit` explícito (default `1`, configurável apenas para o número exato de hops confiáveis), cadeias de proxies/cabeçalhos com múltiplos valores falham ou aceitam IPs forjados.

**Correção concreta:**
- Introduzir `Proxy:Mode` (`Direct` ou `ReverseProxy`), obrigatório fora de `Development`/`Testing` (em `Development`/`Testing`, default `Direct`).
  - Em `Direct`: **não** registrar `UseForwardedHeaders` (ou registrar com listas limpas e `ForwardedHeaders.None`); qualquer `X-Forwarded-For`/`Proto`/`Host` é ignorado.
  - Em `ReverseProxy`: exigir `Proxy:KnownProxies` e/ou `Proxy:KnownNetworks` não vazios, válidos (IP/CIDR explícitos, **rejeitando** `0.0.0.0/0`, `::/0` e curingas), `ForwardLimit` inteiro entre `1` e `5` (default `1`), `options.KnownProxies.Clear(); options.KnownIPNetworks.Clear();`, e habilitar **apenas** `ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto` (**nunca** `XForwardedHost`, salvo justificativa explícita com `AllowedHosts` revalidado).
- Posicionar `app.UseForwardedHeaders()` como **primeiro middleware** de `Program.cs` (antes de `UseExceptionHandler`, headers/HSTS, `UseRouting`, `UseCors`, `UseAuthentication`, `UseRateLimiter`).
- Aplicar `Strict-Transport-Security: max-age=31536000; includeSubDomains` somente quando `!env.IsDevelopment() && !testing && context.Request.IsHttps` (e se `SecurityHeaders:HstsEnabled` não for desabilitado porque o edge já injeta HSTS).

**Teste de regressão:** conexão direta (IP não listado) enviando `X-Forwarded-For: 1.2.3.4`, `X-Forwarded-Proto: https`, `X-Forwarded-Host: evil.test` não altera `RemoteIpAddress`, `Scheme`, `Host` nem bypassa rate limit; proxy em `KnownProxies`/`KnownNetworks` aplica o IP real ao rate limiter; `Proxy:Mode=ReverseProxy` sem lista ou com `0.0.0.0/0` falha no startup em `Staging`/`Production`; ausência de `Proxy:Mode` em `Production` falha fechado.

---

### B2 — Onda 2 (E-mail, confirmação de endereço e convites): lacunas de modelo, conflito com M1–M8 e arquivos omitidos do escopo

**Evidência:**
- `M9_SPEC.md:45`: lista como arquivos exclusivos da Onda 2 `INotificationSender.cs`, `EmailNotificationSender.cs`, `EmailProviderOptions.cs`, `EmailConfirmationService.cs`, `AuthController.cs`, `InvitationsController.cs`, `EmailRegistration.cs`.
- `src/TalentFlow.Application/Notifications/Delivery.cs:1-25`: `INotificationSender` e `IInvitationDelivery` vivem em `Delivery.cs` (não existe `INotificationSender.cs`), e `NotificationDelivery(Guid NotificationId, Guid RecipientUserId, string Type, string DedupeKey)` **não carrega o endereço de e-mail** do destinatário.
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:32-67`: `RegisterAsync` cria `ApplicationUser` com `EmailConfirmed == false`, e `LoginAsync:52-57` **não exige `user.EmailConfirmed`**.
- `src/TalentFlow.Infrastructure/Services/InvitationService.cs:98-100`: `InvitationAcceptService.AcceptAsync` trava `AspNetUsers FOR SHARE`, verifica `!user.IsActive` e `NormalizedEmail`, mas **não exige `user.EmailConfirmed`**.
- `src/TalentFlow.Infrastructure/Notifications/Dispatch.cs:61-82`: `InvitationRegistration.AddInvitations` lança exceção se `Invitations:Enabled=true` fora de `Development`/`Testing`, e registra `LoggingNotificationSender` inclusive em `Production` (`:78`).
- `tests/TalentFlow.IntegrationTests/Adversarial/AdversarialHarness.cs` e todas as suítes M1–M8 (~150+ testes): fazem `POST /api/auth/register` → `POST /api/auth/login` → `POST /api/invitations/accept` **sem** etapa de confirmação de e-mail.

**Impacto:**
1. **Token stateless do Identity viola a spec:** sem entidade/tabela própria (`EmailConfirmationTokens`), `UserManager.GenerateEmailConfirmationTokenAsync` é um token Data Protection **não-único** (pode ser replayed até expirar), **sem hash armazenado**, **sem revogação individual** e **sem limite de tentativas**.
2. **Proteção contornável / TOCTOU sem tocar `AuthService.cs` e `InvitationService.cs`:** checar `EmailConfirmed` apenas em `AuthController.cs` ou `InvitationsController.cs` (sem ser dentro de `AuthService.LoginAsync` e dentro de `InvitationAcceptService.AcceptAsync` sob `AspNetUsers FOR SHARE`) deixa brechas de corrida e acoplamento frágil.
3. **Quebra em massa da suíte M1–M8 ou teste falso:** bloquear `LoginAsync` e `AcceptAsync` quando `EmailConfirmed == false` em `Testing` sem estratégia coordenada quebra ~150 testes existentes; inversamente, desabilitar `EmailConfirmed` incondicionalmente em `Testing` impede testar o bloqueio real.
4. **Risco de envio de e-mail para conta inativa/não confirmada ou vazamento de destinatário:** `EmailNotificationSender` precisará resolver o e-mail a partir de `RecipientUserId`; sem checar `IsActive && EmailConfirmed` na hora do envio, o outbox enviará e-mail a endereços não verificados (vetor de spam/abuso) ou contas em exclusão. E `Dispatch.cs:78` em `Production` continuaria enviando silenciosamente para `LoggingNotificationSender` (violando `M9_SPEC.md:50`).

**Correção concreta:**
- **Criar entidade e tabela `EmailConfirmationToken`** (via migration coordenada com Onda 3 — ver B3): `Id`, `UserId` (FK `AspNetUsers`, `Cascade` ou deletado explicitamente no `DeletionExecutor`), `NormalizedEmail`, `TokenHash` (`char(64)`, SHA-256 hex, `UNIQUE`), `CreatedAt`, `ExpiresAt`, `UsedAt?`, `RevokedAt?`. Incluir limpeza na exclusão do titular (`DeletionMaintenanceQueries`) e no expurgo periódico (`AncillaryRetentionService`).
- **Impor `user.EmailConfirmed` nos serviços de domínio sob lock:**
  - `AuthService.LoginAsync`: rejeitar `!user.EmailConfirmed` com o **mesmo `401`** (e mesmo custo de verificação de senha — checar **depois** de `CheckPasswordSignInAsync` para evitar oráculo de existência/timing!).
  - `InvitationAcceptService.AcceptAsync`: alterar linha 100 (sob `AspNetUsers FOR SHARE`) para `if (user is null || !user.IsActive || !user.EmailConfirmed || user.NormalizedEmail != invitation.NormalizedEmail) return false;`.
- **Estratégia limpa para testes M1–M8 vs M9:** introduzir opção explícita `Email:RequireConfirmation` (default **`true` fora de `Testing`**, obrigatória `true` — startup falha fechado se `false` em `Staging`/`Production`!; em `Testing`, default `false` para preservar a suíte M1–M8 intacta **ou** confirmar no `AdversarialHarness`, enquanto os testes `EmailVerificationTests` e adversariais M9 configuram explicitamente `Email:RequireConfirmation=true`!). Melhor ainda: atualizar o `AdversarialHarness` para confirmar via `InMemoryEmailDelivery` se viável, ou usar `Email:RequireConfirmation=true` como obrigatório fora de `Testing` com teste de startup provando que `false` é rejeitado em `Staging`/`Production`.
- **Adaptador real + fail-closed em `Dispatch.cs`/`EmailRegistration.cs`:** `EmailProviderOptions` obrigatório em `Staging`/`Production` (provedor real, credencial não-vazia, remetente válido, `Email:PublicBaseUrl` HTTPS canônico); `InMemory` fake apenas em `Testing` e sink explícito apenas em `Development` — **remover** o registro de `LoggingNotificationSender` em `Production` (`Dispatch.cs:78`)! Em `EmailNotificationSender`, consultar `(Email, IsActive, EmailConfirmed)` por `RecipientUserId` sem logar nem persistir o endereço; se `!IsActive || !EmailConfirmed`, descartar silenciosamente sem erro permanente nem vazamento. Integrar também `IInvitationDelivery` ao mesmo adaptador real de e-mail para desbloquear `Invitations:Enabled=true` somente quando o provedor real estiver configurado e validado.

**Teste de regressão:** `Staging`/`Production` sem provedor/credencial/`PublicBaseUrl` ou com `Email:RequireConfirmation=false` falha no startup; login e `POST /api/invitations/accept` com `EmailConfirmed=false` falham com `401`/`404` uniformes; confirmação de e-mail consome token uma única vez (concorrência: 1 sucesso, 1 falha); destinatário e token bruto nunca aparecem em DB, logs, auditoria ou resposta HTTP; `EmailNotificationSender` nunca envia para usuário inativo ou não confirmado.

---

### B3 — Sobreposição de propriedade de arquivos entre Ondas 1–4 e conflito de migrations EF Core

**Evidência:**
- `M9_SPEC.md:13`: *"As ondas têm propriedade de arquivos disjunta. Cruzamentos de propriedade devem ser coordenados antes da implementação."*
- Confronto entre as listas de "Arquivos exclusivos" (`M9_SPEC.md:21, 45, 67, 93`) e a árvore real em `src/`:

| Arquivo real | Onda declarada na spec | Ondas que realmente precisam tocá-lo | Conflito |
|---|---|---|---|
| `src/TalentFlow.Api/Program.cs` | Onda 1 (`:21`) | Ondas 1, 2 (DI e-mail + rate limits `auth-email-*`), 3 (`DistributedRateLimiter`, `/health/ready` throttling) | Sobreposição direta |
| `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs` + `Migrations/*` + `ApplicationDbContextModelSnapshot.cs` | Onda 3 (`:67`) | Onda 2 (`EmailConfirmationTokens` + migration) **e** Onda 3 (índices `pg_trgm`, eventual tabela/lock) | **Corrupção de `ModelSnapshot` se paralelo** |
| `src/TalentFlow.Infrastructure/Services/InvitationService.cs` | Onda 3 (`:67`) | Onda 2 (`!user.EmailConfirmed` em `AcceptAsync:100`) **e** Onda 3 | Sobreposição direta |
| `src/TalentFlow.Infrastructure/Services/AuthService.cs` | **Nenhuma** | Onda 2 (`LoginAsync` exigindo `EmailConfirmed`, `RegisterAsync` emitindo token) | Arquivo órfão |
| `src/TalentFlow.Infrastructure/Notifications/Dispatch.cs` | **Nenhuma** | Onda 2 (`AddInvitations`/sender real) **e** Onda 3 (`M7 O7` `SKIP LOCKED` no reaper `:109-112`) | Arquivo órfão + sobreposição |
| `src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs` | **Nenhuma** | Onda 2 (apagar `EmailConfirmationTokens` do titular) **e** Onda 3 (`M8 R3` transação em `DisableParticipantSlotsAsync`) | Arquivo órfão + sobreposição |
| `src/TalentFlow.Infrastructure/Persistence/RetentionMaintenanceQueries.cs` | Onda 3 (`:67`) | Onda 2 (expurgo de `EmailConfirmationTokens` expirados) **e** Onda 3 (`M8 O1/O2`) | Sobreposição direta |
| `src/TalentFlow.Application/Notifications/Delivery.cs` | Citado como `INotificationSender.cs` (`:45`) | Onda 2 | Nome inexistente na árvore |
| `.github/workflows/ci.yml` | Citado como "novo" (`:93`) | Onda 4 | Já existe (`15` linhas) |
| `docs/SECURITY.md` | Onda 1 (`:21`) | Ondas 1, 2, 3, 4 | Sobreposição direta |

**Impacto:**
Implementar as 4 ondas em paralelo sem resolver essa matriz gera conflitos destrutivos em `ApplicationDbContextModelSnapshot.cs` (migrations fora de ordem/inconsistentes), merge conflicts em `Program.cs`/`Dispatch.cs`/`InvitationService.cs`/`docs/SECURITY.md`, e risco de a Onda 2 contornar `AuthService`/`InvitationService` com checagens superficiais nos controllers.

**Correção concreta:**
- **Definir ordem e fronteira estrita antes da codificação:**
  1. **Onda 1** (ou fase de integração final de `Program.cs` + `docs/SECURITY.md`): dona exclusiva de `Program.cs`, `StartupConfiguration.cs`, `appsettings*.json`. Ondas 2 e 3 expõem apenas métodos de extensão em arquivos próprios (`EmailRegistration.cs`, `DistributedRateLimitRegistration.cs`) consumidos em `Program.cs` pelo integrador da Onda 1.
  2. **Migrations estritamente sequenciais (nunca paralelas):** Onda 2 gera primeiro a migration `AddEmailConfirmationTokensM9` (e possui `AuthService.cs`, `Delivery.cs`, `Dispatch.cs`, `EmailConfirmationService.cs`, checagem `EmailConfirmed` em `InvitationService.cs`, e limpeza de `EmailConfirmationTokens` em `DeletionMaintenanceQueries.cs`). Só após merge da Onda 2 a Onda 3 gera sua migration de índices (`pg_trgm` / tuning) sobre o snapshot atualizado.
  3. **Onda 4** é genuinamente disjunta (`.github/workflows/ci.yml`, `docker-compose.yml`, `.env.example`, `docs/OPERATIONS_M9.md`, `scripts/backup/*`, testes de ClamAV/backup), exceto se precisar ajustar `ClamAvScanner.cs`/`ResumeScanService.cs`/`RecruiterApplicationsController.cs` (alocar explicitamente esses 3 arquivos à Onda 4 — nenhum deles é tocado pelas Ondas 1–3!).

---

### B4 — Rate limiter distribuído: backend indefinido, política fail-closed ausente, preservação de metadata/34 políticas e bloqueio real de single-instance

**Evidência:**
- `src/TalentFlow.Api/Program.cs:159-230`, `AnalyticsRateLimiting.cs:21-36`, `AdminRateLimiting.cs:17-20`: 34 políticas (`auth-*`, `candidate-*`, `job-*`, `favorites-*`, `application-*`, `pipeline-*`, `assessment-*`, `interviews-*`, `invitations-*`, `notifications-*`, `analytics-*`, `members-read`, `audit-read`, `membership-write`, `organization-create`) usando `AddPolicy` + `AddUserOrIpPolicy` + `options.GlobalLimiter = PartitionedRateLimiter.CreateChained(...)`, todas selecionadas por `httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName`.
- `src/TalentFlow.Api/TalentFlow.Api.csproj` e `TalentFlow.Infrastructure.csproj`: **não** há nenhum pacote de backend distribuído (ex.: `StackExchange.Redis`). `docker-compose.yml`: apenas `db` e `clamav`.
- `Program.cs:293-294`: `/health/live` e `/health/ready` são `AllowAnonymous` **sem** rate limiting; `/health/ready` consulta o PostgreSQL a cada requisição (`AddDbContextCheck<ApplicationDbContext>`).
- `M9_SPEC.md:71-72, 81`: deixa em aberto *"fail-closed ou degradado estritamente limitado"* e exige que a alternativa `single-instance` *"bloqueie segunda réplica ou exponha estado incompatível e impede tráfego"*.

**Impacto:**
1. **Fail-open silencioso sob queda do Redis/backend:** se a implementação capturar erro de conexão do backend e retornar `RateLimitLease.IsAcquired = true`, um atacante que derrube ou sature o Redis remove 100% da proteção contra brute-force de login, confirmação de e-mail, aceite de convites e uploads.
2. **Thread exhaustion por falta de timeout/circuit breaker:** sem timeout rígido (≤ 200–300ms) e circuit breaker curto no cliente Redis, indisponibilidade do backend trava requisições simultâneas até exaurir o thread pool do Kestrel.
3. **Regressão de bypass por path:** se o `DistributedRateLimiter` usar `Request.Path` em vez de `EnableRateLimitingAttribute` metadata (ou omitir o teto agregado por IP das políticas `AddUserOrIpPolicy`), reabre bypasses por normalização de URL (`%2F`, `;x=1`, caixa) e ataques distribuídos de múltiplas contas no mesmo IP.
4. **Single-instance "só no papel":** sem bloqueio técnico em runtime, um `replicas: 2` acidental no orquestrador multiplica silenciosamente todas as quotas em memória (e quebra `LocalFileStorage`!).
5. **DoS em `/health/ready` (M1 R2):** requisições anônimas ilimitadas em `/health/ready` drenam o pool de conexões do PostgreSQL.

**Correção concreta:**
- **Configuração explícita e fail-closed (`RateLimiting:Mode = Distributed | SingleInstance`):**
  - Fora de `Development`/`Testing`, `RateLimiting:Mode` é obrigatório (falha no startup se ausente/inválido).
  - **Modo `Distributed`:** exigir `RateLimiting:Redis:ConnectionString` válido (com timeout de operação ≤ 250ms, sem credenciais em logs) e implementar `PartitionedRateLimiter<HttpContext>` customizado (via script Lua atômico fixed/sliding window `INCR` + `PEXPIRE`) plugged diretamente no `AddRateLimiter` + `GlobalLimiter`, preservando **100% da seleção por `EnableRateLimitingAttribute` metadata** e o duplo balde (`user` + `IP` já resolvido pela Onda 1).
    - **Política de indisponibilidade do backend (vinculante):**
      - Rotas sensíveis/anônimas de segurança (`auth-login`, `auth-register`, `auth-refresh`, `auth-email-confirm`, `auth-email-resend`, `invitations-accept`, `candidate-export`, `candidate-deletion`, `candidate-upload`): **fail-closed obrigatório** (`503 Service Unavailable` em Problem Details com `Retry-After: 5`, nunca `IsAcquired = true`).
      - Demais rotas autenticadas de leitura/escrita: fail-closed (`503`) **ou** fallback local de emergência estritamente reduzido (ex.: ≤ 10% da quota ou 5 req/min por instância, ativado somente com circuit breaker aberto e alerta `LogWarning` sem PII/connection string).
  - **Modo `SingleInstance`:** implementar um **lock exclusivo de instância no PostgreSQL** (ex.: conexão dedicada mantendo `pg_try_advisory_lock(SingleInstanceLockKey)` ou lease renovado em tabela de runtime): se uma 2ª réplica iniciar enquanto a 1ª detém o lock, a 2ª **falha imediatamente no startup** (ou entra em `Unhealthy` em `/health/ready` recusando tráfego com `503`), comprovado em teste Testcontainers com 2 hosts!
- **Proteger `/health/ready`:** adicionar `[EnableRateLimiting("health-ready")]` (ex.: 60/min por IP, ou permitir bypass apenas de rede interna configurada) e garantir `HealthCheckOptions.ResponseWriter` devolvendo apenas JSON mínimo (`{ "status": "Healthy" | "Unhealthy" }`, zero exceção/nome de banco/connection string).

**Teste de regressão:** Testcontainers com 2 instâncias + Redis compartilham exatamente a quota (usuário e IP) e respeitam variações de path (`%2F`, caixa, `;x=1`); derrubando o Redis, `auth-login`/`invitations-accept` retornam `503` (fail-closed, nunca permitem brute-force); em modo `SingleInstance`, uma 2ª instância conectada ao mesmo PostgreSQL falha no startup ou fica `Unhealthy`/`503`; `/health/ready` aplica throttling e não vaza detalhes internos.

---

### B5 — Isolamento do ClamAV em `docker-compose.yml` e falhas de robustez em `ClamAvScanner` / `ResumeScanService` / `RecruiterApplicationsController`

**Evidência:**
- `docker-compose.yml:17-27`:
  - `image: clamav/clamav:stable` (tag mutável sem digest).
  - Sem `cap_drop: ["ALL"]`, `security_opt: ["no-new-privileges:true"]`, `mem_limit`, `pids_limit`, `cpus`, nem isolamento de rede.
  - `docker-compose.yml:8`: `db` expõe `ports: ["5432:5432"]` em todas as interfaces (`0.0.0.0`).
- `src/TalentFlow.Infrastructure/Scanning/ClamAvScanner.cs:70-73`:
  ```csharp
  catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
  {
      return ScanOutcome.Error;   // never surface details
  }
  ```
  - `ResumeScanService.cs:78` suporta `ScanOutcome.Unavailable` (mantém `Pending` sem queimar `MaxScanAttempts = 3`), mas `ClamAvScanner` **nunca** retorna `Unavailable` — um reinício de 1 minuto do `clamd` queima as 3 tentativas em ~35s e marca currículos legítimos permanentemente como `ScanStatus.Error`!
  - Se o `ct` externo (shutdown do host) cancelar, `ClamAvScanner:70` captura `OperationCanceledException` e registra uma falha de scan espúria em vez de relançar (`when (!ct.IsCancellationRequested)`).
- `src/TalentFlow.Infrastructure/Scanning/ResumeScanService.cs:21, 83-84` (M4 N1): `_retryAfter` nunca remove entradas expiradas quando um currículo chega a `Clean`/`Infected`/`Error` (só remove quando `target is null`, que só ocorre se o ID ainda entrar na janela `due`!), crescendo indefinidamente.
- `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:192` (M4 N2):
  `private bool AllowSkipped => !environment.IsProduction() && scanner.Mode == ScannerMode.Skipped;` — permite `Skipped` em `Staging` ou ambiente customizado se algum mock/configuração escapar, divergindo da allowlist estrita `Development`/`Testing` de `ScannerRegistration.cs:19`.

**Impacto:**
1. Um arquivo malicioso que explore vulnerabilidade de parser do `clamd` dentro de um container privilegiado/sem limites pode causar OOM no host, fork-bomb ou pivot de rede se o container não tiver isolamento mínimo.
2. Qualquer atualização de assinaturas/restart do `clamd` em produção condena uploads em voo a `ScanStatus.Error` permanente em 35 segundos (DoS funcional no pipeline de recrutamento) por `ClamAvScanner` confundir indisponibilidade de conexão (`Unavailable`) com resposta inválida (`Error`).
3. Em `Staging`, `AllowSkipped` usa blacklist (`!IsProduction()`) em vez de allowlist (`IsDevelopment() || IsEnvironment("Testing")`).

**Correção concreta:**
- **Hardening de `docker-compose.yml`:**
  - Fixar versão/digest do `clamav/clamav` (ex.: versão específica + digest documentado), manter bind estrito `127.0.0.1:3310:3310`, adicionar `security_opt: ["no-new-privileges:true"]`, `cap_drop: ["ALL"]` (mantendo apenas o mínimo exigido pela imagem, se necessário `CHOWN`/`SETUID`/`SETGID`, testado com `docker compose --profile scan up`), limites (`mem_limit: 2g`, `pids_limit: 128`), e **nunca** montar `Storage:Root` ou volumes da aplicação no container `clamav` (o envio é estritamente via `zINSTREAM` TCP). Restringir `db` a `127.0.0.1:5432:5432`.
  - Documentar em `docs/OPERATIONS_M9.md` que em produção `clamd` deve rodar em rede interna sem egress (recebendo definições via espelho/sidecar `freshclam` ou volume read-only de assinaturas) e sem acesso ao banco ou disco da API.
- **Correções cirúrgicas no código do scanner (alocar à Onda 4):**
  - Em `ClamAvScanner.cs:70`: relançar `OperationCanceledException` quando `ct.IsCancellationRequested`; diferenciar falha de conexão (`SocketException` na conexão / timeout interno → `ScanOutcome.Unavailable` ou política configurável com teto de tempo) de resposta malformada/truncada/tamanho inválido (`ScanOutcome.Error`). Manter fail-closed: `Pending`, `Unavailable` e `Error` **jamais** são baixáveis por recrutadores!
  - Em `ResumeScanService.cs`: purgar entradas vencidas de `_retryAfter` a cada iteração e remover a chave ao concluir `Clean`/`Infected`/`Error`.
  - Em `RecruiterApplicationsController.cs:192`: alterar para `(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && scanner.Mode == ScannerMode.Skipped`.

**Teste de regressão:** `ClamAvComposeTests` contra `clamd` real (via `docker compose --profile scan` ou Testcontainers `clamav/clamav`) cobrindo PDF limpo (`Clean`), string EICAR (`Infected` → quarentena/404/409 no download), timeout, daemon indisponível (permanece `Pending` e não permite download), resposta truncada/inválida (`Error` → bloqueado), e verificação de hash/tamanho; teste confirmando que `Staging` nunca habilita `AllowSkipped`.

---

### B6 — CI atual sem gates de segurança/pinning e protocolo de consistência + segregação de chaves no backup/restore

**Evidência:**
- `.github/workflows/ci.yml:1-15`:
  - Sem bloco `permissions:` explícito (princípio do menor privilégio ausente).
  - `actions/checkout@v4` e `actions/setup-dotnet@v4` sem pinning por commit SHA (risco de supply chain).
  - Nenhum scanner de segredos (`gitleaks`), nenhum scanner de vulnerabilidades de dependências (`dotnet list package --vulnerable --include-transitive`), nenhum gate de migration pendente, e nenhum job com ClamAV real (`--profile scan`).
- `M9_SPEC.md:100-101`: exige backup consistente de PostgreSQL + objetos AES-GCM + chaves necessárias em localização separada, sem especificar como evitar inconsistência temporal entre o dump do banco e a cópia do filesystem (`Storage:Root`) durante uploads/purgas.

**Impacto:**
1. Um PR contendo `Jwt:SigningKey`, `Storage:Encryption:Key`, credencial SMTP ou pacote NuGet com CVE `High`/`Critical` passa verde no CI atual.
2. Sem protocolo de ordenação entre `pg_dump` e cópia de `Storage:Root`, um backup tirado em quente pode conter linhas `ResumeFiles` cujos arquivos já foram purgados do disco (ou arquivos faltantes de uploads entre os dois timestamps), causando falhas silenciosas de integridade (`404`/`409`) apenas descobertas durante um desastre real!
3. Salvar `.env` ou chaves AES junto do tarball de backup anula completamente a criptografia em repouso do M8.

**Correção concreta:**
- **Workflow `.github/workflows/ci.yml` endurecido:**
  - `permissions: { contents: read }` no topo do workflow; todas as actions externas pinadas por **SHA completo de 40 caracteres** (com comentário da tag legível).
  - Jobs obrigatórios em PR e `main`:
    1. `build-and-test`: `dotnet restore --locked-mode` (ou restore padrão), `dotnet build -c Release`, `dotnet test` (Architecture + Unit + Integration via Testcontainers no `ubuntu-latest`, garantindo que testes de symlink Linux executem — ver O4), verificação de model snapshot/migrations pendentes.
    2. `clamav-integration`: sobe ClamAV real (service container ou `docker compose --profile scan`) e roda os testes reais de EICAR/clean/timeout/fail-closed.
    3. `secret-scan`: `gitleaks` (com `fetch-depth: 0` no histórico do PR/branch, configurando `--redact` para **nunca** imprimir segredos nos logs do CI).
    4. `dependency-scan`: `dotnet list TalentFlow.slnx package --vulnerable --include-transitive` falhando o job em qualquer vulnerabilidade `High` ou `Critical` (ou `Moderate+` conforme política registrada, com arquivo de exceções datadas e justificadas se alguma transitiva não tiver patch).
- **Protocolo de consistência de backup (`scripts/backup/backup.sh`, `restore-check.sh` e `docs/OPERATIONS_M9.md`):**
  - **Ordem obrigatória (ou snapshot atômico LVM/ZFS/EBS):**
    1. Executar `pg_dump --format=custom` (snapshot MVCC consistente no instante `T0`) — mantendo o `RetentionPurger`/`DeletionExecutor` pausado durante a janela do backup **ou** garantindo que arquivos `PurgePending` tenham carência/soft-backup maior que a duração do backup (nunca copiar o disco antes do `pg_dump`!).
    2. Copiar `Storage:Root` (excluindo `.tmp-*`) após `T0`: todo `ResumeFile` presente no dump de `T0` existirá no backup do disco; arquivos de uploads ocorridos entre `T0` e `T1` ficam como órfãos inofensivos no tarball.
    3. Gerar `manifest.json` **sem segredos** contendo: `createdAtUtc`, `efMigrationId`, `pgDumpSha256`, `storageArchiveSha256`, contagem de `ResumeFiles` ativos e lista de `requiredKeyIds` (extraídos dos cabeçalhos `TFEN` dos arquivos, **jamais** os valores das chaves!).
    4. Criptografar o pacote de backup em trânsito/repouso com chave de backup distinta e armazenar em destino separado do cofre onde vivem `Storage:Encryption:Key`, `PreviousKeys` e `Jwt:SigningKey`.
  - **Validação no `restore-check.sh` (ambiente isolado):** restaurar dump em PostgreSQL limpo, restaurar `Storage:Root` em diretório temporário, injetar as chaves `KeyId`+`PreviousKeys` a partir do cofre isolado, validar `dotnet ef database update` (0 pendentes), descriptografar e conferir `SizeBytes` + `SHA-256` de 100% dos `ResumeFiles` restaurados contra o banco, executar smoke test de login/download/scan, registrar `RPO`/`RTO` medidos e apagar o ambiente temporário sem gravar PII ou chaves no relatório.

---

## IMPORTANT

### I1 — Conflito de contrato na enumeração de registro (`409` atual × `M9_SPEC.md:51`) e risco de account pre-hijacking

**Evidência:**
- `src/TalentFlow.Api/Controllers/AuthController.cs:26-27`: retorna `409 Conflict` (`"Email already registered."`) em e-mail duplicado; `docs/SECURITY.md:22` documenta isso como trade-off aceito e rate-limited.
- `M9_SPEC.md:51`: *"Não autenticar nem criar membership antes da confirmação; respostas não enumeram contas."*

**Lacunas e impacto:**
1. Alterar `POST /api/auth/register` para `202 Accepted` uniforme sem atualizar explicitamente `API_CONTRACTS.md`, `SECURITY.md` e `AuthFlowTests`/`AuthenticationAdversarialTests` quebra a suíte M1; por outro lado, manter `409` contradiz a frase literal de `M9_SPEC.md:51`.
2. **Account pre-hijacking:** com confirmação obrigatória de e-mail, um atacante pode registrar `vitima@empresa.com` com senha do atacante e deixar a conta com `EmailConfirmed = false`. Se a conta nunca expirar, a vítima real fica permanentemente impedida de criar conta com seu próprio e-mail; e se a vítima receber um convite e confirmar o e-mail de uma conta pré-criada pelo atacante, o atacante teria acesso à conta com a senha que cadastrou!

**Correção concreta:**
- Registrar decisão explícita no início da Onda 2:
  - Em `POST /api/auth/login`, `POST /api/auth/confirm-email`, `POST /api/auth/resend-confirmation` e `POST /api/invitations/accept`: **respostas estritamente uniformes** (zero enumeração; conta não confirmada no login retorna o mesmo `401` após executar a verificação de senha).
  - Em `POST /api/auth/register`: decidir entre (a) migrar para `202 Accepted` uniforme (atualizando testes M1 e enviando e-mail informativo silencioso se já existir conta) **ou** (b) manter `409` rate-limited explicitamente como risco aceito em `SECURITY.md` e aplicar não-enumeração estrita nos demais fluxos.
- **Anti-pre-hijacking:** contas com `EmailConfirmed == false` há > 7 dias (sem memberships, sem candidaturas e sem perfil) são removidas pelo `AncillaryRetentionService`; adicionalmente, o link de confirmação de registro **nunca** deve ser confundido com o link de convite (`IInvitationDelivery` vs confirmação de conta), deixando claro no e-mail que o link confirma uma conta recém-criada.

---

### I2 — Especificação vinculante do Token de Confirmação de E-mail

**Evidência:** `M9_SPEC.md:49, 51`; `OrganizationInvitation.cs` (padrão já adotado no M7).

**Lacunas e impacto:**
A spec lista atributos desejados mas não fixa entropia, TTL, transporte, lock ou expurgo — abrindo espaço para uso acidental do token stateless do ASP.NET Core Identity ou transporte em query string (`GET /confirm-email?token=...`) que vaza em logs de proxy/CDN/Referer.

**Correção concreta:**
- **Formato e entropia:** 32 bytes de `RandomNumberGenerator.GetBytes(32)` codificados em Base64Url (43 chars), validados por comprimento/alfabeto antes do hash.
- **Persistência:** tabela `EmailConfirmationTokens` com `TokenHash char(64) UNIQUE` (SHA-256 hex), `UserId`, `NormalizedEmail`, `CreatedAt`, `ExpiresAt` (`CreatedAt + 24h`), `UsedAt?`, `RevokedAt?`. Jamais armazenar token bruto no banco, `Notifications`, `AuditEvents` ou logs.
- **Transporte e consumo:** `POST /api/auth/confirm-email` recebendo `{ "token": "..." }` no corpo JSON (com `Cache-Control: no-store`, rate limit `auth-email-confirm`: ex. 10/min por IP). Na transação: localizar token por `TokenHash`, travar `AspNetUsers FOR UPDATE` → `EmailConfirmationTokens FOR UPDATE` (sem `Organizations`, zero ciclo), validar `UsedAt == null && RevokedAt == null && ExpiresAt > now && user.IsActive && user.NormalizedEmail == token.NormalizedEmail`, marcar `UsedAt = now`, revogar outros tokens ativos do mesmo usuário e setar `EmailConfirmed = true`. Falhas (inexistente, expirado, reutilizado, inativo) retornam resposta uniforme.
- **Reenvio:** `POST /api/auth/resend-confirmation` (rate limit `auth-email-resend`: 3/hora por IP + cooldown de 60s por conta), revoga tokens anteriores pendentes, gera novo token, retorna `202 Accepted` uniforme.
- **Domínio canônico:** `Email:PublicBaseUrl` obrigatório fora de Dev/Testing (URL HTTPS absoluta, sem path/query/fragment/wildcard/userinfo, validada no startup).
- **Retenção e exclusão:** `DeletionMaintenanceQueries` apaga todos `EmailConfirmationTokens` do titular; `AncillaryRetentionService` purga linhas vencidas/usadas/revogadas após 30 dias em lotes com `SKIP LOCKED`.

---

### I3 — Gaps reais de validação de startup, headers e `ProblemDetails` em `Program.cs`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:29-32`:
  ```csharp
  var issuer = builder.Configuration["Jwt:Issuer"] ?? "TalentFlow";
  var audience = builder.Configuration["Jwt:Audience"] ?? "TalentFlow.Api";
  var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
      ?? "Host=localhost;Database=talentflow;Username=talentflow";
  ```
- `src/TalentFlow.Api/Program.cs:23-27`: valida `Jwt:SigningKey` >= 32 bytes UTF-8, mas não rejeita valores fracos/placeholder (ex.: todos os caracteres iguais ou chave conhecida de dev/testes).
- `src/TalentFlow.Api/Program.cs:244-263`: envia `X-Content-Type-Options: nosniff` e `Referrer-Policy: no-referrer`, mas **não** envia `Content-Security-Policy` global em respostas da API nem `Strict-Transport-Security`.
- `src/TalentFlow.Api/Program.cs:241`: usa `app.UseExceptionHandler()` sem `app.UseStatusCodePages()` para padronizar `404`/`405` de rotas desconhecidas em `application/problem+json` (M1 O1).

**Impacto:**
Em `Staging`/`Production`, esquecer `ConnectionStrings__DefaultConnection` faz a API iniciar apontando para `localhost` em vez de falhar fechado; `Jwt:Issuer`/`Audience` ficam com defaults genéricos; e respostas de erro fora de controllers não seguem `ProblemDetails` nem carregam `CSP` defensiva.

**Correção concreta:**
- Centralizar validações em `StartupConfiguration.cs` (chamado antes de `builder.Build()`):
  - Fora de `Development`/`Testing`: exigir `ConnectionStrings:DefaultConnection` não-vazio, `Jwt:SigningKey` (≥ 32 bytes UTF-8, ≥ 10 caracteres distintos, rejeitando placeholders como `"change-me"` / `"development"` / chave de teste conhecida), `Jwt:Issuer` e `Jwt:Audience` configurados explicitamente, `AllowedHosts` sem `*`, `Storage:Root` explícito fora de `wwwroot`, `Storage:Encryption:KeyId`/`Key`/`PreviousKeys` válidos, `Scanner:Mode=ClamAv` + `Host`/`Port`, `Proxy:Mode` (`Direct` ou `ReverseProxy` com lista explícita), `Email:*` quando e-mail/convites estiverem ativos, e `RateLimiting:Mode` (`Distributed` + Redis ou `SingleInstance`).
- Adicionar `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` em respostas da API (preservando `default-src 'none'; sandbox` nos downloads de currículo, que sobrescrevem o header), `Strict-Transport-Security` apenas sob HTTPS fora de Dev/Testing, e `app.UseStatusCodePages()` mantendo `no-store` em rotas autenticadas/privadas.

---

### I4 — Busca pública (`PublicJobQueries.cs`): escolha de índice textual (`pg_trgm` vs `tsvector`) e impacto de `COUNT(*)`

**Evidência:**
- `src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs:34-43, 56`:
  ```csharp
  var pattern = $"%{EscapeLike(c.Term!)}%";
  query = query.Where(x => EF.Functions.ILike(x.Job.Title, pattern, "\\") || EF.Functions.ILike(x.Job.Description, pattern, "\\"));
  ...
  var total = await query.CountAsync(ct);
  ```

**Lacunas e impacto:**
1. Trocar `ILIKE` por `tsvector` quebra buscas parciais/substring já contratadas e testadas no M3 (ex.: `"back"` encontrando `"Backend"`, ou termos técnicos como `"c#"`/`.net`).
2. `pg_trgm` preserva 100% da semântica `ILIKE`, porém exige `CREATE EXTENSION IF NOT EXISTS pg_trgm;` (extensão `trusted` no Postgres 13+, mas dependente de aprovação no Postgres gerenciado de produção) e só acelera termos com ≥ 3 caracteres.
3. `COUNT(*)` ainda exige varredura significativa quando `q` é ausente ou curto (`1–2` chars).

**Correção concreta:**
- Adotar `pg_trgm` (`CREATE EXTENSION IF NOT EXISTS pg_trgm;`) com índices `GIN` parciais apenas sobre vagas publicadas (`WHERE "Status" = 'Published'`) para `Title`, `Description` e `Location` — **somente após** medir `EXPLAIN (ANALYZE, BUFFERS)` em dados sintéticos representativos (ex.: 50k–100k vagas) registrando baseline antes/depois em `docs/OPERATIONS_M9.md` (ou relatório de benchmark).
- Validar `Migration.Up()` e `Migration.Down()` (no `Down()`, remover apenas os índices sem derrubar `pg_trgm` se puder ser compartilhada). Manter `CommandTimeout(5s)`, `MaxTermLength = 100` e `MaxDepth = 1000`.

---

### I5 — Reconciliação de achados reais abertos de M1–M8 confirmados em `src/` (`HEAD = 3c0f23e`)

Confrontando a tabela do inventário (`M9_SPEC.md:118-127`) com o código atual, os seguintes itens estão **confirmadamente abertos** e devem integrar o escopo vinculante das Ondas 3 e 4:

| Origem | Evidência real em `src/` (`3c0f23e`) | Risco / Impacto | Onda destino |
|---|---|---|---|
| **M7 O6** | `src/TalentFlow.Domain/Interviews/Interviews.cs:46-54`: `MeetingUrlRules.Validate` não rejeita `\` (`0x5C`) | URLs como `https://evil.com\@meet.example.com/room` passam em `System.Uri` e são normalizadas por browsers WHATWG para `evil.com` (phishing/parser confusion). | Onda 3 (`Interviews.cs`) |
| **M7 O1** | `CandidateInterviewQueries.cs:61-86` e `InterviewsController.cs:54-55` | N+1 real: 1 query extra por entrevista listada (até 51 queries por página). | Onda 3 |
| **M6 O1** | `CandidateAssessmentQueries.cs:76, 95-100` (`ExpireDueAsync`) | `GET` do candidato dispara `UPDATE` de expiração global cross-tenant (50 linhas de outras orgs). Deve restringir lazy expiry ao próprio candidato, deixando batch global só no `AssessmentExpiryService`. | Onda 3 |
| **M7 O7** | `src/TalentFlow.Infrastructure/Notifications/Dispatch.cs:109-112` | Reaper de poison-pills executa `UPDATE` ilimitado sem `LIMIT` nem `FOR UPDATE SKIP LOCKED` (contenção/lock burst multi-réplica). | Onda 2 ou 3 (coordenar dono de `Dispatch.cs`) |
| **M4 N1 / N2** | `ResumeScanService.cs:21`, `ClamAvScanner.cs:70`, `RecruiterApplicationsController.cs:192` | Leak de `_retryAfter`; `SocketException` queimando `MaxScanAttempts`; `!IsProduction()` em vez de allowlist Dev/Testing. | Onda 4 |
| **M8 O1 / O2** | `RetentionMaintenanceQueries.cs:69-104` | Auto-modificação de linhas em wCTE não-referenciada (`DeleteExpiredRefreshTokensAsync`, risco de deadlock `40P01` multi-réplica) + amplificação 1:1 de `retention.ip.cleared`. | Onda 3 (já listado) |
| **M8 R1 / R2 / R3** | `OrganizationsController.cs:98-123`, `AuditEventsController.cs:67-93`, `DeletionMaintenanceQueries.cs:132-151` | Edge cases residuais documentados na reverificação M8 (remoção de admin inativo, histórico de nota deletada, transação em `DisableParticipantSlotsAsync`). | Onda 3 (coordenar donos) |

*(Itens já comprovadamente fechados em `src/` e que **não** devem ser reabertos: M1 onboarding direto por e-mail — substituído por convite M7; M2 bidi/macro; M5 O1 conflito de interesse; M6 O2/O3/O4; M7 O3/O4/O5; M8 B1/I1–I4 e O3/O4/O5/O6a.)*

---

### I6 — Precedência de autorização (`401`/`404`) ao impor `[RequestSizeLimit]` e rejeição de query params

**Evidência:** `M9_SPEC.md:74`; `InterviewsController.cs:20, 33, 47`; `InvitationsController.cs:18, 29, 46`.

**Lacunas e impacto:**
1. Se a rejeição de query params desconhecidos for colocada em middleware global antes de `UseAuthorization`, um atacante não-membro descobre quais rotas aceitam quais parâmetros (`400` em vez de `404`/`401`), criando oráculo de rota/autorização.
2. `[RequestSizeLimit]` em ASP.NET Core executa após `UseAuthorization` (portanto `401` e `OrganizationRoute*` `404` já ocorrem antes de `413`!), mas é essencial escolher limites confortáveis (ex.: `32 KB` para criação/reagendamento de entrevistas e `4 KB` para criação/aceite de convites) e mapear `BadHttpRequestException` (413) para `application/problem+json` uniforme sem detalhes internos.

**Correção concreta:**
- Aplicar validação de query params desconhecidos **dentro da action** (após `ResolveAsync`/`OrganizationRoute*`, exatamente como `AnalyticsController.TryWindow` e `AuditEventsController.List`), garantindo que `401` e `404` de tenant/role sempre vençam `400`.
- Garantir teste explícito provando: não autenticado com query inválida/body gigante → `401`; Recruiter em rota Admin com query inválida/body gigante → `404`; membro autorizado com query desconhecida → `400` e com body acima do limite → `413` em `ProblemDetails`.

---

## OPTIONAL

- **O1 — Registro formal de riscos aceitos em `docs/SECURITY.md`:** criar uma tabela padronizada (`ID | Risco | Mitigação | Limite operacional | Responsável | Gatilho de reavaliação | Data de revisão`) consolidando `M8-ADV-002/003` (analytics janelas aninhadas e `overview − funnel`), `M2 R1/R2/N3` (DOCX aninhado/ZIP legado), `M3` (heurística PCD — decisão de produto), `LocalFileStorage` single-instance sem KMS/DEK por arquivo, e limiter single-instance caso Redis não seja provisionado.
- **O2 — Hardening complementar de `docker-compose.yml`:** além do ClamAV (B5), alterar `db` de `ports: ["5432:5432"]` para `ports: ["127.0.0.1:5432:5432"]` (evitando exposição acidental da porta do banco na LAN do desenvolvedor) e configurar `read_only: true` + `tmpfs` no `clamav` quando compatível com a imagem pinada.
- **O3 — Documentação explícita de `AuditAllowlist` e retenção de `EmailConfirmationTokens`:** registrar em `docs/API_CONTRACTS.md` se a exclusão de `job.*`, `interview.cancelled|completed` e `assessment.version.published|retired` em `AuditAllowlist.cs` é intencional; e incluir `EmailConfirmationTokens` na matriz de retenção de `docs/SECURITY.md` (ex.: expurgo 30 dias após expiração/uso/revogação).
- **O4 — Execução garantida de testes Linux no CI:** no job `ubuntu-latest` do `.github/workflows/ci.yml`, verificar que testes dependentes de Linux (symlinks e `UnixCreateMode 0600` em `LocalFileStorageTests`) efetivamente executam (`Passed`, não `Skipped`).

---

## Respostas às 11 perguntas da spec

1. **Os proxies confiáveis correspondem exatamente à topologia e é impossível forjar IP/host/esquema por conexão direta?**
   **Ainda não (ver B1).** Hoje `Program.cs` não configura `UseForwardedHeaders`. Para impedir forjamento por conexão direta (inclusive via loopback `127.0.0.1`/`::1`, que é default no ASP.NET Core!), o M9 precisa de `Proxy:Mode = Direct | ReverseProxy` obrigatório fora de Dev/Testing, limpar `KnownProxies`/`KnownIPNetworks`, exigir IPs/CIDRs explícitos (proibindo `0.0.0.0/0` e `::/0`) com `ForwardLimit` exato, habilitar apenas `XForwardedFor | XForwardedProto` (**nunca** `XForwardedHost`), e registrar `UseForwardedHeaders()` como **primeiro** middleware do pipeline.

2. **Startup falha fechado para `AllowedHosts`, `Storage:Root`, JWT, chaves AES, scanner, e-mail e limiter em cada ambiente?**
   **Parcialmente hoje; precisa fechar 5 lacunas na Onda 1/2/3 (ver B1, B2, B4, I3).** Hoje já falham fechado fora de Dev/Testing: `AllowedHosts`, `Storage:Root`, `Jwt:SigningKey` (presença + ≥ 32B), `Storage:Encryption:KeyId`/`Key`/`PreviousKeys`, `Scanner:Mode` e `Invitations:Enabled`. **Ainda NÃO falham fechado:** `ConnectionStrings:DefaultConnection` (cai para `localhost` em `Program.cs:31-32`), `Jwt:Issuer`/`Audience` (defaults em `:29-30`), entropia/placeholder de `Jwt:SigningKey`, `Proxy:Mode` + proxies confiáveis, `Email:*` (`LoggingNotificationSender` roda em `Production` em `Dispatch.cs:78`!), e `RateLimiting:Mode` (distribuído vs single-instance).

3. **E-mail é confirmado antes de membership/acesso? Tokens e destinatários estão ausentes de banco, logs, auditoria e respostas?**
   **Ainda não (ver B2, I1, I2).** Hoje `EmailConfirmed` é sempre `false` e nunca verificado em `AuthService.LoginAsync` nem em `InvitationAcceptService.AcceptAsync`. Para atender ao M9 com segurança real: criar `EmailConfirmationTokens` (token aleatório 256 bits, só `SHA-256` em banco, uso único, TTL 24h, `POST` body-only, lock `AspNetUsers FOR UPDATE`), exigir `user.EmailConfirmed` dentro de `AuthService.LoginAsync` (`401` uniforme) e `InvitationAcceptService.AcceptAsync` (sob `AspNetUsers FOR SHARE`, `404` uniforme), usar `Email:PublicBaseUrl` canônico, nunca gravar token bruto ou e-mail destinatário em `Notifications`/`AuditEvents`/logs/respostas, e adotar expurgo de contas não confirmadas contra pre-hijacking.

4. **O limite é distribuído e compartilhado ou single-instance está efetivamente imposto? O que ocorre se o backend cair?**
   **Hoje é em memória sem imposição de single-instance (ver B4).** O projeto ainda não possui pacote Redis nem lock de instância única. Decisão vinculante para a Onda 3: (a) em modo `Distributed`, usar Redis (script atômico com timeout ≤ 250ms + circuit breaker) preservando seleção por `EnableRateLimitingAttribute` metadata e duplo balde usuário/IP; em queda do Redis, rotas críticas (`auth-*`, `invitations-accept`, `candidate-deletion/export/upload`) **falham fechado (`503`)**, e rotas restantes falham fechado ou caem para limite local emergencial estritamente reduzido; (b) em modo `SingleInstance`, impor **trava técnica real** via `pg_try_advisory_lock` de sessão no PostgreSQL para que uma 2ª réplica falhe no startup ou fique `Unhealthy`/`503`. Além disso, `/health/ready` precisa de rate limiting próprio (`M1 R2`).

5. **Busca, entrevistas e export têm planos, timeouts e contagem de consultas aceitáveis no volume projetado?**
   **Ainda não — N+1 e full-scan confirmados (ver I4, I5).** Hoje `CandidateInterviewQueries.ListOwnAsync:80-87` e `InterviewsController.List:54-55` têm N+1 confirmado (até 51 queries/página), `CandidateAssessmentQueries.ExportOwnAsync` tem N+1, e `PublicJobQueries.SearchAsync:34-56` faz `ILIKE '%...%'` + `COUNT(*)` sem índice textual. Na Onda 3: eliminar N+1 via projeção/batch (fixando teto de queries em `QueryShapeTests`), adotar índices parciais `GIN (gin_trgm_ops)` após `EXPLAIN (ANALYZE, BUFFERS)` em dados sintéticos preservando a semântica `ILIKE` do M3, e manter `CommandTimeout(5s)` e `MaxDepth = 1000`.

6. **Expurgo concorrente não cria deadlock, referência quebrada ou auditoria por linha? É idempotente?**
   **Quase — restam 3 correções vinculantes da Onda 3 (ver I5 e M8 O1/O2/R3).** `RetentionPurger` e `DeletionExecutor` já respeitam a ordem global e idempotência, porém: (a) `RetentionMaintenanceQueries.DeleteExpiredRefreshTokensAsync:93-104` usa wCTE não-referenciada modificando as mesmas linhas do `DELETE` (violando PostgreSQL §7.8.2 e sujeita a deadlock `40P01` sob duas réplicas `SKIP LOCKED`) — substituir por claim por `FamilyId` ou `UPDATE` predecessores + `DELETE` em duas instruções numa transação curta; (b) `ClearAuditEventIpsAsync`/`ClearRefreshTokenIpsAsync:69-91` inserem 1 `retention.ip.cleared` por linha — substituir por no máximo 1 evento sumarizado por lote com mudanças efetivas; (c) envolver `DisableParticipantSlotsAsync` em transação curta e adicionar `SKIP LOCKED` + `LIMIT` no reaper de poison-pills de `Dispatch.cs:109-112`.

7. **O scanner testado é ClamAV real via compose? EICAR, timeout, indisponibilidade, resposta inválida, hash e download falham fechados?**
   **Ainda não (ver B5).** Hoje existem apenas testes com fake TCP server e `docker-compose.yml` não tem hardening nem job no CI. `ClamAvScanner.cs` já falha fechado para resposta inválida/truncada/vazia e `RecruiterApplicationsController` já exige `Clean` + SHA-256/tamanho, mas é preciso: (a) endurecer o serviço `clamav` no `docker-compose.yml` (digest pinado, `no-new-privileges`, `cap_drop`, limites de memória/PIDs, zero acesso a `Storage:Root`); (b) distinguir `Unavailable` (socket/daemon down → mantém `Pending`) de `Error` (resposta inválida) e não engolir `ct` de shutdown em `ClamAvScanner.cs:70`; (c) limpar `_retryAfter` em `ResumeScanService.cs`; (d) restringir `AllowSkipped` em `RecruiterApplicationsController.cs:192` à allowlist `Development`/`Testing`; e (e) rodar testes com daemon `clamd` real + EICAR no CI.

8. **Backup/restore inclui banco, binários e chaves necessárias, separados e restritos? Qual RPO/RTO foi medido?**
   **Ainda não implementado nem medido (ver B6).** Até o momento não existem scripts nem exercício de restore em ambiente isolado (portanto **nenhum RPO/RTO foi medido ainda**). O desenho obrigatório da Onda 4 deve: (a) garantir consistência `pg_dump` → cópia de `Storage:Root` (pausando purgas destrutivas durante a janela ou usando snapshot atômico de volume); (b) gerar `manifest.json` apenas com hashes, versão de migration e `requiredKeyIds` (jamais contendo as chaves); (c) manter `Storage:Encryption:Key`, `PreviousKeys` e `Jwt:SigningKey` em cofre/backup separado com acesso independente; e (d) executar `restore-check.sh` em ambiente isolado validando descriptografia + SHA-256 de 100% dos currículos ativos, migrations, login/download/scan, registrando o RPO/RTO real medido em `docs/OPERATIONS_M9.md`.

9. **Riscos aceitos (analytics M8-ADV-002/003, ZIP, heurística PCD, storage local, limiter single-instance) têm responsável, mitigação e gatilho de reavaliação?**
   **Parcialmente hoje (ver O1).** `docs/SECURITY.md` documenta as mitigações técnicas de `M8-ADV-002/003`, ZIP, heurística PCD, storage local e limiter em memória, mas **não** possui ainda uma tabela formal com **responsável nomeado (papel/owner), limite operacional numérico, gatilho explícito de reabertura e data de revisão**. Consolidar essa tabela em `docs/SECURITY.md` no fechamento do M9 (com validação humana para produto/PCD e operação/KMS).

10. **Workflow remoto executou secret scan, dependency scan, testes e branch protection? Quais exceções têm prazo/responsável?**
    **Não (ver B6).** O arquivo atual `.github/workflows/ci.yml` tem apenas 15 linhas (`checkout@v4`, `setup-dotnet@v4`, `dotnet build`, `dotnet test`), sem `permissions:` mínimas, sem pinning por SHA, sem secret scan, sem dependency vulnerability scan e sem ClamAV real — e branch protection é gate remoto/humano ainda não evidenciado. Onda 4 deve entregar o workflow endurecido, provar execução real em PR e `main` no repositório remoto, e registrar qualquer exceção de scanner com justificativa, responsável e data de expiração.

11. **Operação evita alegar conformidade integral com a LGPD e identifica responsabilidades e decisões que permanecem humanas?**
    **Sim na spec (`M9_SPEC.md:3`), mas precisa ser espelhado em `docs/OPERATIONS_M9.md` e `docs/SECURITY.md`.** O runbook operacional do M9 deve explicitar claramente que a plataforma entrega controles técnicos (minimização, export, exclusão/anonimização, criptografia em repouso, retenção e auditoria), **não** certificação jurídica LGPD, e listar em checklist assinável todas as decisões e ações que permanecem humanas: CIDRs/proxies e domínios de produção, decisão sobre Swagger, escolha/provisionamento do provedor de e-mail e DNS SPF/DKIM/DMARC, decisão Redis vs single-instance, aprovação de extensão `pg_trgm` no Postgres alvo, decisão de produto sobre heurística PCD e download de currículo vs visibilidade, provisionamento de KMS/object storage (se sair de single-instance), branch protection no GitHub e aprovação de RPO/RTO/backup.

---

## Tabela resumo de testes adversariais mínimos para M9

- **Onda 1 (`StartupHardeningTests`, `HttpBoundaryTests`):** matriz fail-closed de startup em `Staging`/`Production` (`AllowedHosts`, `DefaultConnection`, `Storage:Root`, `Jwt:SigningKey`/`Issuer`/`Audience`, `Storage:Encryption:*`, `Scanner:Mode`, `Proxy:Mode` + `KnownProxies`/`KnownNetworks` rejeitando `0.0.0.0/0`); spoofing de `X-Forwarded-For`/`Proto`/`Host` por conexão direta e por loopback não listado; extração correta de IP de proxy confiável chegando ao rate limiter; CORS (aprovada, desconhecida, `null`, preflight, sem credenciais indevidas); CSP global + `no-store` + HSTS apenas sob HTTPS; `404`/`405`/`500` em `ProblemDetails` sem stack trace/segredo; Swagger desligado em `Production`; `/health/ready` com throttling e resposta mínima.
- **Onda 2 (`EmailVerificationTests`, `EmailDeliveryTests`, `EmailProviderOptionsTests`):** fail-closed no startup em `Staging`/`Production` sem provedor/credencial/`PublicBaseUrl` ou com `RequireConfirmation=false`; login e `POST /api/invitations/accept` bloqueados com `401`/`404` uniformes antes da confirmação; token inválido/expirado/reutilizado/e-mail divergente/concorrência (1 sucesso, N falhas); ausência de token bruto e destinatário em DB, `AuditEvents`, `Notifications`, logs e HTTP; link usando `Email:PublicBaseUrl` (nunca `Host` do cliente); outbox após commit, idempotente em retry, e nunca enviando para usuário inativo ou não confirmado; exclusão do titular e retenção limpando `EmailConfirmationTokens`.
- **Onda 3 (`DistributedRateLimitTests`, `AncillaryRetentionConcurrencyTests`, `QueryShapeTests`, `SearchPlanTests`):** 2 instâncias + Redis compartilhando quota (user + IP, variações de path `%2F`/caixa/`;x=1`) e fail-closed (`503`) na queda do Redis para rotas críticas; modo `SingleInstance` bloqueando 2ª réplica no startup/readiness; 2 workers concorrentes de `AncillaryRetentionService` em cadeia de `RefreshTokens` sem `40P01`/`23503` e com no máximo 1 `retention.ip.cleared` por lote; teto de queries (zero N+1) em entrevistas e export de assessments; `M7 O6` (`https://evil.com\@meet.example.com/room` → `400`); `M6 O1` lazy expiry restrito ao candidato; `M7 O7` reaper com `SKIP LOCKED`; migration `pg_trgm` `Up`/`Down` + `EXPLAIN`; precedência `401/404 → 413/400` para body limits e query params.
- **Onda 4 (`ClamAvComposeTests`, `BackupRestoreTests`, `SecretAndDependencyGateTests`):** `docker compose --profile scan config`; scan real com `clamd` (PDF limpo, EICAR → `Infected`, timeout/indisponibilidade → `Unavailable`/`Pending` sem queimar tentativas nem liberar download, resposta truncada → `Error`); `Staging` rejeitando `AllowSkipped`; `restore-check.sh` em ambiente isolado provando integridade de 100% dos `ResumeFiles` (AES-GCM + `PreviousKeys` + SHA-256), zero chave no manifesto/relatório e RPO/RTO registrados; validação do `.github/workflows/ci.yml` (permissões mínimas, SHA pinning, gitleaks com `--redact`, dependency scan, testes Linux sem skip).
