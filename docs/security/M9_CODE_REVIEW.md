# M9 — Revisão Independente de Código e Segurança

**Escopo:** revisão somente leitura do diff `41ba06e..5d9a6b3` em `src/`, `tests/`, `scripts/`, `.github/workflows/ci.yml`, `.gitleaks.toml` e `docker-compose.yml`, confrontado com `docs/M9_SPEC.md` (incluindo decisões vinculantes pós-revisão), `docs/security/M9_DESIGN_REVIEW.md` e `docs/SECURITY.md`. Nenhum arquivo em `src/` ou em testes existentes foi modificado.

---

## Resumo por severidade

- **BLOCKER:** **2**
  - **M9-CR-B1** — `EmailConfirmationService.PurgeAsync` (`src/TalentFlow.Infrastructure/Email/EmailConfirmationService.cs:160-173`) sofre **envenenamento permanente de lote** (`23503 ForeignKeyViolation` em um único registro cancela o `DELETE ... LIMIT 200` inteiro, paralisando a limpeza anti-pre-hijacking) **e** exclui fisicamente contas inativas anonimizadas pelo M8 e contas `PlatformAdmin` (`Program.cs:373` cria o `PlatformAdmin` com `EmailConfirmed = false`).
  - **M9-CR-B2** — `DeletionExecutor` / `DeletionMaintenanceQueries.DeleteCandidateDataAsync` (`src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs:233-264`) **nunca remove `EmailConfirmationTokens` nem `EmailOutbox`** ao concluir a exclusão do titular (`DataRequest.Status = Completed`). Como o M8 anonimiza `AspNetUsers` sem `DELETE`, a FK `ON DELETE CASCADE` não dispara e o **e-mail real (`NormalizedEmail`, PII)** do titular excluído permanece em texto claro em `EmailConfirmationTokens`.
- **IMPORTANT:** **5**
  - **M9-CR-I1** — `SmtpEmailTransport.SendAsync` (`src/TalentFlow.Infrastructure/Email/EmailTransports.cs:18, 25`) depende de `SmtpClient.Timeout = 15_000`, que é **ignorado** por `SendMailAsync(mail, ct)` no .NET; um servidor SMTP que aceite TCP e trave pendura indefinidamente os workers de outbox e requisições `POST /invitations`.
  - **M9-CR-I2** — `SmtpEmailTransport.SendAsync` (`src/TalentFlow.Infrastructure/Email/EmailTransports.cs:20-25`) não valida endereço canônico (`address.Address == message.To`) nem rejeita caracteres de controle / separadores de linha Unicode (`\0`, `\u0085`, `\u2028`, `\u2029`) em `To` e `Subject` antes de abrir conexão; e `OrganizationInvitation.CleanEmail` (`src/TalentFlow.Domain/Invitations/OrganizationInvitation.cs:86-93`) usa `EmailAddressAttribute`, aceitando `DisplayName<victim@example.test>` (injeção de display-name no cabeçalho `To:`).
  - **M9-CR-I3** — `/health/ready` (`src/TalentFlow.Api/Program.cs:75, 293`) continua anônimo **sem rate limiting** (executando query no PostgreSQL a cada chamada) e sem `ResponseWriter` mínimo explícito, descumprindo `M9_SPEC.md:29` e a decisão vinculante `B4` (`M9_DESIGN_REVIEW.md:136`).
  - **M9-CR-I4** — `StorageEncryptionOptions.Load` (`src/TalentFlow.Infrastructure/Storage/StorageEncryptionOptions.cs:9, 19-37`) aceita a chave hardcoded de desenvolvimento (`LocalOnlyKey` / `KeyId = "local-only"`) e chaves constantes de baixa entropia (ex.: 32 bytes `0x41`) em `Staging`/`Production`, descumprindo `M9_SPEC.md:26` ("ausência de defaults fracos").
  - **M9-CR-I5** — `EmailSettings.Validate` (`src/TalentFlow.Infrastructure/Email/EmailSettings.cs:72-80, 94-102`) aceita credenciais SMTP compostas apenas por espaços em branco (`"   "`) e `Email:PublicBaseUrl` com `@` (userinfo vazio `https://@app.example.test`) ou barra invertida (`https://app.example.test\`) em `Staging`/`Production`.
- **OPTIONAL:** **6** (`M9-CR-O1`..`M9-CR-O6`) — allowlist ampla no `.gitleaks.toml`, robustez de verificação de output/pending-migrations no `ci.yml`, digest no `mailpit` + hardening no `db` do `docker-compose.yml`, limpeza residual do `_retryAfter` no `ResumeScanService`, imprecisões pontuais em `SECURITY.md:244` / `EmailSettings.cs:41` / `AuthService.cs:180-181`, e exercício completo de restore com descriptografia real em dados populados.

Para cada um dos 7 findings `BLOCKER` e `IMPORTANT` há teste de regressão falhando no estado atual (`5d9a6b3`) em [M9CodeReviewRegressionTests.cs](file:///mnt/c/dev/TalentFlow/tests/TalentFlow.IntegrationTests/Adversarial/M9Round2/M9CodeReviewRegressionTests.cs).

---

## Matriz de verificação dos requisitos M9

| Área verificada | Estado | Evidência / observação |
|---|---|---|
| `ForwardedHeaders` / `KnownProxies` e ordem de middleware | **OK** | `Program.cs:233-234` executa `UseForwardedHeaders()` primeiro (somente em `ReverseProxy`); `StartupConfiguration.cs:98-112` limpa defaults loopback (`KnownProxies.Clear()`, `KnownIPNetworks.Clear()`), habilita apenas `XForwardedFor \| XForwardedProto` (nunca `XForwardedHost`), valida `ForwardLimit` 1..5, rejeita `0.0.0.0`/`::`/`/0` e corrige `RequireHeaderSymmetry = false` (`M9-ADV-001`). |
| Nenhuma resposta antes de auth/rate limiter (regra M3) | **OK (com ressalva I3)** | Pipeline `UseForwardedHeaders` → `UseExceptionHandler` → `UseStatusCodePages` → headers `OnStarting` → `UseRouting` → `UseCors` → `UseAuthentication` → `UseRateLimiter` → tenant middleware (só autenticado) → `UseAuthorization` → `MapControllers`. Rotas inexistentes/métodos errados retornam `401` Problem Details para anônimos (`M9ProductionHttpBoundaryTests.cs:46-75`). `StrictQuery` e `BodyLimit` são `IResourceFilter` (executam após `401`/`404`). Ressalva: `/health/ready` sem limiter (**M9-CR-I3**). |
| Startup fail-closed por ambiente | **FALHA PARCIAL (I4, I5)** | `StartupConfiguration.Validate`, `ScannerRegistration.AddMalwareScanning`, `StorageEncryptionOptions.Load`, `EmailSettings.Validate` e `Cors:AllowedOrigins` falham fechado para chaves ausentes em `Staging`/`Production`. Gaps encontrados: **M9-CR-I4** (`LocalOnlyKey`/chaves constantes aceitas em produção) e **M9-CR-I5** (SMTP whitespace e `PublicBaseUrl` com `@`/`\`). |
| Headers / CORS / Swagger | **OK** | `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` (respeitando `sandbox` nos downloads), HSTS apenas sob HTTPS fora de Dev/Testing, `Cache-Control: no-store` nas rotas privadas/auth, CORS fail-closed sem wildcard/credenciais (`Program.cs:224-264`), `MapOpenApi()` somente em `Development` (`Program.cs:294`). |
| Confirmação de e-mail (token, TTL, uso único, enumeração, pre-hijacking, `PublicBaseUrl`, vazamentos) | **FALHA (B1, B2)** | Token 256 bits Base64Url (43 chars), só SHA-256 `char(64)` no banco, `FixedTimeEquals`, TTL 24h, `POST` body-only, lock `AspNetUsers FOR UPDATE` → `EmailConfirmationTokens FOR UPDATE`, link com `PublicBaseUrl` em fragmento `#token=`, zero token/e-mail em logs/audit/DB/respostas, login checa `!EmailConfirmed` após `CheckPasswordSignInAsync` (uniforme `401`), `409` no register aceito e documentado em `SECURITY.md:267`. **Falhas críticas:** **M9-CR-B1** (pre-hijacking `PurgeAsync` envenenável + deleta `PlatformAdmin`/anonimizados) e **M9-CR-B2** (exclusão do titular não limpa `EmailConfirmationTokens`/`EmailOutbox`). |
| Convite exige e-mail confirmado | **OK** | `InvitationService.cs:98-102` verifica `(emailSettings.RequireConfirmation && !user.EmailConfirmed)` sob `AspNetUsers FOR SHARE`, retornando o mesmo `404 invitation_invalid`. |
| Outbox fora da transação | **OK** | `AuthService.cs:47-52` grava `EmailOutboxItem` (apenas `UserId` + `Kind`) na mesma transação do registro. `EmailConfirmationService.cs:79-118` faz claim com `FOR UPDATE SKIP LOCKED` + lease 2 min + reaper de poison-pill, cria token em transação curta (`PrepareAsync`), chama `transport.SendAsync` **fora** de qualquer transação e atualiza `Sent`/`Failed`/`Dead` com updates condicionados ao estado. `NotificationDispatcher` (`Dispatch.cs:110-116`) também corrigiu o reaper com `SKIP LOCKED`/`LIMIT`. |
| Adaptador SMTP (`SmtpEmailTransport`) | **FALHA (I1, I2)** | STARTTLS obrigatório fora de Dev/Testing (`EmailSettings.cs:85`) e `SmtpSettings.ToString()` omite senha (`EmailSettings.cs:12`). **Falhas:** **M9-CR-I1** (`SendMailAsync` ignora `Timeout = 15_000`) e **M9-CR-I2** (sem guarda de mailbox canônico/controles em `To` e `Subject` antes da conexão + `OrganizationInvitation.CleanEmail` aceita `DisplayName<addr>`). |
| ClamAV `Unavailable` vs `Error` e fail-closed | **OK (O4)** | `ClamAvScanner.cs:64-81` distingue `Unavailable` (timeout interno / `SocketException` / `IOException` / `ObjectDisposedException`), relança `OperationCanceledException` do caller, e mantém `Error` para respostas vazias/truncadas/malformadas. `ResumeScanService.cs:76-91` não queima `ScanAttempts` em `Unavailable`, mantém `Pending` (download sempre bloqueado), e `RecruiterApplicationsController.cs:192` restringe `AllowSkipped` à allowlist `Development`/`Testing`. |
| Scripts de backup/restore (`scripts/backup/*`) | **OK (O6)** | `backup.sh` e `restore-check.sh` usam `umask 077`, recusam destinos dentro do repo e symlinks, validam container `postgres:17*`, operam somente leitura no principal (`pg_dump -Fc`, `SELECT`/`COPY`), isolam o restore em container efêmero com `tmpfs`, rede dedicada e trap verificado por label/nome/zero volumes, sem imprimir credenciais, PII ou chaves. |
| `.github/workflows/ci.yml` | **OK (O1, O2)** | `permissions: { contents: read }`, actions pinadas por SHA completo (40 chars), `persist-credentials: false`, `build-test` (`-warnaserror`), `secret-scan` (`gitleaks` com `fetch-depth: 0`), `dependency-scan`, `real-services` (ClamAV + Mailpit reais). Melhorias de endurecimento em **O1** e **O2**. |
| `docker-compose.yml` | **OK (O3)** | `db` restrito a `127.0.0.1:5432` em rede `internal: true`; `clamav` com versão+digest SHA-256, `read_only`, `tmpfs` (`noexec,nosuid`), `cap_drop: [ALL]` + mínimo necessário (`CHOWN, SETUID, SETGID, DAC_OVERRIDE, FOWNER`), `no-new-privileges:true`, limites de RAM/CPU/PIDs e rede `scanner` isolada; `mailpit` em loopback com `cap_drop: [ALL]` e `read_only`. |
| Migrations M8 (`;`) e M9 (DDL + rollback) | **OK** | `20261202074151_AddM8MaintenanceStorage.cs:38` adicionou o `;` faltante no `UPDATE`. `20261202144750_AddM9EmailConfirmation.cs` usa DDL EF pura (`CK_EmailConfirmationTokens_Expiry`, índices únicos/parciais, FKs) e `Down()` remove ambas as tabelas de forma limpa. |
| Fechamentos Faixa B (M6 O1, M7 O1/O2/O6/O7, M8 R1/R2/R3) | **OK** | Todos verificados em código: `\` rejeitado em `MeetingUrlRules`, N+1 removido em `InterviewListQueries` e `CandidateInterviewQueries`, `BodyLimit`/`StrictQuery` pós-auth, `SKIP LOCKED`/`LIMIT` no reaper, `ExpireOwnDueAsync` escopado ao candidato, `AnotherActiveAdminExistsAsync` em `OrganizationsController`, filtro `ApplicationNotes.Any(...)` em `AuditEventsController` e transação atômica em `DisableParticipantSlotsAsync`. |

---

## BLOCKER

### M9-CR-B1 — Envenenamento permanente de lote e exclusão física indevida de `PlatformAdmin` / contas anonimizadas em `EmailConfirmationService.PurgeAsync`

- **Arquivo:linha:**
  - [EmailConfirmationService.cs:160-173](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailConfirmationService.cs#L160-L173)
  - [Program.cs:373](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Api/Program.cs#L373)
- **Evidência concreta:**
  ```csharp
  if (settings.RequireConfirmation)
  try { total += await db.Database.ExecuteSqlInterpolatedAsync($"""
          DELETE FROM "AspNetUsers" u WHERE u."Id" IN (
              SELECT x."Id" FROM "AspNetUsers" x
              WHERE x."EmailConfirmed" = FALSE AND x."CreatedAt" < {accountCutoff}
                AND NOT EXISTS (SELECT 1 FROM "Memberships" m WHERE m."UserId" = x."Id")
                AND NOT EXISTS (SELECT 1 FROM "Applications" a WHERE a."CandidateUserId" = x."Id")
                AND NOT EXISTS (SELECT 1 FROM "CandidateProfiles" p WHERE p."UserId" = x."Id")
                AND NOT EXISTS (SELECT 1 FROM "DataRequests" d WHERE d."UserId" = x."Id")
                AND NOT EXISTS (SELECT 1 FROM "Notifications" n WHERE n."RecipientUserId" = x."Id")
                AND NOT EXISTS (SELECT 1 FROM "OrganizationInvitations" i WHERE i."AcceptedByUserId" = x."Id" OR i."InvitedByUserId" = x."Id")
              LIMIT {batch} FOR UPDATE OF x SKIP LOCKED)
          """, ct); }
  catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.ForeignKeyViolation) { /* it did become something: keep it */ }
  ```
  1. **Envenenamento permanente de lote:** o `DELETE` remove até 200 usuários em uma única instrução SQL, omitindo diversas tabelas que têm FK `ON DELETE RESTRICT` para `AspNetUsers` (`NotificationPreferences.UserId`, `JobFavorites.CandidateUserId`, `Organizations.CreatedByUserId`, `Jobs.CreatedByUserId`, `JobStatusHistories.ByUserId`, `OrganizationInvitations.RevokedByUserId`, `ApplicationMovements.ByUserId`, `ApplicationNotes.AuthorUserId`, `Evaluations.EvaluatorUserId`, `Questionnaires.CreatedByUserId`, `AssessmentAssignments.AssignedByUserId`, `Interviews.CreatedByUserId`/`CandidateUserId`, `InterviewParticipants.UserId`, `InterviewSlots.UserId`). Quando **um único** registro selecionado no lote possui qualquer dessas FKs, o PostgreSQL aborta e desfaz o **`DELETE` inteiro** com `23503`, o `catch` descarta o erro silenciosamente e, em toda execução futura, o mesmo registro volta a entrar no `LIMIT 200`.
  2. **Exclusão física de contas inativas anonimizadas (M8) e de `PlatformAdmin`:** a cláusula `WHERE` não exige `x."IsActive" = TRUE` nem exclui usuários com papel `PlatformAdmin`. Uma conta anonimizada pelo M8 (`IsActive = FALSE`) que tinha `EmailConfirmed = FALSE` ou o `PlatformAdmin` bootstrap criado por `Program.cs:373` (que não define `EmailConfirmed = true`) é **fisicamente excluído** da tabela `AspNetUsers` após 7 dias (além de o `PlatformAdmin` bootstrap ficar impedido de fazer login quando `Email:RequireConfirmation = true`).
- **Impacto:**
  - **Paralisação permanente da mitigação anti-pre-hijacking:** após o primeiro registro "veneno", nenhuma conta não confirmada volta a ser purgada, permitindo bloqueio indefinido de endereços de vítimas (combinado ao `409 Conflict` no registro).
  - **Quebra de integridade operacional/M8:** deleção silenciosa de contas administrativas (`PlatformAdmin`) ou de contas anonimizadas que o M8 mantém deliberadamente em `AspNetUsers`.
- **Correção recomendada:**
  1. Em `EmailConfirmationService.PurgeAsync`:
     - Exigir `x."IsActive" = TRUE` e excluir `PlatformAdmin` (`AND NOT EXISTS (SELECT 1 FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r."Id" = ur."RoleId" WHERE ur."UserId" = x."Id" AND r."NormalizedName" = 'PLATFORMADMIN')`).
     - Cobrir com `NOT EXISTS` todas as tabelas com FK `Restrict` para `AspNetUsers`.
     - Selecionar os IDs candidatos (`ORDER BY x."CreatedAt", x."Id" LIMIT {batch}`) e executar a exclusão de forma isolada por candidato (ou em subtransação/`SAVEPOINT` por item), de modo que um `23503` inesperado jamais aborte a limpeza dos demais usuários do lote.
  2. Em `Program.cs:373`: criar o `PlatformAdmin` bootstrap com `EmailConfirmed = true`.
- **Testes de regressão (`M9Round2`):**
  - `M9_CR_B1_Purge_batch_must_not_be_poisoned_by_unconfirmed_user_with_restrict_fk`
  - `M9_CR_B1_Purge_must_not_physically_delete_inactive_anonymized_user_or_platform_admin`

---

### M9-CR-B2 — `DeletionExecutor` não exclui `EmailConfirmationTokens` (com `NormalizedEmail` em texto claro) nem `EmailOutbox` ao concluir exclusão do titular

- **Arquivo:linha:**
  - [DeletionMaintenanceQueries.cs:233-264](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs#L233-L264)
  - [DeletionExecutor.cs:122-154](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Services/DeletionExecutor.cs#L122-L154)
- **Evidência concreta:**
  - `DeletionExecutor` anonimiza `AspNetUsers` via `AnonymizeAccountAsync` (`DeletionMaintenanceQueries.cs:253-264`) sem executar `DELETE FROM "AspNetUsers"`. Por isso, `OnDelete(DeleteBehavior.Cascade)` nas FKs de `EmailConfirmationTokens` e `EmailOutbox` (`20261202144750_AddM9EmailConfirmation.cs:36, 61`) **nunca é acionado**.
  - `DeleteCandidateDataAsync` (`DeletionMaintenanceQueries.cs:233-251`) remove `JobFavorites`, `NotificationPreferences`, `Notifications`, `UserClaims`, `UserLogins`, `UserTokens`, `UserRoles` e anonimiza `OrganizationInvitations`, mas **não toca** em `db.EmailConfirmationTokens` nem em `db.EmailOutbox`.
  - Como `EmailConfirmationTokens` armazena `NormalizedEmail` (endereço real do titular), após `DataRequest.Status == Completed` e emissão do evento `candidate.deletion.execution_completed`, o e-mail real do titular excluído continua gravado em texto claro no banco (e em qualquer backup tirado após a conclusão).
  - Descumpriu as decisões vinculantes **B2** (`M9_DESIGN_REVIEW.md:72`) e **I2** (`M9_DESIGN_REVIEW.md:245`), adotadas integralmente por `M9_SPEC.md:152`.
- **Impacto:** Retenção indevida de PII (endereço de e-mail real do titular) em `EmailConfirmationTokens` e metadados órfãos em `EmailOutbox` após a exclusão de conta ser declarada `Completed`.
- **Correção recomendada:**
  - Em `DeletionMaintenanceQueries.DeleteCandidateDataAsync`:
    ```csharp
    await db.EmailConfirmationTokens.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
    await db.EmailOutbox.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
    ```
  - Em `DeletionMaintenanceQueries.KillSwitchAsync` (`lines 62-72`): revogar imediatamente tokens pendentes de `EmailConfirmationTokens` (`UsedAt == null && RevokedAt == null`) durante a fase 0.
- **Teste de regressão (`M9Round2`):**
  - `M9_CR_B2_DeletionExecutor_must_remove_email_confirmation_tokens_and_outbox_on_completion`

---

## IMPORTANT

### M9-CR-I1 — `SmtpEmailTransport.SendAsync` não impõe timeout real em `SendMailAsync` (`SmtpClient.Timeout` é ignorado em chamadas assíncronas)

- **Arquivo:linha:**
  - [EmailTransports.cs:18, 25](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailTransports.cs#L18-L25)
  - [EmailSenders.cs:61](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailSenders.cs#L61)
  - [InvitationService.cs:49](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Services/InvitationService.cs#L49)
- **Evidência concreta:**
  ```csharp
  using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseStartTls, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 15_000 };
  ...
  await client.SendMailAsync(mail, ct);
  ```
  No .NET (`System.Net.Mail.SmtpClient`), a propriedade `Timeout` aplica-se **somente** ao método síncrono `Send`, sendo ignorada por `SendMailAsync(MailMessage, CancellationToken)`. Nos workers (`EmailOutboxService`, `NotificationDispatchService`), `ct` é `stoppingToken` (nunca cancelado até o shutdown da aplicação).
- **Impacto:** Um servidor SMTP lento ou uma queda silenciosa de rede/firewall (TCP aberto sem resposta) trava `SendMailAsync` indefinidamente — excedendo o lease de 2 minutos do outbox, bloqueando completamente o worker de e-mail/notificações e segurando requisições HTTP em `POST /api/organizations/{orgId}/invitations`.
- **Correção recomendada:**
  - Criar `using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(15));` e chamar `await client.SendMailAsync(mail, cts.Token);`.
- **Teste de regressão (`M9Round2`):**
  - `M9_CR_I1_SmtpEmailTransport_must_enforce_timeout_on_stalled_smtp_server`

---

### M9-CR-I2 — Falta de validação estrita contra injeção de cabeçalho/display-name/caracteres de controle em `SmtpEmailTransport` e `OrganizationInvitation.CleanEmail`

- **Arquivo:linha:**
  - [EmailTransports.cs:15-26](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailTransports.cs#L15-L26)
  - [OrganizationInvitation.cs:86-93](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Domain/Invitations/OrganizationInvitation.cs#L86-L93)
- **Evidência concreta:**
  - `SmtpEmailTransport.SendAsync` não valida `message.To` com a regra estrita `EmailSettings.IsMailbox` (`MailAddress.TryCreate(to, out var a) && a.Address == to && !to.Any(char.IsControl)`) nem rejeita caracteres de controle (`\0`, `\x01-\x1F`, `\x7F`) e separadores de linha Unicode (`\u0085`, `\u2028`, `\u2029`) em `message.Subject`.
  - Como `new MailAddress("Spoofed <victim@example.test>")` é válido na BCL e `MailMessage.Subject` rejeita apenas `\r`/`\n` (aceitando `\0`, `\u2028`, `\u2029`), esses payloads passam pela construção da mensagem e abrem conexão SMTP real.
  - Em `OrganizationInvitation.CleanEmail` (`OrganizationInvitation.cs:89-90`), `new EmailAddressAttribute().IsValid(text)` aceita qualquer string com um único `@` fora das extremidades — permitindo `Spoofed<victim@example.test>` (sem espaço), que é persistido e entregue ao SMTP com Display Name injetado no cabeçalho `To:`.
- **Impacto:** Spoofing de display-name em convites enviados via SMTP (`To: "Spoofed" <victim@example.test>`) e ausência de guarda defensiva no adaptador SMTP contra caracteres de controle e separadores de linha em destinatário/assunto.
- **Correção recomendada:**
  - Em `SmtpEmailTransport.SendAsync` (antes de instanciar `SmtpClient`): rejeitar com `ArgumentException` qualquer `message.To` que não seja endereço canônico puro (`MailAddress.TryCreate(to, out var a) && string.Equals(a.Address, to, StringComparison.Ordinal) && !to.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))`) e qualquer `message.Subject` contendo `\r`, `\n`, `char.IsControl`, `\u0085`, `\u2028` ou `\u2029`.
  - Em `OrganizationInvitation.CleanEmail`: exigir também `MailAddress.TryCreate(text, out var a) && string.Equals(a.Address, text, StringComparison.Ordinal)`.
- **Testes de regressão (`M9Round2`):**
  - `M9_CR_I2_SmtpEmailTransport_must_reject_non_canonical_recipient_and_control_chars_in_subject_before_connecting`
  - `M9_CR_I2_OrganizationInvitation_must_reject_display_name_angle_bracket_email`

---

### M9-CR-I3 — `/health/ready` anônimo permanece sem rate limiting (consulta PostgreSQL irrestrita)

- **Arquivo:linha:**
  - [Program.cs:75, 292-293](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Api/Program.cs#L292-L293)
- **Evidência concreta:**
  - `Program.cs:75` registra `AddDbContextCheck<ApplicationDbContext>("postgres", tags: ["ready"])`.
  - `Program.cs:293` mapeia `app.MapHealthChecks("/health/ready", ...).AllowAnonymous();` sem `.RequireRateLimiting(...)`, sem política de throttling e sem `Cache-Control: no-store`.
  - Descumpre `M9_SPEC.md:29` (*"Restringir health/ready à infraestrutura ou defendê-lo de abuso"*) e a decisão vinculante **B4** (`M9_DESIGN_REVIEW.md:136`).
- **Impacto:** Permite a qualquer cliente anônimo disparar requisições ilimitadas que executam consultas reais ao PostgreSQL, criando vetor direto de exaustão do pool de conexões.
- **Correção recomendada:**
  - Registrar política `health-ready` por IP (ex.: 60/min) em `AddRateLimiter` e encadear `.RequireRateLimiting("health-ready")` em `/health/ready`, definindo `ResponseWriter` explícito (`{"status":"Healthy"|"Unhealthy"}`) e `Cache-Control: no-store`.
- **Teste de regressão (`M9Round2`):**
  - `M9_CR_I3_Health_ready_endpoint_must_enforce_rate_limiting_metadata`

---

### M9-CR-I4 — `StorageEncryptionOptions.Load` aceita a chave hardcoded de desenvolvimento (`LocalOnlyKey`) e chaves constantes em `Staging`/`Production`

- **Arquivo:linha:**
  - [StorageEncryptionOptions.cs:9, 19-37](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Storage/StorageEncryptionOptions.cs#L9-L37)
- **Evidência concreta:**
  - `StorageEncryptionOptions.cs:9` define a chave pública conhecida no código-fonte: `LocalOnlyKey = SHA256.HashData("TalentFlow explicit local-only development storage key"u8)`.
  - Em `Staging`/`Production`, `lines 19-24` e `27-37` rejeitam apenas comprimento != 32 ou todos os bytes iguais a `0x00`, **aceitando** `KeyId = "local-only"`, os bytes exatos de `LocalOnlyKey` e chaves triviais de 32 bytes idênticos (ex.: `0x41 * 32`) tanto em `Storage:Encryption:Key` quanto em `PreviousKeys`.
  - Descumpre `M9_SPEC.md:26` (*"chaves AES-GCM atuais e anteriores: formato, comprimento, IDs distintos e ausência de defaults fracos"*).
- **Impacto:** Um erro de provisionamento copiando a chave local-only ou um placeholder repetitivo para `Staging`/`Production` inicializa silenciosamente a criptografia em repouso com chave comprometida conhecida publicamente no repositório.
- **Correção recomendada:**
  - Fora de `Development`/`Testing`, rejeitar `KeyId` igual a `"local-only"` (case-insensitive), rejeitar qualquer chave (`Key` ou `PreviousKeys`) igual a `LocalOnlyKey` (`CryptographicOperations.FixedTimeEquals`) e exigir variedade mínima de bytes (ex.: `key.Distinct().Count() >= 8`).
- **Teste de regressão (`M9Round2`):**
  - `M9_CR_I4_StorageEncryptionOptions_must_reject_local_only_key_and_constant_byte_keys_outside_dev_testing`

---

### M9-CR-I5 — `EmailSettings.Validate` aceita credenciais SMTP somente com espaços e `Email:PublicBaseUrl` com `@` / `\` em `Staging`/`Production`

- **Arquivo:linha:**
  - [EmailSettings.cs:72-80, 94-102](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailSettings.cs#L72-L102)
- **Evidência concreta:**
  - `EmailSettings.cs:74-75`: usa `string.IsNullOrEmpty(user)` e `string.IsNullOrEmpty(password)` em vez de `IsNullOrWhiteSpace`, aceitando `"   "` como `Email:Smtp:Username` e `Email:Smtp:Password` em `Staging`/`Production`.
  - `EmailSettings.cs:96-99` (`ParseOrigin`): verifica `!string.IsNullOrEmpty(uri.UserInfo)` sobre `System.Uri`, que normaliza silenciosamente `https://@app.example.test` para `UserInfo == ""` e `https://app.example.test\` para `AbsolutePath == "/"` — ambos passam na validação em `Production` (mesma armadilha de parser já mitigada em `MeetingUrlRules` na Faixa B).
- **Impacto:** Configuração inválida ou malformada de credenciais SMTP ou origem canônica passa pelo startup fail-closed em `Staging`/`Production` e só falha em runtime ou gera URLs inesperadas.
- **Correção recomendada:**
  - Usar `string.IsNullOrWhiteSpace` para `Email:Smtp:Username`/`Password` (rejeitando whitespace-only fora de Dev/Testing).
  - Em `ParseOrigin`: rejeitar `text.Contains('@')`, `text.Contains('\\')` e qualquer `char.IsControl` ou `char.IsWhiteSpace` no texto bruto antes de `Uri.TryCreate`.
- **Teste de regressão (`M9Round2`):**
  - `M9_CR_I5_EmailSettings_must_reject_whitespace_smtp_credentials_and_empty_userinfo_or_backslash_public_base_url`

---

## OPTIONAL

- **M9-CR-O1 — Allowlist ampla por arquivo inteiro em [.gitleaks.toml:8-10](file:///mnt/c/dev/TalentFlow/.gitleaks.toml#L8-L10):**
  - `paths = ['''src/TalentFlow\.Api/StartupConfiguration\.cs''']` isenta o arquivo inteiro no `secret-scan`. Restringir a allowlist a `regexes` exatas da lista `WeakJwtKeys` (ou `regexTarget = "line"`) evita que um segredo real inserido futuramente no mesmo arquivo passe despercebido.
- **M9-CR-O2 — Endurecimento adicional em [.github/workflows/ci.yml:40-48, 74-78, 112-116](file:///mnt/c/dev/TalentFlow/.github/workflows/ci.yml#L74-L116):**
  - `dependency-scan` (`:77-78`) verifica apenas `grep -qE '^\s+>' vuln.txt`; se o NuGet falhar ao consultar o feed de vulnerabilidades emitindo warning com exit 0, o passo pode passar verde — validar também ausência de warnings de rede / presença de saída esperada.
  - `real-services` (`:112-116`) verifica apenas ausência de `Skipped`, sem confirmar que `Passed!`/`Total tests:` foi `> 0` (se o filtro `--filter` não casar nenhum teste, `dotnet test` pode sair 0 silenciosamente).
  - `build-test` ainda não inclui o gate `dotnet ef migrations has-pending-model-changes` (previsto em `M9_DESIGN_REVIEW.md` B6).
- **M9-CR-O3 — Hardening residual em [docker-compose.yml:2-15, 46-60](file:///mnt/c/dev/TalentFlow/docker-compose.yml#L2-L60):**
  - `mailpit` (`:47`) usa tag `axllent/mailpit:v1.21.8` sem digest `@sha256:...` (diferente do `clamav`, que já fixa versão + digest).
  - `db` (`:2-15`) pode receber `security_opt: [no-new-privileges:true]` e limites de memória/PIDs (mesmo em dev local).
- **M9-CR-O4 — Limpeza residual de `_retryAfter` em [ResumeScanService.cs:22, 45](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Scanning/ResumeScanService.cs#L22-L45):**
  - Entradas de currículos excluídos antes do vencimento do backoff nunca voltam em `PendingScanIdsAsync(50)` e permanecem em `_retryAfter`; fazer uma varredura simples das chaves vencidas (`at <= nowForBackoff` não presentes na lista `pending`) por ciclo fecha o vazamento de memória residual.
- **M9-CR-O5 — Inconsistências menores de código/documentação:**
  - [docs/SECURITY.md:244](file:///mnt/c/dev/TalentFlow/docs/SECURITY.md#L244) afirma incorretamente que *"Status code pages convert empty 404/405 responses to Problem Details before the authorization fallback can turn missing routes into 401"* — o comportamento real (correto, regra M3 e comprovado em `M9ProductionHttpBoundaryTests.cs:45-75`) é o oposto: anônimos recebem `401` Problem Details e autenticados recebem `404`/`405` Problem Details.
  - [EmailSettings.cs:41](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailSettings.cs#L41) permite `Email:Provider=Fake` em `Development` apesar de a mensagem de erro afirmar `"Email:Provider Fake is only for Testing."` e a spec restringir `Fake` a `Testing`.
  - [AuthService.cs:180-181](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Services/AuthService.cs#L180-L181) lê `configuration["Jwt:Issuer"]!` e `configuration["Jwt:Audience"]!` diretamente em vez de consumir `ApiStartupSettings`, podendo emitir JWT com `iss`/`aud` nulos se omitidos em `Development`/`Testing`.
  - [EmailConfirmationToken](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs#L618-L629) não tem guarda de imutabilidade no `ChangeTracker` equivalente ao de `OrganizationInvitation` (embora `TokenHash`/`NormalizedEmail` tenham `private set`).
- **M9-CR-O6 — Exercício completo de restore com dados populados e descriptografia real ([OPERATIONS_M9.md:46, 65-79](file:///mnt/c/dev/TalentFlow/docs/OPERATIONS_M9.md#L46-L79)):**
  - `restore-check.sh` está seguro e bem isolado, mas o relatório registrado em `OPERATIONS_M9.md:65-79` foi executado em banco vazio (`files=0, KeyIds=0`) e sem teste de descriptografia real dos envelopes `TFEN` a partir de cofre separado + smoke test de login/download/scan (`M9_SPEC.md:101`).

---

## Gates operacionais / Ondas fora do diff `41ba06e..5d9a6b3` (bloqueios de produção já conhecidos)

Mantidos explícitos para que não sejam declarados fechados antes da entrega real:
1. **Onda 3 — Rate limiter distribuído ou trava técnica real de `SingleInstance` (`pg_try_advisory_lock`):** ainda não implementado no código (reconhecido em `docs/OPERATIONS_M9.md:61`). Enquanto não houver backend compartilhado ou trava de instância única no startup/readiness, produção **não** pode escalar além de 1 réplica (também limitado por `LocalFileStorage`).
2. **Onda 3 — Busca pública (`pg_trgm` + `EXPLAIN ANALYZE` em volume sintético) e fechamento M8 O1/O2 (`AncillaryRetention`):** fora deste diff.
3. **Ações humanas de produção:** provisionamento de segredos em secret manager, CIDRs reais de proxy, provedor SMTP + DNS SPF/DKIM/DMARC, branch protection no remoto GitHub e execução real de restore-check em banco populado + drill de chaves.

---

## Reverificação final (`5d9a6b3..7adf754`)

**Veredito:** **PASS — 0 BLOCKER / 0 IMPORTANT** (todos os 7 findings `M9-CR-B1`, `M9-CR-B2`, `M9-CR-I1`..`M9-CR-I5` efetivamente fechados em código, sem novas regressões e sem afrouxamento de testes).

### Verificação por finding

| ID | Status | Evidência verificada em `5d9a6b3..7adf754` |
|---|---|---|
| **M9-CR-B1** | **FECHADO** | [EmailConfirmationService.cs:156-195](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailConfirmationService.cs#L156-L195) agora filtra `x."IsActive" = TRUE`, exclui `PlatformAdmin` via `AspNetUserRoles`/`AspNetRoles`, inclui `NOT EXISTS` para `NotificationPreferences`, `JobFavorites`, `Organizations` e `Jobs`, e executa o `DELETE` **por candidato** (com rechecagem atômica `AND "EmailConfirmed" = FALSE AND "IsActive" = TRUE` e `catch` de `23503` isolado por linha, sem jamais abortar o lote). [Program.cs:374](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Api/Program.cs#L374) cria o `PlatformAdmin` bootstrap com `EmailConfirmed = true`. Também passou a limpar `EmailOutbox` de contas inativas em `PurgeAsync:157`. |
| **M9-CR-B2** | **FECHADO** | [DeletionMaintenanceQueries.cs:72-73](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs#L72-L73) revoga imediatamente tokens pendentes em `EmailConfirmationTokens` na fase 0 (`KillSwitchAsync`, sob o lock já existente `AspNetUsers FOR UPDATE` — mesma ordem de locks de `ConfirmAsync`, sem ciclo). [DeletionMaintenanceQueries.cs:249-251](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs#L249-L251) executa `ExecuteDeleteAsync` idempotente em `EmailConfirmationTokens` (removendo o `NormalizedEmail` em texto claro) e `EmailOutbox` durante `DeleteCandidateDataAsync` antes de marcar `DataRequest = Completed`. |
| **M9-CR-I1** | **FECHADO** | [EmailTransports.cs:29-33](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailTransports.cs#L29-L33) envolve `SendMailAsync` com `CancellationTokenSource.CreateLinkedTokenSource(ct)` + `CancelAfter(TimeSpan.FromSeconds(15))`, traduzindo timeout interno (`!ct.IsCancellationRequested`) para `TimeoutException` e preservando o cancelamento de shutdown do host. |
| **M9-CR-I2** | **FECHADO** | [EmailSettings.cs:157-162](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailSettings.cs#L157-L162) expõe `IsBareMailbox` rejeitando controles, whitespace, `< > " , ;` e `\u2028`/`\u2029` + conferindo `address.Address == text`; [EmailTransports.cs:18-21](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailTransports.cs#L18-L21) valida `message.To` e `message.Subject` (controles + `\u2028`/`\u2029`) **antes** de instanciar `SmtpClient`/abrir socket; [OrganizationInvitation.cs:89-93](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Domain/Invitations/OrganizationInvitation.cs#L89-L93) aplica a mesma restrição de mailbox canônico (usando apenas `System.Net.Mail` da BCL, preservando a pureza da camada `Domain`). |
| **M9-CR-I3** | **FECHADO** | [Program.cs:222, 294](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Api/Program.cs#L222) registra política `health-ready` (60 req/min por IP já validado por `ForwardedHeaders`) e aplica `.RequireRateLimiting("health-ready")` em `/health/ready`, mantendo `AllowAnonymous()` (allowlist M3 preservada) e o `ResponseWriter` mínimo padrão sem detalhes internos nem cache (`AllowCachingResponses = false`). |
| **M9-CR-I4** | **FECHADO** | [StorageEncryptionOptions.cs:25-26, 38-41, 47](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Storage/StorageEncryptionOptions.cs#L25-L47) rejeita fora de `Development`/`Testing` o `KeyId = "local-only"`, a chave `LocalOnlyKey` (via `CryptographicOperations.FixedTimeEquals`) e chaves constantes/baixa variedade (`Distinct().Count() < 8`) tanto na chave ativa quanto em `PreviousKeys`. |
| **M9-CR-I5** | **FECHADO** | [EmailSettings.cs:41, 74-75, 167](file:///mnt/c/dev/TalentFlow/src/TalentFlow.Infrastructure/Email/EmailSettings.cs#L41-L167) normaliza `Email:Smtp:Username`/`Password` com `IsNullOrWhiteSpace`, rejeita `@`, `\`, `*`, controles e whitespace no texto bruto de `Email:PublicBaseUrl` antes de `Uri.TryCreate`, e restringe `Email:Provider=Fake` estritamente a `Testing` (fechando também parte de `M9-CR-O5`). |

### Regressões e integridade dos testes
- **Locks, RBAC, kill-switch e exclusão do titular:** nenhuma nova regressão encontrada. A ordem global de locks (`Organizations` primeiro; `AspNetUsers FOR UPDATE` → `EmailConfirmationTokens` em `KillSwitchAsync` alinhado a `ConfirmAsync`; `PurgeAsync` em deletes individuais fora de transação) mantém zero ciclos.
- **Integridade dos testes:** `git diff 6c474a7..7adf754 -- tests` retornou **vazio** — nenhum teste existente nem da suíte `M9Round2` foi editado ou afrouxado.
- **Pendências remanescentes:** apenas os itens `OPTIONAL` (`M9-CR-O1`..`M9-CR-O6`, com `EmailSettings.cs:41` de `O5` já fechado) e os gates operacionais/Onda 3 fora deste diff listados acima.

