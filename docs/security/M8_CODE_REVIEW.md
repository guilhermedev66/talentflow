# M8 — Revisão independente de código de segurança (Analytics, Exclusão, Retenção, Admin & Storage)

**Escopo:** revisão independente somente leitura da implementação do M8 (`f0b3286..HEAD`, commit atual `bd7b889`, incluindo as correções dos findings adversariais `M8-ADV-001,004..009` e aceitação documentada de `M8-ADV-002/003`):
- **Analytics:** `AnalyticsPrivacy.cs`, `AnalyticsDtos.cs`, `AnalyticsRateLimiting.cs`, `AnalyticsController.cs`, `AnalyticsQueries.cs`.
- **Exclusão, Retenção & Manutenção:** `DataRequest.cs`, `ResumeFile.cs`, `Notifications.cs`, `DeletionMaintenanceQueries.cs`, `RetentionMaintenanceQueries.cs`, `DeletionExecutor.cs`, `RetentionPurger.cs`, `AncillaryRetentionService.cs`, `MaintenanceBackgroundServices.cs`, `CandidateDataRightsController.cs`, `CandidateResumesController.cs`, `RecruiterApplicationsController.cs`, `JobsController.cs`, `CandidateApplicationQueries.cs`, `InvitationService.cs`, `Dispatch.cs`, `ResumeScanService.cs`.
- **Storage criptografado:** `LocalFileStorage.cs`, `StorageEncryptionOptions.cs`, `Program.cs`.
- **Admin, Auditoria, Modelo & Arquitetura:** `OrganizationsController.cs`, `AuditEventsController.cs`, `AuditAllowlist.cs`, `AuditCursor.cs`, `AdminRateLimiting.cs`, `ApplicationDbContext.cs`, migrations `20261202074151_AddM8MaintenanceStorage.cs` e `20261202081650_AddM8AnalyticsIndexes.cs`, `LayerDependencyTests.cs`, `docs/SECURITY.md`.

Confrontado com `docs/M8_SPEC.md`, `docs/security/M8_DESIGN_REVIEW.md` (B1–B5, I1–I7, O1–O4), `docs/SECURITY.md` e `docs/QA_REPORT.md` (seção M8). Nenhum arquivo em `src/` foi alterado.

---

## Veredito e resumo por severidade

- **Veredito:** **NÃO PASS** até fechar **1 `BLOCKER`** e **4 `IMPORTANT`** abaixo (todos com evidência concreta `arquivo:linha` e testes de regressão determinísticos em `tests/TalentFlow.IntegrationTests/Adversarial/M8Round3/M8CodeReviewRegressionTests.cs`).
- **BLOCKER:** **1**
  - **B1:** `InvitationAcceptService.AcceptAsync` (`InvitationService.cs:98-100`) trava `AspNetUsers FOR SHARE` para parear com o kill-switch da exclusão, mas **omite `!user.IsActive`** — permitindo que uma conta desativada ou em exclusão pós-Fase 0 aceite convite e crie nova `Membership` ativa.
- **IMPORTANT:** **4**
  - **I1:** Invariante do último Admin ativo quebrada quando outro Admin possui `AspNetUsers.IsActive == false` — tanto em `OrganizationsController.ChangeRole`/`Remove` (`OrganizationsController.cs:98-100, 116-118`) quanto em `DeletionMaintenanceQueries.HasOtherActiveAdminAsync` (`DeletionMaintenanceQueries.cs:65-67`).
  - **I2:** Bypass de conflito de interesse em `GET /api/organizations/{orgId}/audit-events` (`AuditEventsController.cs:66-71`): o filtro anti-conflito exclui apenas `TargetType == "Application"`, vazando eventos allowlisted de `Evaluation`, `ApplicationNote` (inclusive notas privadas `Author`), `AssessmentAssignment` e `Interview` sobre a própria candidatura do Admin.
  - **I3:** `DeletionMaintenanceQueries.DisableParticipantSlotsAsync` (`DeletionMaintenanceQueries.cs:83-93`) cancela entrevistas abertas onde o usuário excluído era `Lead`, mas desativa apenas `InterviewSlots` do próprio usuário — deixando slots fantasmas `IsActive = true` para o candidato e o painel permanentemente (bloqueando reagendamento com `409 interview_conflict`).
  - **I4:** `DeletionExecutor` (`DeletionMaintenanceQueries.cs:22-36`) não possui varredura de poison-pill para pedidos `Executing` que atingiram `AttemptCount >= MaxAttempts` com lease expirada (`LockedUntil < now`) após crash na 5ª tentativa — ficando presos em `Executing` sem transicionar para `Failed`, sem `AuditEvent("candidate.deletion.execution_failed")` e sem `LogCritical`.
- **OPTIONAL:** **6** (`O1` auto-modificação de linhas em wCTE não-referenciada + risco de deadlock `40P01` multi-réplica em `DeleteExpiredRefreshTokensAsync`; `O2` amplificação 1:1 de `AuditEvents` em `ClearAuditEventIpsAsync`/`ClearRefreshTokenIpsAsync`; `O3` vazamento de `.tmp-*` em `OperationCanceledException` no `LocalFileStorage.SaveAsync`; `O4` ordem `InterviewSlots → Interviews` invertida em `DeactivateOrganizationAndCloseDataAsync:139-143`; `O5` `OrganizationId` inconsistente em `RecruiterApplicationsController.cs:169` e auditoria incondicional em `RetentionPurger.cs:50`; `O6` pequenas lacunas de consistência em `DeletionExecutor.cs:99`, `docs/SECURITY.md:181` e `AuditAllowlist.cs`).

---

## Matriz de aderência ao `M8_DESIGN_REVIEW.md` (B1–B5, I1–I7)

| Item | Status real em `src/` (`bd7b889`) | Evidência / Lacuna remanescente |
|---|---|---|
| **B1** (FKs `Restrict`, deleção em árvore, guards do `DbContext`, allowlist `IgnoreQueryFilters`) | **Atendido** | `DeletionMaintenanceQueries.DeleteApplicationTreeAsync:157-177` remove todos os filhos em ordem estrita de FK; `IgnoreQueryFilters` restrito às 8 classes da allowlist (`LayerDependencyTests.cs:69-83`); `ValidateTenantWrites` + `EnsureAssessmentImmutability` + `EnsureM7Guards` preservados para fluxos HTTP. |
| **B2** (Ordem de locks, `OrganizationsController.Create`, corrida `Cancel × Claim`, lease/checkpoint, `InvitationAccept`) | **Parcial (B1, I1, O4)** | `RetentionPurger` (`Organizations SHARE → Job SHARE → Application UPDATE SKIP LOCKED`), `CancelDeletion` state-conditioned (`CandidateDataRightsController.cs:118-120`), `IX_DataRequests_OnePendingDeletionPerUser` cobrindo `Pending|Executing|Failed`, `OrganizationsController.Create:36-37` checando `!creator.IsActive` e `DeletionExecutor` ordenando orgs OK. **Falha:** `InvitationService.cs:100` esquece `!user.IsActive` (**B1**); `HasOtherActiveAdminAsync:65-67` ignora `u.IsActive` (**I1**); `DeactivateOrganizationAndCloseDataAsync:139-143` inverte `InterviewSlots → Interviews` (**O4**). |
| **B3** (Protocolo 2 fases do binário, `PurgePending`/lease, `CandidateResumesController.Delete`, scanner) | **Atendido** | `LocalFileStorage.DeleteAsync:115-128` lança `StorageException` em erro real de I/O e é idempotente se ausente; `ResumeFile` tem `PurgeStatus`/`PurgeLeaseUntil` + query filter global; `CandidateResumesController.Delete:159-180` checa `HasAnyApplicationReferenceAsync` sob `FOR UPDATE` e grava `PurgePending` antes do `SaveChangesAsync`; `RetentionPurger` revalida sob `CandidateProfiles → ResumeFiles`; `ResumeScanService.cs:55-63` captura `StorageException` sem abortar o lote. |
| **B4** (AES-256-GCM + AAD, atomicidade, anti-downgrade, SHA-256 em downloads/scanner, fail-closed startup) | **Atendido (O3)** | `LocalFileStorage.cs:44-113, 138-142` autentica `AAD = header \|\| storageKey(RFC 4122)`, lê/autentica buffer completo (zero bytes parciais), rejeita plaintext legado/versão/chave desconhecida, grava em `.tmp-*` `0600` com `WriteThrough` + `File.Move(overwrite: false)`, rejeita symlinks. `CandidateResumesController.Download:121-135` e `ResumeScanService.cs:66-72` validam tamanho e SHA-256. `StorageEncryptionOptions.Load:11-39` falha fechado fora de Dev/Testing e suporta `PreviousKeys`. (Pequena lacuna de limpeza de `.tmp-*` em `OperationCanceledException` → **O3**.) |
| **B5** (Retenção de org desativada, `Closed → Archived`, `RefreshToken.ReplacedById`) | **Parcial (I1, O1)** | `JobsController.cs:194` filtra `a.RetainUntil == null` (preservando data original em `Closed → Archived`). `DeactivateOrganizationAndCloseDataAsync` fecha vagas com histórico, cancela assessments/entrevistas, revoga convites e define `RetainUntil`. **Lacunas:** org não é desativada se o único outro admin estiver `IsActive = false` (**I1**); `DeleteExpiredRefreshTokensAsync:93-104` usa wCTE não-referenciada modificando as mesmas linhas do `DELETE` (**O1**). |
| **I1** (Analytics: `COUNT(DISTINCT CandidateUserId) >= 5`, janelas UTC fechadas, supressão complementar, IDOR, conflito de interesse, `stage-times`) | **Atendido** | `AnalyticsQueries.cs` usa `RepeatableRead`, timeout 5s, teto `100_000` linhas (`AnalyticsTooLargeException → 503`), `COUNT(DISTINCT CandidateUserId)`, zero `IgnoreQueryFilters`, zero raw SQL. `Suppression.Apply` (`AnalyticsPrivacy.cs:50-74`) suprime `hiddenCount == 1 \|\| sum < k` (incluindo soma 0). Janelas UTC fechadas `[D-N, D)`. `StageDurationCalculator` calcula mediana em horas inteiras (sem `mean`). Membro-candidato recebe `404` em `funnel`/`stage-times` e auto-exclusão em `overview`/`interviews`. Rejeita query params extras com `400` (`O2`). Riscos residuais `M8-ADV-002/003` aceitos e documentados em `docs/SECURITY.md:230-236`. |
| **I2** (Escopo de expurgo: favoritos, preferências, convites todos status, entrevistador em org ativa, `Notification.TerminalAt`, `AuditEvent > 2 anos`) | **Parcial (I3)** | `JobFavorites`, `NotificationPreferences`, `Notifications`, `UserClaims/Logins/Tokens/Roles`, `OrganizationInvitations` (todos status + índice `NormalizedEmail`), `Notification.TerminalAt` + backfill na migration, `AuditEvent > 2 anos` e IP 90d/30d implementados. **Falha:** `DisableParticipantSlotsAsync:83-93` cancela entrevista do `Lead` sem desativar slots do candidato e do painel (**I3**). |
| **I3** (`GET /audit-events`: allowlist, sem IP, janela 90d, cursor assinado, `admin.audit.read`) | **Parcial (I2)** | `OrganizationRouteAdmin` (`404`), `AuditAllowlist`, zero `Ip` na resposta, janela ≤ 90d com offset explícito, cursor HMAC-SHA256 vinculado a `(orgId, from, to)` com chave derivada de `Jwt:SigningKey`, auditoria `admin.audit.read` sem cursor, índices `IX_AuditEvents_Organization_At_Id` e `IX_AuditEvents_IpRetention`. **Falha:** filtro anti-conflito de interesse em `AuditEventsController.cs:71` só cobre `TargetType == "Application"` (**I2**). |
| **I4** (`OrganizationsController`: `GET /members` ativo, `admin.member.*`, `membership-write` 20/60) | **Parcial (I1)** | `OrganizationRouteAdmin`, `u.IsActive` em `GET /members` (com timeout 5s e `Take(500)`), ações `admin.member.role_changed`/`admin.member.deactivated`, rate limits `members-read` e `membership-write`. **Falha:** `ChangeRole` e `Remove` não filtram `u.IsActive` ao proteger o último admin ativo (**I1**). |
| **I5** (Jobs desabilitados em `Testing`, `LastErrorCode` fechado, `Failed`, logs sem PII) | **Parcial (I4)** | `Program.cs:145-150` desabilita os 3 `HostedService`s em `Testing`; `LastErrorCode` fechado; todos os logs em `src/` auditados com zero PII/exceção/segredo. **Falha:** poison-pill pós-crash na 5ª tentativa fica preso em `Executing` (**I4**). |
| **I6** (Requisitos operacionais de chave/backup/rotação e bloqueadores até M9) | **Atendido** | Documentados explicitamente em `docs/SECURITY.md:211-216`. |
| **I7** (Rate limits por metadata + `GlobalLimiter`, `no-store`, timeouts, paginação) | **Atendido** | Todas as 5 novas políticas (`analytics-read`, `analytics-job`, `members-read`, `audit-read`, `membership-write`) selecionam por `EnableRateLimitingAttribute` metadata e estão encadeadas em `options.GlobalLimiter` (`Program.cs:221-228`). `Cache-Control: no-store` central em `Program.cs:248-251`. |

---

## Aspectos positivos verificados no M8

- **Isolamento de tenant e allowlist:** exatamente 8 classes usam `IgnoreQueryFilters` (`DeletionMaintenanceQueries` e `RetentionMaintenanceQueries` adicionadas de forma limpa e validadas por `LayerDependencyTests.cs:69-83`); `AnalyticsQueries` não usa `IgnoreQueryFilters` nem SQL bruto; nenhum novo endpoint anônimo foi introduzido.
- **Criptografia de storage (B4):** `LocalFileStorage` implementa AES-256-GCM com `AAD = header || storageKey(RFC 4122)`, descriptografia integral autenticada antes de expor `MemoryStream`, anti-downgrade (rejeita plaintext legado), escrita atômica via `.tmp-*` `0600` + `WriteThrough` + `File.Move(overwrite: false)`, bloqueio de symlinks, e `StorageEncryptionOptions.Load` fail-closed fora de `Development`/`Testing`. `CandidateResumesController.Download` e `ResumeScanService` validam tamanho e SHA-256.
- **Protocolo 2 fases de binário e retenção de currículos (B3):** `LocalFileStorage.DeleteAsync` propaga `StorageException` em falhas reais de I/O, `CandidateResumesController.Delete` persiste `PurgePending` antes do `SaveChangesAsync` sob `CandidateProfiles → ResumeFiles FOR UPDATE` e checa `HasAnyApplicationReferenceAsync` (incluindo candidaturas expiradas não purgadas), e currículos ativos não-correntes nunca são purgados pela retenção de candidaturas.
- **Analytics e `AuditCursor`:** janelas fechadas UTC `[D-N, D)`, `COUNT(DISTINCT CandidateUserId) >= 5`, mediana inteira em `stage-times` (sem `mean`), supressão complementar fechando soma 0 (`M8-ADV-001`), cursor HMAC-SHA256 com `FixedTimeEquals` vinculado a `(orgId, from, to)`, e guarda de imutabilidade de `AuditEvent` no `ApplicationDbContext.ValidateTenantWrites:608-609` (`O4`).
- **Logs limpos e rate limiting:** auditoria completa de todas as chamadas `Log*` em `src/` confirma zero PII, zero `ex.Message`, zero stack traces e zero caminhos de disco; todos os 5 rate limits novos do M8 usam seleção por metadata e estão encadeados em `options.GlobalLimiter`.

---

## BLOCKER

### B1 — `InvitationAcceptService.AcceptAsync` omite `!user.IsActive`, quebrando o kill-switch da exclusão e permitindo nova `Membership` ativa para conta inativa/em exclusão

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/InvitationService.cs:96-105`:
  ```csharp
  // Pair with the deletion kill-switch: after Organization -> User FOR SHARE, either acceptance commits before deletion
  // enumerates memberships, or it observes the already inactive account and cannot create a new membership.
  var user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\"={userId} FOR SHARE")
      .AsNoTracking().FirstOrDefaultAsync(ct);
  if (user is null || user.NormalizedEmail != invitation.NormalizedEmail) return false;
  ...
  var membership = new Membership(userId, invitation.OrganizationId, invitation.Role, now);
  db.Memberships.Add(membership);
  ```
- Confronto com `src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs:44-54` (`KillSwitchAsync`): a Fase 0 seta `IsActive = false`, `SecurityStamp = ...` e `DisplayName = "Deleted User"`, mas **preserva `NormalizedEmail` intacto** até a Fase 4 (`AnonymizeAccountAsync:222-233`), depois de `organization_cleanup`, `application_cleanup`, `resume_cleanup` e `profile_cleanup`.
- Confronto com `docs/SECURITY.md:205`: afirma que *"invitation acceptance shares the user lock while writing membership"*, porém a guarda `user.IsActive` nunca foi escrita na linha 100.

**Impacto:**
Qualquer chamada a `InvitationAcceptService.AcceptAsync` para uma conta com `IsActive == false` — incluindo uma requisição `POST /api/invitations/accept` em voo que passou `OnTokenValidated` milissegundos antes de `KillSwitchAsync` commitar — adquire `AspNetUsers FOR SHARE`, lê `user.IsActive == false`, **não rejeita** a conta inativa (pois `NormalizedEmail` ainda bate) e grava uma nova `Membership` ativa (`RemovedAt == null`) marcando o convite como `Accepted`. Se essa gravação ocorrer após a Fase 1 (`organization_cleanup`) do `DeletionExecutor`, a conta conclui a exclusão anonimizada preservando uma `Membership` ativa permanente na organização.

**Correção recomendada:**
Em `src/TalentFlow.Infrastructure/Services/InvitationService.cs:100`:
```csharp
if (user is null || !user.IsActive || user.NormalizedEmail != invitation.NormalizedEmail) return false;
```

**Teste de regressão:**
`tests/TalentFlow.IntegrationTests/Adversarial/M8Round3/M8CodeReviewRegressionTests.cs` → `B1_InvitationAccept_must_reject_inactive_or_killswitched_user_and_never_create_membership`.

---

## IMPORTANT

### I1 — Invariante do último Admin ativo quebrada quando outro Admin possui `AspNetUsers.IsActive == false` (`OrganizationsController` e `DeletionMaintenanceQueries`)

**Evidência:**
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:98-100` (`ChangeRole`):
  ```csharp
  if (target.Role == OrganizationRole.OrganizationAdmin && role != OrganizationRole.OrganizationAdmin &&
      await db.Memberships.CountAsync(m => m.OrganizationId == orgId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct) <= 1)
      return Problem(statusCode: 409, title: "The last organization admin cannot be demoted.");
  ```
- `src/TalentFlow.Api/Controllers/OrganizationsController.cs:116-118` (`Remove`):
  ```csharp
  if (target.Role == OrganizationRole.OrganizationAdmin &&
      await db.Memberships.CountAsync(m => m.OrganizationId == orgId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct) <= 1)
      return Problem(statusCode: 409, title: "The last organization admin cannot be removed.");
  ```
- Contraste com `OrganizationsController.cs:80-82` (`Members`), que filtra explicitamente `join u in users.Users on m.UserId equals u.Id where m.OrganizationId == orgId && m.RemovedAt == null && u.IsActive`.
- `src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs:65-67` (`HasOtherActiveAdminAsync`):
  ```csharp
  public async Task<bool> HasOtherActiveAdminAsync(Guid orgId, Guid excludedUserId, CancellationToken ct) =>
      await db.Memberships.IgnoreQueryFilters().AnyAsync(m => m.OrganizationId == orgId && m.UserId != excludedUserId
          && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct);
  ```

**Impacto:**
1. Em uma organização com Admin A (`IsActive = true`) e Admin B (`IsActive = false` — ex.: conta desativada ou já na Fase 0 `KillSwitch` do `DeletionExecutor`), `GET /members` lista apenas 1 admin ativo (A), mas `PATCH /members/{adminA}` (rebaixar para `Recruiter`) e `DELETE /members/{adminA}` contam o `Membership` de B (`count = 2 > 1`) e retornam `200`/`204`, deixando a organização `IsActive = true` com **zero admins ativos** capazes de autenticar ou gerenciá-la.
2. No `DeletionExecutor`, se Admin A for excluído enquanto Admin B já está `IsActive = false` (desativado ou na Fase 0 concorrente/em retry antes da Fase 1), `HasOtherActiveAdminAsync` retorna `true`, pulando `DeactivateOrganizationAndCloseDataAsync` e deixando a organização ativa órfã com vagas `Published` e `Applications.RetainUntil = NULL` indefinidamente (reabrindo B2/B5).

**Correção recomendada:**
Fazer `join` com `db.Users` exigindo `u.IsActive` nos três pontos:
- `OrganizationsController.ChangeRole:99` e `Remove:117`: contar `(from m in db.Memberships join u in db.Users on m.UserId equals u.Id where m.OrganizationId == orgId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin && u.IsActive select m.Id).CountAsync(ct) <= 1`.
- `DeletionMaintenanceQueries.HasOtherActiveAdminAsync:65-67`: `(from m in db.Memberships.IgnoreQueryFilters() join u in db.Users on m.UserId equals u.Id where m.OrganizationId == orgId && m.UserId != excludedUserId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin && u.IsActive select m.Id).AnyAsync(ct)`.

**Testes de regressão:**
- `I1a_OrganizationsController_must_reject_demoting_or_removing_last_active_admin_when_other_admin_user_is_inactive`
- `I1b_DeletionExecutor_must_deactivate_org_when_only_other_admin_user_is_inactive`

---

### I2 — Bypass de conflito de interesse em `GET /api/organizations/{orgId}/audit-events`: Admin-candidato vê avaliações, notas privadas, entrevistas e leituras de assessment sobre a própria candidatura

**Evidência:**
- `src/TalentFlow.Api/Controllers/AuditEventsController.cs:66-71`:
  ```csharp
  // An admin who also has an application in this organization never reads events about their own application.
  var ownApplications = (await db.Applications.AsNoTracking().Where(a => a.OrganizationId == orgId && a.CandidateUserId == actor)
      .Select(a => a.Id).ToListAsync(ct)).Select(id => id.ToString()).ToList();

  var query = db.AuditEvents.AsNoTracking().Where(e => e.OrganizationId == orgId && allowed.Contains(e.Action) && e.At >= from && e.At <= to);
  if (ownApplications.Count > 0) query = query.Where(e => !(e.TargetType == "Application" && e.TargetId != null && ownApplications.Contains(e.TargetId)));
  ```
- Entretanto, `src/TalentFlow.Api/Admin/AuditAllowlist.cs:14, 17-18` inclui ações sobre entidades filhas da candidatura cujos `TargetType` gravados no banco **não** são `"Application"`:
  - `evaluation.created`, `evaluation.updated` → `TargetType = "Evaluation"`, `TargetId = evaluation.Id` (`src/TalentFlow.Api/Controllers/EvaluationsController.cs:145, 186`).
  - `note.created`, `note.updated`, `note.deleted` → `TargetType = "ApplicationNote"`, `TargetId = note.Id` (`src/TalentFlow.Api/Controllers/ApplicationNotesController.cs:56, 83, 109`).
  - `assessment.assigned`, `assessment.cancelled`, `assessment.answers.read` → `TargetType = "AssessmentAssignment"`, `TargetId = assignment.Id` (`src/TalentFlow.Infrastructure/Services/AssessmentAssignmentService.cs:87, 110`; `src/TalentFlow.Api/Controllers/ApplicationAssessmentsController.cs:96`).
  - `interview.created`, `interview.rescheduled` → `TargetType = "Interview"`, `TargetId = interview.Id` (`src/TalentFlow.Infrastructure/Services/InterviewService.cs:87, 127`).

**Impacto:**
Um `OrganizationAdmin` que possui candidatura na organização (cenário explicitamente protegido contra conflito de interesse em M4/M5/M6/M7 e M8 Analytics) consulta `GET /api/organizations/{orgId}/audit-events` e vê quem (`ActorUserId`), quando e quantas vezes avaliou sua candidatura, escreveu/editou/apagou notas internas (inclusive notas privadas `NoteVisibility.Author`), agendou/reagendou entrevistas ou leu suas respostas de assessment — anulando a proteção pretendida em `AuditEventsController.cs:66-71`.

**Correção recomendada:**
Quando `ownAppIds.Count > 0`, consultar também os IDs das entidades filhas pertencentes às candidaturas próprias (`Evaluations`, `ApplicationNotes`, `AssessmentAssignments`, `Interviews` onde `OrganizationId == orgId && ownAppIds.Contains(x.ApplicationId)`) e excluir os pares correspondentes `("Evaluation", ownEvalIds)`, `("ApplicationNote", ownNoteIds)`, `("AssessmentAssignment", ownAssignmentIds)` e `("Interview", ownInterviewIds)` além de `("Application", ownAppIdStrings)`. Adicionalmente, como `ApplicationNotesController.Delete` remove fisicamente a linha da nota (impedindo resolver `ApplicationId` depois para `note.deleted`), considerar ocultar `note.deleted` quando o ator tiver candidatura na organização ou gravar referência segura que permita filtrar notas deletadas da própria candidatura.

**Teste de regressão:**
`I2_AuditEvents_must_hide_evaluations_notes_interviews_and_assessments_about_admin_own_application`.

---

### I3 — `DeletionMaintenanceQueries.DisableParticipantSlotsAsync` cancela entrevistas do `Lead` excluído mas deixa `InterviewSlots` do candidato e do painel com `IsActive = true` permanentemente

**Evidência:**
- `src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs:83-93`:
  ```csharp
  public async Task DisableParticipantSlotsAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
  {
      var leadInterviewIds = db.InterviewParticipants.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Role == ParticipantRole.Lead)
          .Select(p => p.InterviewId);
      await db.Interviews.IgnoreQueryFilters().Where(i => leadInterviewIds.Contains(i.Id)
              && (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed))
          .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InterviewStatus.Cancelled).SetProperty(i => i.CancelledAt, now)
              .SetProperty(i => i.UpdatedAt, now), ct);
      await db.InterviewSlots.IgnoreQueryFilters().Where(s => s.UserId == userId && s.IsActive)
          .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
  }
  ```

**Impacto:**
Quando um entrevistador `Lead` tem sua conta excluída em uma organização que permanece ativa (`IsActive = true`), as entrevistas abertas em que ele era `Lead` são corretamente canceladas (`Status = Cancelled`), mas a linha 91 desativa apenas os slots com `s.UserId == userId`. Os `InterviewSlots` do **candidato** e dos entrevistadores **`Panel`** ligados àquela entrevista cancelada ficam com `IsActive = true` para sempre. Como a entrevista já está no estado terminal `Cancelled` (recusando novo `cancel`/`complete`), e `InterviewSlots` impõe a exclusion constraint GiST (`EXCLUDE USING gist ("OrganizationId" WITH =, "UserId" WITH =, tstzrange("StartsAt","EndsAt",'[)') WITH &&) WHERE ("IsActive")`), nenhum recrutador consegue agendar uma entrevista substituta para o candidato ou para o painel naquele horário (`409 interview_conflict` permanente).

**Correção recomendada:**
Em transação curta, materializar os `Id`s das entrevistas efetivamente canceladas (`RETURNING "Id"` ou consulta prévia das entrevistas abertas com `Lead == userId`) e desativar `InterviewSlots` onde `s.IsActive && (s.UserId == userId || cancelledInterviewIds.Contains(s.InterviewId))`.

**Teste de regressão:**
`I3_DeletionExecutor_cancelling_Lead_interview_must_release_candidate_and_panel_slots_for_rebooking`.

---

### I4 — `DeletionExecutor` não marca como `Failed` pedidos poison-pill (`Executing`, `AttemptCount >= MaxAttempts`, lease expirada) após crash na 5ª tentativa

**Evidência:**
- `src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs:22-36`:
  ```sql
  SELECT "Id" FROM "DataRequests"
  WHERE "Type" = 'Deletion' AND "AttemptCount" < {maxAttempts}
    AND (("Status" = 'Pending' AND "ScheduledFor" <= {now})
      OR ("Status" = 'Executing' AND ("LockedUntil" IS NULL OR "LockedUntil" < {now}) AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {now})))
  ```
- Contraste com `src/TalentFlow.Infrastructure/Notifications/Dispatch.cs:108-112` (correção de M7 I6), que possui varredura explícita antes do claim para marcar como `Dead` linhas `Processing` com `LockedUntil < now` e `Attempts >= max`.

**Impacto:**
Se o processo sofrer crash abrupto (OOM/SIGKILL/restart) durante a 5ª tentativa (`AttemptCount == 5`, `Status == Executing`, `LockedUntil == T + 5m`) antes de executar o bloco `catch` de `DeletionExecutor.cs:145-169`, quando o lease expirar o `ClaimAsync` ignora o registro (`AttemptCount < 5` é falso). O pedido fica eternamente em `Status = Executing` sem jamais transicionar para `Failed`, sem preencher `LastErrorCode`, sem gravar `AuditEvent("candidate.deletion.execution_failed")` e sem emitir `LogCritical` para alerta operacional (lacuna de I5).

**Correção recomendada:**
No início de `DeletionExecutor.RunOnceAsync` (antes de `ClaimAsync`), executar uma varredura state-conditioned para marcar `Status = 'Failed'`, `LockedUntil = NULL`, `NextAttemptAt = NULL`, `LastErrorCode = COALESCE("LastErrorCode", 'unexpected_error')` onde `"Type" = 'Deletion' AND "Status" = 'Executing' AND "LockedUntil" < {now} AND "AttemptCount" >= {maxAttempts}`, retornando `(Id, UserId)` para gravar `AuditEvent("candidate.deletion.execution_failed")` e emitir `LogCritical`.

**Teste de regressão:**
`I4_DeletionExecutor_must_mark_expired_lease_at_max_attempts_as_Failed_and_audit`.

---

## OPTIONAL

- **O1 — `RetentionMaintenanceQueries.DeleteExpiredRefreshTokensAsync:93-104` (auto-modificação em wCTE não-referenciada + risco de deadlock `40P01` entre réplicas):**
  A CTE `unlinked` atualiza `r."Id" IN (SELECT "Id" FROM due)` — as mesmas linhas que o `DELETE` externo remove — e não é referenciada na query principal. A documentação oficial do PostgreSQL (§7.8.2) define explicitamente modificar a mesma linha duas vezes numa única instrução com `WITH` como não suportado/imprevisível (hoje só funciona por acaso pela ordem interna do `ExecutorFinish`). Além disso, sob múltiplas réplicas concorrentes do `AncillaryRetentionService`, `SKIP LOCKED` pode dividir uma mesma cadeia `T0→T1→T2→T3` entre dois workers e gerar deadlock (`40P01`) quando `unlinked` tentar atualizar predecessores travados pelo outro worker. Recomenda-se reivindicar por `FamilyId` expirado ou executar `UPDATE` (apenas predecessores `ReplacedById`) + `DELETE` em duas instruções separadas dentro de transação curta.
- **O2 — Amplificação 1:1 de `AuditEvents` em `ClearAuditEventIpsAsync` / `ClearRefreshTokenIpsAsync` (`RetentionMaintenanceQueries.cs:69-91`):**
  Cada linha de `AuditEvent` ou `RefreshToken` cujo IP é limpo gera uma nova linha `retention.ip.cleared` em `AuditEvents`, dobrando o tamanho da tabela de auditoria e gerando um evento por rotação de refresh token. Preferir um único `AuditEvent` sumarizado por lote/execução quando houver linhas alteradas.
- **O3 — `LocalFileStorage.SaveAsync:58-73` não remove `.tmp-*` em `OperationCanceledException`:**
  O `catch` cobre `StorageException`, `IOException`, `UnauthorizedAccessException` e `CryptographicException`, mas se o `CancellationToken` cancelar durante `WriteAsync`/`FlushAsync`, o arquivo temporário `.tmp-*` permanece no diretório. Adicionar `catch { TryDeleteTemp(temp); throw; }` como fallback final.
- **O4 — Ordem `InterviewSlots → Interviews` invertida em `DeletionMaintenanceQueries.DeactivateOrganizationAndCloseDataAsync:139-143`:**
  Linhas 139–140 desativam `InterviewSlots` antes de as linhas 141–143 cancelarem `Interviews`, invertendo a ordem global documentada `Interview → InterviewSlot` (com potencial contenção contra `Cancel`/`Complete`/`CandidateInterviewService.Respond`, que não travam `Organizations`). Basta inverter a ordem das duas instruções.
- **O5 — Consistência menor de auditoria (`RecruiterApplicationsController.cs:169` e `RetentionPurger.cs:46-52`):**
  `RecruiterApplicationsController.cs:169` grava `OrganizationId = orgId` em `storage.key_or_format_error` (não vaza em `/audit-events` porque não está em `AuditAllowlist`, mas diverge de `null` usado em `CandidateResumesController.cs:138` e `ResumeScanService.cs:60`). E em `RetentionPurger.cs:46-52`, caso `HasAnyApplicationReferenceAsync` retornasse `true`, ainda emitiria `retention.resume.purged` e incrementaria `removed++`; condicionar auditoria/contador ao retorno efetivo de `CompleteResumePurgeAsync`.
- **O6 — Higiene de documentação e contratos menores:**
  (a) `DeletionExecutor.cs:99` usa `now` inicial em vez de `time.GetUtcNow() + Lease` (ao contrário da linha 122);
  (b) `docs/SECURITY.md:181` lista apenas `AuthService` e `OrganizationsController.Create` como travadores de `AspNetUsers`, omitindo `InvitationAcceptService` (`FOR SHARE`, citado apenas na linha 205);
  (c) `AuditAllowlist.cs:9-19` omite ações organizacionais de lifecycle como `job.*`, `interview.cancelled|completed` e `assessment.version.published|retired` (fail-closed seguro, mas vale confirmar se é intencional na documentação do contrato).

---

## Reverificação final

**Escopo verificado:** `git diff bd7b889..3c0f23e -- src tests` (commit de correção `3c0f23e` sobre a suíte de regressão `ec6dc68`). Nenhum arquivo em `src/` ou `tests/` foi alterado nesta etapa.

### Veredito final
- **Veredito:** **PASS — `0 BLOCKER` / `0 IMPORTANT`**.
- **Integridade dos testes:** `git diff ec6dc68..3c0f23e -- tests` está **vazio** — nenhum teste de `M8Round3` (nem de `M8`/`M8Round2`/M1–M7) foi alterado ou afrouxado.

### Confirmação item a item (B1, I1–I4 e opcionais fechados)

| Finding | Status | Evidência no commit `3c0f23e` | Avaliação de regressões / locks / RBAC / auditoria |
|---|---|---|---|
| **B1** | **Fechado** | `InvitationService.cs:100`: `if (user is null \|\| !user.IsActive \|\| user.NormalizedEmail != invitation.NormalizedEmail) return false;` sob `AspNetUsers FOR SHARE`. | Fecha a corrida com a Fase 0 (`KillSwitchAsync`, `AspNetUsers FOR UPDATE`) sem criar ciclo de lock (`Organizations FOR UPDATE → OrganizationInvitations FOR UPDATE → AspNetUsers FOR SHARE` não colide com `AuthService`, `OrganizationsController.Create` nem `KillSwitchAsync`). |
| **I1** | **Fechado** | `OrganizationsController.cs:98-102` (`ChangeRole`), `:119-123` (`Remove`) e `DeletionMaintenanceQueries.cs:81-86` (`HasOtherActiveAdminAsync`) agora fazem `join` com `db.Users` exigindo `u.IsActive`. | Protege a invariante de último Admin ativo em ambos os fluxos (API admin e `DeletionExecutor`) sob `Organizations FOR UPDATE`. Falha fechada em todos os casos (ver observação opcional `R1` abaixo). |
| **I2** | **Fechado** | `AuditEventsController.cs:67-93`: coleta IDs de `Applications`, `Evaluations`, `ApplicationNotes`, `AssessmentAssignments` e `Interviews` do ator na organização e exclui todos os pares `(TargetType, TargetId)` correspondentes, além de suprimir `note.deleted` para admins com candidatura própria. | Bloqueia o vazamento de avaliações, notas (inclusive `Author`), assessments e entrevistas sobre a própria candidatura sem introduzir `IgnoreQueryFilters` nem vazamento de IP/cursor (ver observação opcional `R2` abaixo). |
| **I3** | **Fechado** | `DeletionMaintenanceQueries.cs:132-151` (`DisableParticipantSlotsAsync`): materializa `leadInterviewIds` abertas, cancela em `Interviews`, re-seleciona `cancelledInterviewIds` (`Status == Cancelled`) e desativa `InterviewSlots` onde `s.IsActive && (s.UserId == userId \|\| cancelledInterviewIds.Contains(s.InterviewId))`. | Libera slots do `Lead`, do candidato e dos entrevistadores `Panel` (permitindo reagendamento imediato no mesmo horário), preservando entrevistas onde o usuário excluído era apenas `Panel` (ver observação opcional `R3` abaixo). |
| **I4** | **Fechado** | `DeletionMaintenanceQueries.cs:95-111` (`FailExpiredPoisonPillsAsync`, com `FOR UPDATE SKIP LOCKED` + `LIMIT batch`) + `DeletionExecutor.cs:24-35` (transação atômica marcando `Failed`, `LockedUntil = NULL`, `NextAttemptAt = NULL`, `LastErrorCode = COALESCE(..., 'unexpected_error')`, gravando `AuditEvent("candidate.deletion.execution_failed", OrganizationId: null)` e emitindo `LogCritical` apenas com `RequestId`). | Seguro sob múltiplas réplicas (`SKIP LOCKED`), atômico entre transição e auditoria, zero PII em logs/auditoria e sem impacto sobre `ClaimAsync`. |
| **O3 / O4 / O5 / O6a** | **Fechados (bônus)** | `LocalFileStorage.cs:74` (`catch { TryDeleteTemp(temp); throw; }`); `DeletionMaintenanceQueries.cs:159-163` (`Interviews` antes de `InterviewSlots`); `RecruiterApplicationsController.cs:169` (`OrganizationId: null`); `RetentionMaintenanceQueries.cs:176-183` + `RetentionPurger.cs:44-50` (`CompleteResumePurgeAsync` retornando `bool` antes de auditar/contar); `DeletionExecutor.cs:108` (`time.GetUtcNow() + Lease`). | Zero regressões; melhora consistência de locks, limpeza de temporários e auditoria. |

### Observações opcionais remanescentes (não bloqueantes)

- **R1 (`OrganizationsController.cs:98-102, 119-123` — edge case funcional fail-closed):** a condição `CountAsync(... && u.IsActive) <= 1` também retorna `409` caso o único Admin ativo tente remover/rebaixar a membership residual de um *outro* Admin cujo usuário já esteja `IsActive == false`. A invariante de segurança nunca é violada (falha fechada); trocar por `!AnyAsync(... && m.Id != target.Id && u.IsActive)` mantém a mesma proteção e permite limpar a membership do admin inativo.
- **R2 (`AuditEventsController.cs:67-93` — histórico de `note.created`/`note.updated` de nota posteriormente deletada):** `note.deleted` é suprimido para admins com candidatura própria, mas como `ApplicationNotesController.Delete` apaga fisicamente a linha da nota, eventos históricos `note.created`/`note.updated` de uma nota deletada não aparecem em `ownNoteTargets` (embora sem texto e sem vínculo resolvível à candidatura). Para fechamento estrito, filtrar `TargetType == "ApplicationNote"` exigindo existência da nota em outra candidatura da organização.
- **R3 (`DeletionMaintenanceQueries.DisableParticipantSlotsAsync:132-151` — atomicidade pós-crash):** o método roda fora de transação; um crash abrupto exatamente entre o `UPDATE Interviews` (linha 140) e o `UPDATE InterviewSlots` (linha 148) faria o retry não reencontrar a entrevista já `Cancelled` em `leadInterviewIds`. Envolver os dois `UPDATE`s em uma transação curta fecha essa janela de crash.
- **Permanecem como `OPTIONAL` da revisão anterior:** `O1` (wCTE não-referenciada em `DeleteExpiredRefreshTokensAsync`), `O2` (amplificação 1:1 de `retention.ip.cleared`) e `O6b/c` (`SECURITY.md:181` e escopo da `AuditAllowlist`).

