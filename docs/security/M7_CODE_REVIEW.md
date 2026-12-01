# M7 — Revisão geral de código de segurança (Interviews, Notifications & Invitations)

**Escopo:** revisão geral somente leitura da implementação do M7 (commit `06e7b5c`):
- **Controllers e startup:** `InterviewsController`, `InterviewersController`, `CandidateInterviewsController`, `InvitationsController`, `InvitationAcceptController`, `NotificationsController`, `CandidateDataRightsController` (diff), `OrganizationsController` (diff), `Program.cs` (diff).
- **Serviços e lifecycle:** `InterviewService`, `InterviewLifecycle`, `CandidateInterviewService`, `InvitationService`, `InvitationAcceptService`, `NotificationInboxService`, `NotificationOutbox`, `PipelineService` (diff), `ApplicationService` (diff), `AssessmentAssignmentService` (diff), `JobStageService` (diff).
- **Domínio:** `Interviews.cs` (`MeetingUrlRules`, `Interview`, `InterviewParticipant`, `InterviewSlot`), `OrganizationInvitation.cs`, `Notifications.cs`, `TextRules.cs` (diff).
- **Persistência, worker e migration:** `ApplicationDbContext.cs` (`EnsureM7Guards` e modelo M7), `CandidateInterviewQueries.cs`, `InvitationAcceptQueries.cs`, `Dispatch.cs` (`NotificationDispatcher`, `NotificationDispatchService`, `InvitationRegistration`), `Delivery.cs` e migration `20261201163739_AddInterviewsNotificationsInvitationsM7.cs`.

Confrontado com `docs/M7_SPEC.md` (seção vinculante), `docs/security/M7_DESIGN_REVIEW.md`, `docs/SECURITY.md`, `docs/DOMAIN_RULES.md`, `docs/API_CONTRACTS.md` e os resultados da suíte independente `Adversarial/M7` (`27 passed, 4 failed` em `docs/QA_REPORT.md` seção M7). Nenhum arquivo em `src/` foi alterado.

---

## Veredito e resumo por severidade

- **Veredito:** **NÃO PASS** até fechar os **6 `IMPORTANT`** abaixo (4 já provados empiricamente pela suíte `Adversarial/M7` como `M7-ADV-001..004` + 2 encontrados na leitura de código `I5` e `I6`).
- **BLOCKER:** **0**
- **IMPORTANT:** **6**
  - **I1 (`M7-ADV-001`):** `MeetingUrlRules.Validate` aceita `https://@meet.example.com/room` (`UserInfo` vazio com `@` na autoridade).
  - **I2 (`M7-ADV-002`):** `InterviewService.RescheduleAsync` chama `inputFactory()` antes de verificar estado terminal (`Cancelled`/`Completed`) e `MaxReschedules`, violando a ordem `404 → 428/412 → 409 → 400`.
  - **I3 (`M7-ADV-003`):** `InterviewService.RescheduleAsync` revalida apenas `Memberships.RemovedAt == null`, permitindo reagendar com participante desativado (`AspNetUsers.IsActive == false`).
  - **I4 (`M7-ADV-004`):** `PUT /api/notifications/preferences` estoura **`500 Internal Server Error`** ao enviar `NotificationType` duplicado na mesma requisição (e em corrida de dois `PUT`s simultâneos sem linha prévia).
  - **I5:** `InterviewsController.List` e `Get` não verificam `HasConflictOfInterestAsync`: um membro que é **candidato concorrente na mesma vaga** consegue ler `GET .../interviews` de seus concorrentes (`200 OK`) e obter o `MeetingUrl` ao vivo da entrevista deles.
  - **I6:** `NotificationDispatcher.DispatchOnceAsync` re-reivindica linhas `Processing` com lease expirada sem checar `"Attempts" < 5`, permitindo ultrapassar `MaxAttempts = 5` (nunca marcando `Dead` se o worker cair na 5ª tentativa).
- **OPTIONAL:** **5** (`O1` N+1 em `InterviewsController.List` e `CandidateInterviewQueries.ListOwnAsync`; `O2` ausência de `[RequestSizeLimit]` nas rotas de escrita de entrevistas e convites; `O3` `InterviewsController.ViewAsync` devolvendo `MeetingUrl`/`Location` em entrevistas encerradas e `CompleteAsync` sem checar `job.Status == Archived`; `O4` `InvitationService.CreateAsync` validando `role` antes do lock + fronteira `<` vs `<=` em `ExpiresAt`; `O5` `RescheduleAsync` não revalidando `HasConflictOfInterest` dos participantes).

---

## Aspectos positivos verificados no M7

- **Tenant, allowlist e `no-store`:** exatamente 6 classes na allowlist de `IgnoreQueryFilters` (`CandidateInterviewQueries`, `InvitationAcceptQueries` adicionadas com projeções seguras e sem confiar em `OrganizationId` do cliente); `AllowAnonymous` inalterada; `Program.cs:231-235` injeta `Cache-Control: no-store` centralmente em `/api/invitations` e `/api/notifications`.
- **Convites:** `POST /api/organizations/{id}/members` removido; apenas `Recruiter` convidável; 256 bits via `RandomNumberGenerator`, só `SHA-256` em banco (`EnsureM7Guards` bloqueia mutação de `TokenHash`/`Email` e delete); zero enumeração; `404 invitation_invalid` uniforme; fail-closed em `Production` se `Invitations:Enabled=true`; teto de 100 pendentes exato sob `Organizations FOR UPDATE`.
- **Conflito de horário e locks:** tabela `InterviewSlots` com `btree_gist` e `EXCLUDE USING gist ("OrganizationId" WITH =, "UserId" WITH =, tstzrange("StartsAt", "EndsAt", '[)') WITH &&) WHERE ("IsActive")`, escopada por organização (zero oráculo cross-org), SQLSTATE `23P01 → 409 interview_conflict`, slots liberados na mesma transação em todos os encerramentos (`Cancel`, `Decline`, `Complete`, `Reject`, `Withdraw`, `Hire`). Ordem global respeitada em todos os fluxos (`Organizations FOR SHARE` em `Create`/`Reschedule` fechando o TOCTOU com `OrganizationsController.Remove`; `advisory(user) → Job FOR SHARE → Application FOR UPDATE → Interview FOR UPDATE` em `Confirm`/`Decline`).
- **Outbox e privacidade:** `Notification` grava apenas IDs/códigos (validados por allowlist de chaves e caracteres ASCII no domínio), etapa `VisibleToCandidate = false` suprimida em `PipelineService`, `Sent` protegido por `EnsureM7Guards`, `SKIP LOCKED` sem duplicidade entre workers concorrentes, `CandidateInterview` oculta `LeadDisplayName`/`MeetingUrl`/`Location` fora de `Proposed|Confirmed`, export LGPD inclui entrevistas sem link/local/participantes, e todas as 8 novas políticas de rate limit operam por metadata com teto por IP encadeado.

---

## IMPORTANT

### I1 (`M7-ADV-001`) — `MeetingUrlRules.Validate` aceita `@` na autoridade com `UserInfo` vazio

**Evidência:**
- `src/TalentFlow.Domain/Interviews/Interviews.cs:48`:
  ```csharp
  if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
      || uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort ...)
  ```
- Provado em `M7ScheduleMeetingUrlPrivacyAndClockTests.MeetingUrl_with_empty_userinfo_at_sign_must_be_rejected_with_400`: `"https://@meet.example.com/room"` retornou **`201 Created`**.

**Impacto:**
Em .NET, `new Uri("https://@meet.example.com/room").UserInfo` é `""`, permitindo que `@` permaneça na autoridade da URL armazenada e devolvida ao candidato (vetor clássico de confusão de parser de URL / phishing entre clientes distintos).

**Correção sugerida:**
Extrair a autoridade bruta entre `"https://"` e o primeiro `'/'`, `'?'` ou `'#'` e rejeitar se contiver `'@'` (além de manter `!string.IsNullOrEmpty(uri.UserInfo)`).

**Teste de regressão:** `M7ScheduleMeetingUrlPrivacyAndClockTests.MeetingUrl_with_empty_userinfo_at_sign_must_be_rejected_with_400` (`https://@meet.example.com/room` → `400`).

---

### I2 (`M7-ADV-002`) — Ordem `404 → 428/412 → 409 → 400` violada em `InterviewService.RescheduleAsync`

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/InterviewService.cs:109-111`:
  ```csharp
  var input = inputFactory();
  try { interview.Reschedule(input.StartsAt, input.DurationMinutes, input.Mode, input.Location, input.MeetingUrl, now); }
  catch (InterviewStateException e) { return Conflict(e.Code); }
  ```
- Provado em `M7ScheduleMeetingUrlPrivacyAndClockTests.Reschedule_on_cancelled_interview_with_malformed_body_must_return_409_before_400`: em entrevista `Cancelled` com `If-Match` válido e corpo inválido (`mode: "NotAMode"`), retornou **`400 BadRequest`** em vez de **`409 invalid_transition`**.

**Impacto:**
Descumpre o contrato global `404 → 428/412 → 409 → 400` (`docs/API_CONTRACTS.md:370`), expondo erros de validação do corpo antes da checagem de estado terminal (`Cancelled`/`Completed`) e do teto `MaxReschedules`.

**Correção sugerida:**
Validar `if (interview.Status is InterviewStatus.Cancelled or InterviewStatus.Completed) return Conflict("invalid_transition");` e `if (interview.Version >= InterviewLimits.MaxReschedules) return Conflict("limit_reached");` (ou via método de guarda `interview.EnsureReschedulable()`) **antes** de chamar `inputFactory()`.

**Teste de regressão:** `M7ScheduleMeetingUrlPrivacyAndClockTests.Reschedule_on_cancelled_interview_with_malformed_body_must_return_409_before_400` (`409 invalid_transition`).

---

### I3 (`M7-ADV-003`) — `InterviewService.RescheduleAsync` permite reagendar com participante desativado (`IsActive = false`)

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/InterviewService.cs:107-112`:
  ```csharp
  var participants = await db.InterviewParticipants.AsNoTracking().Where(p => p.InterviewId == interviewId).ToListAsync(ct);
  var stillValid = await db.Memberships.AsNoTracking().CountAsync(m => m.RemovedAt == null && participants.Select(p => p.UserId).Contains(m.UserId), ct);
  ...
  if (stillValid != participants.Count) throw new InterviewValidationException("participants", "participants are invalid.");
  ```
- Compare com `ValidateParticipantsAsync` (`InterviewService.cs:218`): `await db.Users.AsNoTracking().CountAsync(u => ids.Contains(u.Id) && u.IsActive, ct)`.
- Provado em `M7ScheduleMeetingUrlPrivacyAndClockTests.Reschedule_must_reject_when_an_existing_participant_became_inactive`: após `IsActive = false` no entrevistador, `POST .../reschedule` retornou **`200 OK`**.

**Impacto:**
Um usuário desativado na plataforma (conta suspensa/inativa) continua sendo reagendado em novas entrevistas, divergindo da regra de criação (`CreateAsync`) e do contrato (`docs/API_CONTRACTS.md:389,391`).

**Correção sugerida:**
Na revalidação de `RescheduleAsync`, exigir tanto `Memberships.RemovedAt == null` quanto `Users.IsActive == true` (join ou contagem em `db.Users`) — e verificar antes de `SetSchedule`.

**Teste de regressão:** `M7ScheduleMeetingUrlPrivacyAndClockTests.Reschedule_must_reject_when_an_existing_participant_became_inactive` (`400 participants`).

---

### I4 (`M7-ADV-004`) — `500 Internal Server Error` em `PUT /api/notifications/preferences` com tipo duplicado ou corrida simultânea

**Evidência:**
- `src/TalentFlow.Api/Controllers/NotificationsController.cs:41-50`: aceita múltiplos itens com o mesmo `NotificationType` na lista `preferences`.
- `src/TalentFlow.Infrastructure/Services/NotificationInboxService.cs:51-58`:
  ```csharp
  foreach (var (type, enabled) in changes)
  {
      var existing = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Type == type, ct);
      if (existing is null) db.NotificationPreferences.Add(new NotificationPreference(userId, type, enabled, now));
      else existing.Set(enabled, now);
  }
  await db.SaveChangesAsync(ct);
  ```
- Provado em `M7InvitationsAndOutboxTests.Duplicate_notification_type_in_single_PUT_preferences_request_must_not_cause_500`: enviar `StageChanged` duas vezes retornou **`500 Internal Server Error`** (`InvalidOperationException` do EF Core ChangeTracker). Além disso, dois `PUT /preferences` concorrentes para o mesmo usuário sem linha prévia colidem na PK `(UserId, Type)` com `DbUpdateException` (`23505`) não tratada → `500`.

**Impacto:**
Qualquer usuário autenticado consegue provocar erro `500` determinístico na API com um payload JSON trivialmente válido.

**Correção sugerida:**
1. Em `NotificationsController.SetPreferences`, rejeitar tipos duplicados na mesma lista com `400` (`if (changes.Select(c => c.Item1).Distinct().Count() != changes.Count) return this.Invalid("preferences", ...)`).
2. Em `NotificationInboxService.SetPreferencesAsync`, envolver em transação ou usar upsert (`INSERT ... ON CONFLICT ("UserId", "Type") DO UPDATE`) ou capturar `UniqueViolation` sob `AdvisoryLocks` por usuário para evitar `500` em requisições concorrentes.

**Teste de regressão:** `M7InvitationsAndOutboxTests.Duplicate_notification_type_in_single_PUT_preferences_request_must_not_cause_500` (`400`) + teste de 2 `PUT /preferences` simultâneos (`200`, `0×500`).

---

### I5 — Candidato concorrente da mesma vaga lê `MeetingUrl` de concorrentes via `GET .../interviews`

**Evidência:**
- `src/TalentFlow.Api/Controllers/InterviewsController.cs:47-67`:
  ```csharp
  [HttpGet, EnableRateLimiting("interviews-read")]
  public async Task<IActionResult> List(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct)
  {
      var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
      if (ctx is null) return error!;
      ...
  ```
  `InterviewsController.List` e `Get` chamam apenas `ResolveAsync` (que bloqueia a **própria** candidatura `app.IsOwnedBy(actor)` com `404`), mas **não** verificam se o ator possui outra candidatura na mesma `jobId` (`HasConflictOfInterestAsync`, usada nas mutações em `InterviewService.cs:64,104,145`).

**Impacto:**
Um candidato que virou membro da organização (e ainda concorre à vaga `jobId`) não pode criar/editar entrevistas dos seus concorrentes (`409 conflict_of_interest`), mas consegue chamar `GET .../applications/{peerAppId}/interviews` e ler o `MeetingUrl`, o horário e os entrevistadores da entrevista ao vivo do seu concorrente direto — podendo até acessar a sala de reunião do concorrente!

**Correção sugerida:**
Em `InterviewsController.List` e `Get`, bloquear (com `404` uniforme, consistente com o sigilo de conflito de interesse do M6 `TakesQuestionnaireAsync`) caso `await Db.Applications.AsNoTracking().AnyAsync(a => a.JobId == jobId && a.CandidateUserId == this.UserId(), ct)` seja verdadeiro.

**Teste de regressão:** membro `U` com candidatura na vaga `J` chamando `GET .../applications/{peerApp}/interviews` e `GET .../interviews/{peerIv}` da mesma vaga `J` → `404` (sem vazar `meetingUrl` ou participantes); em outra vaga `J2` onde `U` não é candidato → `200`.

---

### I6 — `NotificationDispatcher.DispatchOnceAsync` re-reivindica linhas `Processing` além de `MaxAttempts = 5`

**Evidência:**
- `src/TalentFlow.Infrastructure/Notifications/Dispatch.cs:107-114`:
  ```sql
  UPDATE "Notifications" SET "DeliveryStatus" = 'Processing', "LockedUntil" = {lease}, "Attempts" = "Attempts" + 1
  WHERE "Id" IN (
      SELECT "Id" FROM "Notifications"
      WHERE (("DeliveryStatus" IN ('Pending', 'Failed') AND "NextAttemptAt" <= {now}) OR ("DeliveryStatus" = 'Processing' AND "LockedUntil" < {now}))
      ORDER BY "NextAttemptAt" LIMIT {batch} FOR UPDATE SKIP LOCKED)
  ```

**Impacto:**
Se o worker cair/sofrer timeout enquanto processa a 5ª tentativa (`DeliveryStatus = 'Processing'`, `Attempts = 5`, `LockedUntil = t + 2m`), após a lease expirar o próximo ciclo re-reivindica a linha, incrementa `Attempts` para `6` e envia novamente (e, se o crash persistir — poison pill — repete indefinidamente sem nunca transitar para `Dead`).

**Correção sugerida:**
Antes do claim de envio, promover para `Dead` qualquer linha presa em `Processing` com `LockedUntil < now AND Attempts >= NotificationLimits.MaxAttempts` (`UPDATE "Notifications" SET "DeliveryStatus" = 'Dead', "LockedUntil" = NULL WHERE "DeliveryStatus" = 'Processing' AND "LockedUntil" < {now} AND "Attempts" >= 5`), e restringir o `SELECT ... FOR UPDATE SKIP LOCKED` com `AND "Attempts" < 5`.

**Teste de regressão:** semear `Notification` em `Processing` com `Attempts = 5` e `LockedUntil < now`, executar `DispatchOnceAsync`: 0 envios realizados ao `INotificationSender` e status atualizado para `Dead` (`Attempts == 5`).

---

## OPTIONAL

#### O1 — Consultas N+1 em `InterviewsController.List` e `CandidateInterviewQueries.ListOwnAsync`
- **Arquivos:** `src/TalentFlow.Api/Controllers/InterviewsController.cs:52-55` e `src/TalentFlow.Infrastructure/Persistence/CandidateInterviewQueries.cs:80-86`.
- **Detalhe:** Ambos executam 1 query por entrevista dentro de um loop `foreach` (`ViewAsync` / `ToViewAsync`) — até 50 queries extras por página (sem paginação/timeout em `InterviewsController.List`, embora limitado a ≤ 50 entrevistas totais por candidatura). Carregar todos os participantes/Leads da página em 1 query com `interviewIds.Contains(p.InterviewId)` elimina o N+1.

#### O2 — Ausência de `[RequestSizeLimit]` nas rotas de escrita de entrevistas e convites
- **Arquivos:** `src/TalentFlow.Api/Controllers/InterviewsController.cs:33,69` e `src/TalentFlow.Api/Controllers/InvitationsController.cs:29,84`.
- **Detalhe:** Apenas `NotificationsController.SetPreferences` (`line 38`) recebeu `[RequestSizeLimit(32 * 1024)]`; `Create`, `Reschedule`, `Invitations.Create` e `Invitations.Accept` ficaram com o limite padrão de 30 MB do Kestrel (conforme `M7_DESIGN_REVIEW.md` I6, recomenda-se `32 KB` em todas).

#### O3 — `InterviewsController.ViewAsync` retorna `MeetingUrl`/`Location` em estados terminais e `CompleteAsync` ignora `JobStatus.Archived`
- **Arquivos:** `src/TalentFlow.Api/Controllers/InterviewsController.cs:17-18,110` e `src/TalentFlow.Infrastructure/Services/InterviewService.cs:130-146`.
- **Detalhe:** (1) O comentário XML de `InterviewsController` afirma *"The link and the location are shown here and to the candidate only while the interview can still happen"*, mas `ViewAsync` devolve `i.Location` e `i.MeetingUrl` mesmo em `Cancelled`/`Completed`/`DeclinedByCandidate` (para o candidato `CandidateInterviewQueries.cs:71` oculta corretamente); (2) `TransitionAsync` descarta `job` (`var (_, app) = ctx.Value;`) e não verifica `job.Status == JobStatus.Archived` em `CompleteAsync`.

#### O4 — Validação pré-lock de `role` e fronteira `<` vs `<=` em `InvitationService.CreateAsync`
- **Arquivo:** `src/TalentFlow.Infrastructure/Services/InvitationService.cs:25-33`.
- **Detalhe:** (1) `CreateAsync` valida `role` antes de `LockOrganizationAsync`/`IsAdminAsync` (para não-Admin o filtro `[Authorize(Policy = "OrganizationRouteAdmin")]` já devolve `404` antes, restando apenas o raro TOCTOU de rebaixamento concorrente); (2) `OrganizationInvitation.IsUsable(now)` usa `now < ExpiresAt` (expirado quando `now == ExpiresAt`), enquanto a expiração preguiçosa em `CreateAsync:32` usa `i.ExpiresAt < now` (preferível `i.ExpiresAt <= now`).

#### O5 — `RescheduleAsync` não revalida `HasConflictOfInterest` para participantes existentes
- **Arquivo:** `src/TalentFlow.Infrastructure/Services/InterviewService.cs:107-112`.
- **Detalhe:** Embora o M4 impeça um membro ativo de se candidatar a uma vaga da própria org, se alguém se candidatou antes de entrar na org e foi removido/readicionado em outro fluxo, `ValidateParticipantsAsync` bloqueia na criação mas `RescheduleAsync` não repete o check `db.Applications.AnyAsync(a => a.JobId == jobId && ids.Contains(a.CandidateUserId))`.
