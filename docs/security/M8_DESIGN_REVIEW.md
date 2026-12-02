# M8 — Revisão independente de desenho de segurança (Analytics, Exclusão, Retenção, Admin & Storage)

**Escopo:** revisão somente leitura de `docs/M8_SPEC.md`, confrontada com `docs/SECURITY.md`, `docs/DOMAIN_RULES.md`, `docs/API_CONTRACTS.md`, `docs/security/M7_DESIGN_REVIEW.md` e o código real em `src/` e `tests/` (`ApplicationDbContext`, `DataRequest`, `ResumeFile`, `JobApplication`, `ApplicationMovement`, `Interview`, `Notification`, `OrganizationInvitation`, `RefreshToken`, `AuditEvent`, `IFileStorage`, `LocalFileStorage`, `Program.cs`, `OrganizationsController`, `JobsController`, `CandidateDataRightsController`, `CandidateResumesController`, `RecruiterApplicationsController`, `PipelineController`, `AuthService`, `ApplicationService`, `PipelineService`, `InterviewService`, `InvitationService`, `ResumeScanService`, `NotificationDispatcher`, `AdvisoryLocks`, `CandidateApplicationQueries`, `LayerDependencyTests`, `AdversarialHarness`, `RbacAndRateLimitRound2Tests`, `LocalFileStorageTests`). Nenhum arquivo de `src/` ou `tests/` foi alterado. Os itens abaixo são lacunas, conflitos e riscos de **desenho**, anteriores à implementação.

## Resumo por severidade

- **BLOCKER:** 5
  - **B1** — Paradoxo estrutural de FKs `Restrict` na exclusão do titular (`JobApplication.ResumeFileId` `NOT NULL`/`Restrict` × deleção de `CandidateProfile`/`ResumeFile`), colisão frontal com guards do `ApplicationDbContext` (`EnsureAssessmentImmutability`, `EnsureM7Guards`, `ValidateTenantWrites`), filtro global de `ResumeFile` e allowlist de `IgnoreQueryFilters` (`LayerDependencyTests`).
  - **B2** — Ordem de locks e corridas críticas: inversão `Application → Organizations/Job` no `RetentionPurger` (`M8_SPEC.md:88` vs `:81`), falta de `Job FOR SHARE` na exclusão, TOCTOU de organização órfã ativa em `OrganizationsController.Create:34` (não checa `user.IsActive`), corrida `CancelDeletion` × claim em `DataRequest` (sem `FOR UPDATE`/update condicionado, índice único só em `Pending`, falta de lease em `Executing` e contradição de voltar a `Pending` após fase destrutiva).
  - **B3** — Protocolo de 2 fases do binário local quebrado por `LocalFileStorage.DeleteAsync:42-44` (engole `IOException`/`UnauthorizedAccessException` criando órfãos permanentes), ausência de estado `PurgePending`/lease em `ResumeFile`, conflito com `CandidateResumesController.Delete:147-150`, risco de purga de currículos ativos não-correntes e corrida com `ResumeScanService`.
  - **B4** — Criptografia AES-256-GCM sem `AAD` (vulnerável a troca de arquivo/adulteração de cabeçalho), ausência de verificação de hash/tamanho em `CandidateResumesController.Download:119-128` e `ResumeScanService.cs:47-54`, risco de streaming de bytes parciais não autenticados, escrita não-atômica sem temporário privado em `LocalFileStorage.SaveAsync:28`, e ausência de validação fail-closed da chave mestra / anti-downgrade de plaintext.
  - **B5** — Vazamento de retenção infinita (`RetainUntil = NULL` eterno) para vagas abertas de organizações desativadas pelo último Admin, sobrescrita indevida de `RetainUntil` em `JobsController.cs:194` (`Closed → Archived`), e quebra da FK auto-referencial `Restrict` em `RefreshToken.ReplacedById` (`ApplicationDbContext.cs:94`) no expurgo em lote.
- **IMPORTANT:** 7 — **I1** k-anonimato (`k=5`): reconstrução temporal (janelas móveis / `90d - 30d`), diferenciação algébrica da média, supressão complementar incompleta, `overview − sum(jobs)`, conflito de interesse membro-candidato e incompatibilidade de `stage-times` com `StageEnteredAt`; **I2** escopo incompleto de expurgo/anonimização (`JobFavorite`, `NotificationPreference`, `WithdrawReason`, `OrganizationInvitation` em todos os status, entrevistador excluído em org ativa, `Notification.TerminalAt` para `Dead`, `AuditEvent > 2 anos` ausente no job); **I3** `GET /audit-events` (allowlist de ações organizacionais, isolamento de eventos globais, segurança do cursor opaco, índices faltantes e anti-injeção em `admin.audit.read`); **I4** deriva de contrato e auditoria em `OrganizationsController` (`GET /members` × `AdversarialHarness`, `u.IsActive`, nomes de ação `membership.*` vs `admin.member.*`, `membership-write`); **I5** governança dos jobs de background (desabilitar em `Testing`, `LastErrorCode` fechado, checkpoints idempotentes, tratamento de `Failed` sem operador); **I6** requisitos operacionais de chave/backup/rotação do AES-GCM local e bloqueios até M9; **I7** rate limits encadeados no `GlobalLimiter`, `no-store`, timeouts e teto de paginação.
- **OPTIONAL:** 4 — **O1** dispensar cache de analytics no M8 em favor de índices compostos; **O2** rejeição explícita (`400`) de parâmetros proibidos em analytics; **O3** reconciliação operacional de arquivos órfãos pré-commit; **O4** guarda de imutabilidade para `AuditEvent` no `ApplicationDbContext`.

Os `BLOCKER` exigem decisão explícita na spec antes do início da implementação. Os demais viram controles e testes vinculantes pós-revisão.

---

## BLOCKER

### B1 — Paradoxo de FKs `Restrict` na exclusão do titular, colisão com guards do `ApplicationDbContext` e allowlist de `IgnoreQueryFilters`

**Trechos e evidências:**
- `M8_SPEC.md:35-36, 38, 40`: exige remover/anonimizar `CandidateProfile` e currículos (inclusive soft-deleted), apagar snapshots/notas/avaliações/respostas/entrevistas/notificações, revogar e remover e-mail de convites pendentes, anonimizar convites aceitos, e expurgar candidaturas/filhos/notificações/convites vencidos; deixa em aberto apagar `JobApplication` vs manter o vínculo pseudonimizado.
- `ApplicationDbContext.cs:187`: `ResumeFile.CandidateProfileId → CandidateProfile.Id` usa **`OnDelete(DeleteBehavior.Cascade)`**.
- `ApplicationDbContext.cs:280` e `JobApplication.cs:68`: `JobApplication.ResumeFileId` é `Guid` **NOT NULL** com FK **`OnDelete(DeleteBehavior.Restrict)`** para `ResumeFiles`.
- `ApplicationDbContext.cs:556-558` (`EnsureAssessmentImmutability`): lança `InvalidOperationException` em qualquer `Modified`/`Deleted` de `AssessmentAnswer`, `AssessmentAnswerOption` e `AssessmentResult` no ChangeTracker.
- `ApplicationDbContext.cs:577-585` (`EnsureM7Guards`): lança `InvalidOperationException` em qualquer `Deleted` ou modificação de `Email`/`NormalizedEmail`/`TokenHash` de `OrganizationInvitation`, e em qualquer `Deleted` de `Interview`, `InterviewParticipant`, `InterviewSlot`.
- `ApplicationDbContext.cs:592-594` e `:597-618` (`ValidateTenantWrites`): lança `InvalidOperationException` em qualquer `Modified`/`Deleted` de `ApplicationEvent`/`ApplicationMovement`, e bloqueia qualquer `Modified`/`Deleted` de `ITenantEntity` quando `TenantOrganizationId != entity.OrganizationId` (jobs de background rodam com `TenantOrganizationId == null` atravessando múltiplas orgs).
- `ApplicationDbContext.cs:192`: `ResumeFile` possui query filter global `x => x.DeletedAt == null`.
- `LayerDependencyTests.cs:67-83`: `IgnoreQueryFilters` só é permitido em 6 classes (`MembershipQueries`, `PublicJobQueries`, `CandidateApplicationQueries`, `CandidateAssessmentQueries`, `CandidateInterviewQueries`, `InvitationAcceptQueries`); `FromSqlRaw`/`ExecuteSqlRaw` são proibidos fora de 2 migrations do M1.

**Impacto:**
1. **Impossibilidade física de manter `JobApplication` e apagar `CandidateProfile`/`ResumeFile`:** enquanto existir qualquer linha em `Applications` referenciando `ResumeFileId` (`NOT NULL`, `Restrict`), o PostgreSQL rejeita `DELETE FROM "ResumeFiles"` com `23503 foreign_key_violation`, e por efeito do `Cascade` (`:187`) rejeita também `DELETE FROM "CandidateProfiles"`.
2. **Reidentificação e dados residuais se `JobApplication` for mantida:** `JobApplication.CandidateUserId` preserva vínculo determinístico entre todas as candidaturas do titular em todas as organizações e o mesmo `AspNetUsers.Id` presente em `AuditEvents`/`Memberships`/`JobStatusHistories`; além disso, `JobApplication` retém `WithdrawReason` (texto livre ≤ 300 chars), `ResumeSha256`, `IdempotencyKey` e `IdempotencyBodyHash` (omitidos em `M8_SPEC.md:35`), e `RecruiterApplicationsController.cs:88-125` (`GetRecruiterResumeAsync` + `Parse(CoreSnapshot)`) assume existência do `ResumeFile` e JSON válido em `CoreSnapshot`.
3. **Colisão com `ApplicationDbContext` e `LayerDependencyTests`:** qualquer job M8 que use o ChangeTracker para atualizar/apagar `ApplicationMovement`, `ApplicationEvent`, `AssessmentAnswer`, `AssessmentResult`, `Interview*`, `OrganizationInvitation` ou qualquer `ITenantEntity` sem tenant falhará em runtime; e qualquer chamada a `IgnoreQueryFilters()` fora de classes allowlisted quebrará `LayerDependencyTests`.

**Correção concreta:**
- **Decisão vinculante sobre `JobApplication` na exclusão do titular:** **apagar a candidatura inteira e todos os filhos** em ordem estrita de FK, unificando a rotina com o `RetentionPurger`:
  1. `AssessmentAnswerOptions` → `AssessmentAnswers` → `AssessmentResults` → `AssessmentAssignments`
  2. `InterviewSlots` → `InterviewParticipants` → `Interviews`
  3. `Evaluations` → `ApplicationNotes` → `ApplicationMovements` → `ApplicationEvents`
  4. `Applications`
  Somente após zerar as referências em `Applications` é possível executar o protocolo de 2 fases sobre `ResumeFiles` e apagar `CandidateProfile` (com cascade nas 6 coleções filhas).
- **Fronteira de `IgnoreQueryFilters` e guards do `DbContext`:** concentrar **todas** as consultas/mutações cross-tenant e de `ResumeFile` soft-deleted dos 3 jobs M8 em no máximo **duas** classes auditadas em `src/TalentFlow.Infrastructure/Persistence/` (ex.: `DeletionMaintenanceQueries` e `RetentionMaintenanceQueries`), adicionadas explicitamente à allowlist de `LayerDependencyTests.cs` e `docs/SECURITY.md`. Executar as exclusões/anonimizações de manutenção via `ExecuteDeleteAsync`/`ExecuteUpdateAsync` (set-based, sempre condicionados por predicado estrito de `UserId`/`RetainUntil`/data/estado), mantendo intactos `EnsureAssessmentImmutability`, `EnsureM7Guards` e `ValidateTenantWrites` para todo código de requisição HTTP.
- **Inventário completo de FKs `Restrict` para `AspNetUsers`:** documentar todas as 20 FKs `Restrict` existentes em `ApplicationDbContext.cs` (`Organization.CreatedByUserId`, `Membership.UserId`, `CandidateProfile.UserId`, `DataRequest.UserId`, `Job.CreatedByUserId`, `JobStatusHistory.ByUserId`, `JobFavorite.CandidateUserId`, `JobApplication.CandidateUserId`, `ApplicationMovement.ByUserId`, `Evaluation.EvaluatorUserId`, `ApplicationNote.AuthorUserId`, `Questionnaire.CreatedByUserId`, `AssessmentAssignment.AssignedByUserId`, `Interview.CandidateUserId`, `Interview.CreatedByUserId`, `InterviewParticipant.UserId`, `InterviewSlot.UserId`, `Notification.RecipientUserId`, `NotificationPreference.UserId`, `OrganizationInvitation.InvitedByUserId|AcceptedByUserId|RevokedByUserId`), garantindo que `AspNetUsers` jamais é apagado fisicamente e que todas as tabelas de titular (`CandidateProfile`, `ResumeFile`, `JobApplication`+filhos, `JobFavorite`, `Notification`, `NotificationPreference`) são expurgadas sem erro de FK.

**Teste de regressão:** titular com perfil + 6 coleções + currículo ativo e soft-deleted + candidaturas em múltiplas orgs com movimentos, notas, avaliações, assessments submetidos/em andamento, entrevistas/slots, favoritos, preferências, notificações e convites pendentes/aceitos executa `DeletionExecutor` com zero `23503`/exceção de guard; `LayerDependencyTests` falha se `IgnoreQueryFilters` aparecer fora da allowlist atualizada.

---

### B2 — Ordem de locks e corridas críticas: inversão no `RetentionPurger`, TOCTOU de org órfã em `OrganizationsController.Create`, corrida `CancelDeletion × Claim` e contradição `Executing → Pending`

**Trechos e evidências:**
- `M8_SPEC.md:81` (*"obter `Organizations FOR SHARE` → Job `FOR SHARE` → `Application FOR UPDATE`"*) **contradiz** `M8_SPEC.md:88` (*"seleciona `JobApplication.RetainUntil <= now` em ordem determinística com `FOR UPDATE SKIP LOCKED`"*).
- `M8_SPEC.md:80`: `DeletionExecutor` trava `Organizations → advisory(user) (key space do M4) → DataRequest FOR UPDATE → Application` **sem** travar `Job FOR SHARE` antes de `Application`, descobre orgs sem lock antes de desativar a conta, e não cita `CandidateProfiles`/`ResumeFiles`.
- `JobsController.cs:178, 194`: `Close`/`Archive` trava `Job FOR UPDATE` e depois executa `UPDATE "Applications" SET "RetainUntil" = ... WHERE "JobId" = job.Id` (travando múltiplas linhas de `Applications` em ordem de heap).
- `OrganizationsController.cs:34-38` (`Create`): trava `AspNetUsers FOR UPDATE`, mas **NÃO verifica `user.IsActive`** (`await db.Users.FromSqlInterpolated(...).SingleOrDefaultAsync(ct);` descarta o resultado!).
- `CandidateDataRightsController.cs:114-120` (`CancelDeletion`) e `DataRequest.cs:27-40`: `DataRequest` não possui `RowVersion` (`xmin`), nem `LockedUntil` (lease para `Executing`), e `CancelDeletion` lê `Status == Pending` **sem `FOR UPDATE` e sem `UPDATE` condicionado ao estado**.
- `ApplicationDbContext.cs:201`: `IX_DataRequests_OnePendingDeletionPerUser` filtra apenas `"Type" = 'Deletion' AND "Status" = 'Pending'`.
- `M8_SPEC.md:33` (*"Após início da fase destrutiva, cancelamento não pode prometer restauração; a API de cancelamento só aceita `Pending` antes do claim"*) **contradiz** `M8_SPEC.md:87` (*"falhas transitórias voltam a `Pending` com backoff"*).
- `InterviewService.cs:252`: adquire `advisory(SlotScope, userIds)` **DEPOIS** de `Organizations → Job → Application → Interview`. `CandidateResumesController.cs:135-140` trava `CandidateProfiles FOR UPDATE → ResumeFiles FOR UPDATE` sem advisory lock.

**Impacto:**
1. **Deadlock no `RetentionPurger`:** travar `Applications FOR UPDATE SKIP LOCKED` e depois tentar travar `Organizations FOR SHARE` ou `Job FOR SHARE` inverte `Organizations → Job → Application` (`SECURITY.md:181`), causando deadlock (`40P01`) com `PipelineService`, `InterviewService` e `JobsController.Close/Archive`.
2. **Deadlock no `DeletionExecutor`:** travar `Applications` em ordem de `Id` sem `Job FOR SHARE` colide com `JobsController.Close/Archive` (que trava `Job FOR UPDATE` → `Applications` em ordem de heap); e usar `SlotScope` antes de `Application` criaria ciclo com `InterviewService.cs:252`. Além disso, atualizar `AspNetUsers` dentro de transação que já segura `Organizations`/`Application` pode gerar contenção/ciclo com `OrganizationsController.Create` (`AspNetUsers FOR UPDATE`).
3. **TOCTOU de organização ativa órfã:** se `DeletionExecutor` descobre orgs sem lock enquanto `POST /api/organizations` (com JWT validado milissegundos antes) ainda está em voo, `OrganizationsController.Create:34` cria nova organização ativa cujo único admin é o usuário sendo excluído — deixando uma organização ativa sem admin!
4. **Cancelamento sobrescrevendo exclusão iniciada e pedido duplicado:** sem `FOR UPDATE`/update state-conditioned em `CancelDeletion`, um `DELETE /deletion-request` concorrente sobrescreve `Executing → Cancelled`. Pior: voltar a `Pending` em falha transitória (`:87`) permite cancelar um pedido cuja fase destrutiva já começou (`:33`). E com o índice único cobrindo apenas `Pending`, o usuário (ou corrida) poderia abrir um segundo `DataRequest` enquanto o primeiro está `Executing`/`Failed`.
5. **Travamento perpétuo após crash:** sem `LockedUntil` (lease) em `Executing`, um crash do processo após o claim trava o pedido indefinidamente.

**Correção concreta:**
- **Ordem global única (estendida em `docs/SECURITY.md`):**
  `Organizations` (em ordem crescente de `Id`) → `advisory(user)` (scopes `Apply`/`Favorites`/`Assessment`/`Interview`/`Preferences`, **nunca `SlotScope`**) → `Job` → `Application` → `Questionnaire` → `Version` → `Assignment` → `Interview` → `advisory(SlotScope)` → `InterviewSlot` → `Notification`.
  Fluxos de perfil/currículo: `CandidateProfiles FOR UPDATE → ResumeFiles FOR UPDATE` (nunca travam `Organizations`/`Job`/`Application`). `AspNetUsers FOR UPDATE` permanece restrito a `AuthService`, `OrganizationsController.Create` (que passa a rejeitar `!user.IsActive`!) e à **Fase 0 isolada** do `DeletionExecutor` (que não segura locks de `Organizations`/`Job`/`Application`).
- **`DeletionExecutor` em transações curtas e fases com checkpoint idempotente:**
  1. **Fase 0 (Claim + Kill-switch):** `UPDATE "DataRequests" SET "Status"='Executing', "LockedUntil"=now+5m, "ExecutionStartedAt"=COALESCE("ExecutionStartedAt", now), "AttemptCount"="AttemptCount"+1 WHERE "Id" IN (SELECT "Id" FROM "DataRequests" WHERE ("Type"='Deletion' AND "Status"='Pending' AND "ScheduledFor"<=now) OR ("Type"='Deletion' AND "Status"='Executing' AND "LockedUntil"<now AND ("NextAttemptAt" IS NULL OR "NextAttemptAt"<=now) AND "AttemptCount"<max) ORDER BY "ScheduledFor" LIMIT batch FOR UPDATE SKIP LOCKED) RETURNING ...`. **Nunca reverter `Executing` para `Pending`** (em falha transitória, manter `Status='Executing'`, limpar `LockedUntil = NULL` e avançar `NextAttemptAt = now + backoff`; ao atingir `max`, transicionar para `Failed`). Em transação própria da conta: `AspNetUsers.IsActive = false`, novo `SecurityStamp`, revogar todos `RefreshTokens` (`RevokedAt = now`), setar `CandidateProfile.Visibility = Private` (se existir). Commit! A partir daqui, nenhuma nova requisição autenticada, criação de org (`OrganizationsController.Create` checando `IsActive`) ou aceite de convite (`InvitationAcceptService.cs:96`) pode prosseguir.
  2. **Fase 1 (Orgs/Memberships em loop até vazio):** listar `OrganizationId` onde o usuário possui membership ativa; travar `Organizations FOR UPDATE` em **ordem crescente de `Id`**; desativar memberships do usuário; se for último admin ativo da org, desativar a org e encerrar suas vagas/entrevistas/assessments/convites (ver B5). Commit e reconfirmar `Count(active memberships) == 0`.
  3. **Fase 2 (Candidaturas do titular em chunks):** listar `(ApplicationId, JobId, OrganizationId)` do titular sem lock; para cada candidatura (ou lote ordenado por `JobId, ApplicationId`), abrir transação curta na ordem estrita `Organizations FOR SHARE → Job FOR SHARE → Application FOR UPDATE` e apagar a subárvore em ordem de FK (B1). Desativar também `InterviewSlots` onde o usuário era entrevistador em orgs que continuaram ativas (I2).
  4. **Fase 3 (Perfil, currículos em 2 fases, dados auxiliares e anonimização final):** travar `CandidateProfiles FOR UPDATE → ResumeFiles FOR UPDATE` (marcar `PurgePending`, commit, apagar binários fora de transação, apagar `ResumeFiles` + `CandidateProfile` + `JobFavorites` + `NotificationPreferences` + `Notifications`, anonimizar `OrganizationInvitations`, anonimizar `AspNetUsers`, marcar `DataRequest = Completed`).
- **Corrigir `CancelDeletion` e `DataRequest`:** adicionar `RowVersion` (`xmin`), `LockedUntil`, `NextAttemptAt`, `Checkpoint` em `DataRequest`; atualizar `IX_DataRequests_OnePendingDeletionPerUser` para `WHERE "Type" = 'Deletion' AND "Status" IN ('Pending', 'Executing', 'Failed')`; em `CancelDeletion`, executar `UPDATE "DataRequests" SET "Status"='Cancelled', "CancelledAt"=@now WHERE "UserId"=@u AND "Type"='Deletion' AND "Status"='Pending'` (se `0` linhas afetadas → `404` uniforme, sem jamais sobrescrever `Executing`/`Completed`).
- **Corrigir `RetentionPurger` (`M8_SPEC.md:88`):** listar `(ApplicationId, JobId, OrganizationId)` elegíveis (`RetainUntil <= now`) em `AsNoTracking` **sem lock**, depois para cada candidatura abrir transação curta em ordem global estrita: `Organizations FOR SHARE → Job FOR SHARE → Application FOR UPDATE SKIP LOCKED` → revalidar `RetainUntil <= now` → deletar filhos em ordem de FK.

**Teste de regressão:** corridas determinísticas `CancelDeletion × DeletionExecutor.Claim` (exatamente um vence; `Executing` nunca vira `Cancelled`); falha transitória após Fase 0 não permite cancelamento nem reabilita login; `OrganizationsController.Create` concorrente com `DeletionExecutor` não deixa org ativa órfã; `RetentionPurger × PipelineService.Move × JobsController.Close` com zero `40P01`/`500`; crash após claim recuperado quando `LockedUntil < now`.

---

### B3 — Protocolo de 2 fases do binário local quebrado por `LocalFileStorage.DeleteAsync`, falta de `PurgePending`/lease, conflito com `CandidateResumesController.Delete` e `ResumeScanService`

**Trechos e evidências:**
- `LocalFileStorage.cs:39-46`:
  ```csharp
  try { if (File.Exists(path)) File.Delete(path); }
  catch (IOException) { /* best effort */ }
  catch (UnauthorizedAccessException) { /* best effort */ }
  ```
- `ResumeFile.cs:29-44`: não possui colunas de estado de purga (`PurgeStatus`, `PurgeLeaseUntil`) nem `RetainUntil`.
- `CandidateResumesController.cs:147-150`: ao candidato apagar currículo (`DELETE /resumes/{id}`), checa `IsResumeRetainedAsync(resume.Id, now)` (que retorna `false` se só houver candidatura com `RetainUntil <= now`, mesmo ainda não purgada!) e chama `storage.DeleteAsync(key)` diretamente após commit, sem protocolo de 2 fases — contradizendo `M8_SPEC.md:39` (*"Arquivo sem candidatura é elegível após `DeletedAt + 90 dias`"*).
- `M8_SPEC.md:39`: *"currículo atual sem retenção não é elegível"* — omite currículos ativos **não-correntes** (`IsCurrent == false && DeletedAt == null`; M2 permite até 5 currículos ativos por perfil).
- `CandidateApplicationQueries.cs:205-220` + `ResumeScanService.cs:41-59`: `PendingScanIdsAsync` usa `IgnoreQueryFilters()` e busca todo `ScanStatus == Pending`, sem excluir arquivos `PurgePending` ou soft-deleted sem candidatura.

**Impacto:**
1. **Binários órfãos permanentes:** quando `File.Delete` falha por lock transitório de leitura/antivírus/permissão, `LocalFileStorage.DeleteAsync` engole o erro e retorna sucesso; a fase 3 do `RetentionPurger`/`DeletionExecutor` apaga a linha `ResumeFiles` do banco e o binário com PII permanece no disco para sempre sem referência.
2. **Destruição indevida de currículos do perfil:** purgar um currículo cujo `DeletedAt IS NULL` só porque `IsCurrent == false` e a candidatura antiga expirou destrói arquivos que o candidato mantém ativos no perfil.
3. **Retenção injustificada de 90 dias após `DELETE` do titular:** manter um currículo explicitamente apagado pelo candidato (sem nenhuma candidatura referenciadora) por mais 90 dias viola minimização de dados e diverge do comportamento já testado do M2 (`API_CONTRACTS.md:80`).
4. **Corrida scanner × purga e download × purga:** sem `PurgeStatus = PurgePending` filtrado em downloads/scanner/apply, o `ResumeScanService` tenta ler arquivos em purga e acumula falhas espúrias, e `CandidateResumesController.Delete` pode apagar o binário enquanto uma `JobApplication` vencida ainda segura a FK `Restrict`.

**Correção concreta:**
- **Contrato estrito de `IFileStorage.DeleteAsync`:** se o objeto não existe (`!File.Exists` / `FileNotFoundException`), retornar com sucesso (idempotente). Qualquer `IOException`, `UnauthorizedAccessException` ou falha de storage **DEVE** lançar `StorageException` (nunca engolir!), para que a fase 3 só delete a linha do banco após confirmação real de ausência no storage. (Manter `CleanupAsync` do upload tratando `StorageException` como best-effort apenas naquele ponto de rollback.)
- **Adicionar em `ResumeFile`:** `PurgeStatus` (`Active = 0`, `PurgePending = 1`) e `PurgeLeaseUntil?` (lease de 5 min), mais índice parcial `("PurgeLeaseUntil") WHERE "PurgeStatus" = 'PurgePending'`. Se `ResumeFile.RetainUntil` for mantido como índice auxiliar, **nunca** confiar nele isoladamente: a fonte de verdade sob `ResumeFiles FOR UPDATE` é sempre `NOT EXISTS (SELECT 1 FROM "Applications" WHERE "ResumeFileId" = r."Id")`.
- **Regras unificadas de elegibilidade (2 fases reais):**
  - `RetentionPurger` só pode mover para `PurgePending` currículos com `DeletedAt IS NOT NULL` **E** `NOT EXISTS (SELECT 1 FROM "Applications" WHERE "ResumeFileId" = r."Id")`. Currículo ativo (`DeletedAt IS NULL`, seja `IsCurrent = true` ou `false`) **nunca** é purgado por expiração de candidatura (apenas por exclusão de conta em `DeletionExecutor`).
  - Em `CandidateResumesController.Delete`: sob `CandidateProfiles FOR UPDATE → ResumeFiles FOR UPDATE`, setar `DeletedAt = now, IsCurrent = false`; se `NOT EXISTS (Applications WHERE ResumeFileId = id)` (checando **qualquer** linha existente, não apenas `IsRetained`), já marcar `PurgeStatus = PurgePending, PurgeLeaseUntil = now + 5m` no mesmo commit, tentar `storage.DeleteAsync` fora da transação e, somente se confirmar sucesso, apagar a linha em transação curta (se falhar ou cair no meio, o `RetentionPurger` conclui após o lease!). Isso elimina a retenção artificial de 90 dias para arquivos sem candidatura e fecha o bug de candidatura expirada ainda não purgada.
- **Execução idempotente das 3 etapas curtas:**
  1. **Fase 1 (TX curta):** `SELECT ... FROM "ResumeFiles" WHERE ("PurgeStatus"='Active' AND "DeletedAt" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM "Applications" a WHERE a."ResumeFileId"="ResumeFiles"."Id")) OR ("PurgeStatus"='PurgePending' AND "PurgeLeaseUntil"<now) LIMIT N FOR UPDATE SKIP LOCKED` → atualizar `PurgeStatus='PurgePending', PurgeLeaseUntil=now+5m` → commit.
  2. **Fase 2 (fora de TX):** `await storage.DeleteAsync(storageKey, ct)`. Se lançar `StorageException`, parar (retry após lease).
  3. **Fase 3 (TX curta):** `DELETE FROM "ResumeFiles" WHERE "Id"=@id AND "PurgeStatus"='PurgePending'` + `AuditEvent("retention.resume.purged", OrganizationId: null)` → commit.
- **Blindagem de leitores/escritores:** `ApplicationService.ApplyAsync` (`DeletedAt IS NULL AND PurgeStatus = 'Active'`), `CandidateResumesController.Download`, `GetRecruiterResumeAsync` e `PendingScanIdsAsync`/`ScanTargetAsync` filtram `PurgeStatus == Active` (e `PendingScanIdsAsync` ignora soft-deleted sem candidatura retida).

**Teste de regressão:** falha injetada de `IOException` em `storage.DeleteAsync` mantém `ResumeFile` em `PurgePending` sem apagar linha do banco; retry seguinte remove binário e linha; crash simulado entre Fase 2 e Fase 3 completa no próximo ciclo; `ApplyAsync` concorrente com `Delete`/`Purge` nunca cria candidatura apontando para arquivo purgado; currículo ativo não-corrente (`IsCurrent=false, DeletedAt=null`) nunca é purgado ao expirar candidatura antiga; duas instâncias do `RetentionPurger` não duplicam nem falham.

---

### B4 — AES-256-GCM sem `AAD`, falta de checagem de integridade em `CandidateResumesController.Download`/`ResumeScanService`, escrita não-atômica e risco de downgrade de plaintext

**Trechos e evidências:**
- `M8_SPEC.md:46-47`: exige AES-256-GCM (nonce 12B, tag 16B, formato versionado com `keyId`), falha de autenticação sem bytes parciais, recálculo de SHA-256/tamanho antes de servir e temporários privados removidos em falha — mas **omite `AAD` (Associated Data)** na especificação do envelope.
- `CandidateResumesController.cs:119-128`: serve `new FileStreamResult(stream, resume.ContentType)` diretamente de `storage.OpenReadAsync`, **sem** verificar `resume.SizeBytes` nem `resume.Sha256` (ao contrário de `RecruiterApplicationsController.cs:144-164`).
- `ResumeScanService.cs:47-54` e `CandidateApplicationQueries.cs:13`: `ScanTarget` não traz `Sha256`/`SizeBytes` e não valida o hash dos bytes descriptografados antes de enviar ao ClamAV.
- `LocalFileStorage.cs:25-30`: escreve diretamente em `Path.Combine(_root, key.ToString("N"))` com `FileMode.CreateNew` (sem arquivo temporário + rename atômico e sem `UnixFileMode` restrito).
- `Program.cs:59-73`: instancia `LocalFileStorage(root)` sem qualquer validação de chave de criptografia.

**Impacto:**
1. **Troca de arquivos e adulteração de cabeçalho:** sem `AAD = header || storageKey`, qualquer ator com acesso ao volume de disco (ou erro de restore) pode renomear o arquivo cifrado da chave `A` para a chave `B` ou alterar `version`/`keyId` no cabeçalho sem invalidar a tag GCM; como `CandidateResumesController.Download` não valida SHA-256, o candidato receberia o arquivo trocado sem erro.
2. **Vazamento de bytes não autenticados (chosen-ciphertext / truncamento):** se um `Stream` de descriptografia liberar blocos antes da verificação da tag GCM de 16 bytes, `FileStreamResult` envia bytes adulterados ao cliente antes da exceção.
3. **Corrupção em escrita parcial e downgrade silencioso:** crash durante `SaveAsync` deixa arquivo truncado no caminho final; e fallback silencioso para leitura em claro de arquivos legados M2/M4 permitiria a um atacante remover o cabeçalho para contornar a autenticação GCM.

**Correção concreta:**
- **Envelope binário autenticado com `AAD` obrigatório:**
  - Layout: `magic (4B "TFEN") || version (1B = 0x01) || keyIdLen (1B, 1..32) || keyId (ASCII) || nonce (12B via RandomNumberGenerator.Fill) || tag (16B) || ciphertext (0..MaxSizeBytes)`.
  - **`AAD = magic || version || keyIdLen || keyId || storageKey (16 bytes RFC 4122)`** passado a `AesGcm.Encrypt` e `AesGcm.Decrypt` (`new AesGcm(keyBytes, tagSizeInBytes: 16)`).
  - **Proibido fallback silencioso para plaintext:** qualquer arquivo que não comece com `TFEN` + versão suportada + `keyId` conhecido falha fechado (`StorageIntegrityException`, auditado como `storage.key_or_format_error` com `OrganizationId = null`, sem caminho/chave/conteúdo).
- **Descriptografia 100% autenticada antes de retornar `Stream` (zero bytes parciais):**
  - Como `ResumeFile.MaxSizeBytes` é 5 MB (`ResumeFile.cs:15`), `OpenReadAsync` lê o arquivo cifrado com limite rígido (`MaxSizeBytes + maxHeaderBytes`, rejeitando arquivos maiores sem alocar memória ilimitada), executa `AesGcm.Decrypt` no buffer completo (em falha de tag, zera o buffer e lança `StorageIntegrityException` sem retornar bytes) e somente após autenticação bem-sucedida retorna `new MemoryStream(plaintext, writable: false)`.
  - Atualizar `CandidateResumesController.Download` para validar `bytes.Length == resume.SizeBytes` e `SHA-256(bytes) == resume.Sha256` antes de enviar `File(bytes, ...)` (igual `RecruiterApplicationsController.DownloadResume:144-164`), e atualizar `ScanTarget`/`ResumeScanService` para validar `SHA-256(bytes) == resume.Sha256` antes de escanear.
- **Escrita atômica com temporário privado:** em `SaveAsync`, gravar em `.tmp-{Guid:N}` dentro de `_root` com `FileStreamOptions` (`UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite` em Linux), `Flush(flushToDisk: true)`, fechar e executar `File.Move(tmpPath, finalPath, overwrite: false)`; apagar `.tmp-*` em qualquer exceção. Rejeitar symlinks no diretório raiz, no temporário e no alvo (inclusive em `DeleteAsync`).
- **Configuração fail-closed (`Program.cs`):**
  - `Storage:Encryption:KeyId` (`^[A-Za-z0-9_-]{1,32}$`) e `Storage:Encryption:Key` (Base64 decodificando para **exatamente 32 bytes**, rejeitando chave toda-zero) obrigatórios fora de `Development` e `Testing` (recusar startup se ausente/inválido, como `Jwt:SigningKey` e `Scanner:Mode`).
  - Suportar `Storage:Encryption:PreviousKeys` (mapa somente-leitura `keyId → base64(32B)`) apenas para descriptografia durante recriptografia controlada. Em `Development`/`Testing`, chave padrão claramente isolada e explicitamente proibida fora desses ambientes.

**Teste de regressão:** round-trip; ciphertext != plaintext; duas gravações do mesmo conteúdo produzem ciphertexts/nonces distintos; flip de 1 bit no ciphertext, na tag, no nonce, no `version`/`keyId` ou troca de arquivo entre `keyA` e `keyB` (AAD) → exceção sem nenhum byte retornado; truncamento e arquivo plaintext legado rejeitados; `CandidateResumesController.Download` rejeita divergência de SHA-256/tamanho; startup falha fora de Dev/Testing com chave ausente, curta, não-Base64 ou zerada; falha em `SaveAsync` não deixa `.tmp-*`.

---

### B5 — Vazamento de retenção infinita em organizações desativadas, sobrescrita de `RetainUntil` em `Closed → Archived` e quebra da FK `RefreshToken.ReplacedById`

**Trechos e evidências:**
- `M8_SPEC.md:37-38`: último admin excluindo conta desativa a organização (`IsActive = false`) e todas as memberships; `RetainUntil` permanece `NULL` enquanto vaga está aberta e só é preenchido na transição para `Closed`/`Archived`.
- `OrganizationRoutePolicies.cs:29`: `OrganizationRouteHandler` exige `o.IsActive == true` (qualquer rota administrativa de org inativa retorna `404`).
- `JobsController.cs:190-195`:
  ```csharp
  if (to is JobStatus.Closed or JobStatus.Archived)
  {
      var retainUntil = now.AddMonths(ApplicationService.RetentionMonths(configuration));
      await db.Applications.Where(a => a.JobId == job.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, retainUntil), ct);
  }
  ```
- `ApplicationDbContext.cs:94` e `AuthService.cs:108-109`: `RefreshToken` possui FK auto-referencial `ReplacedById → RefreshTokens.Id` com **`OnDelete(DeleteBehavior.Restrict)`**, formando cadeias `T1 → T2 → ... → Tn` com o mesmo `ExpiresAt`.

**Impacto:**
1. **Retenção infinita de dados de terceiros:** se a organização desativada na exclusão do último admin possuir vagas `Published`/`Paused`, ninguém poderá jamais fechá-las ou arquivá-las — todas as `Applications` (de **outros candidatos**) e seus `ResumeFiles` ficarão com `RetainUntil = NULL` **para sempre**, além de manterem entrevistas/assessments `Pending`/`InProgress`/`Proposed`/`Confirmed` e convites pendentes abertos.
2. **Extensão indevida de retenção:** `JobsController.cs:194` não filtra `a.RetainUntil == null`. Arquivar uma vaga `Closed` meses depois sobrescreve `RetainUntil` para `now + 12 meses`, dobrando o prazo de retenção ou ressuscitando candidaturas já vencidas antes do `RetentionPurger` rodar.
3. **Falha determinística do `AncillaryRetention` em `RefreshTokens`:** deletar um lote (`LIMIT N`) de `RefreshTokens` com `ExpiresAt <= now - 30d` dispara `23503 foreign_key_violation` sempre que o sucessor `T2` entra no lote sem `T1` (ou é removido antes de `T1`), travando o job em loop de erro.

**Correção concreta:**
- **Fechamento automático ao desativar organização (`DeletionExecutor` Fase 1):** quando a exclusão do último admin desativar uma organização, no mesmo fluxo (sob `Organizations FOR UPDATE` / jobs da org):
  1. Transicionar vagas `Draft`/`Published`/`Paused` para `Closed` (registrando `JobStatusHistory` com `Reason = "organization_deactivated"`).
  2. Cancelar `AssessmentAssignment`s abertos e `Interview`s abertas (liberando `InterviewSlot`s) das candidaturas da org.
  3. Revogar `OrganizationInvitation`s `Pending` da org.
  4. Definir `RetainUntil = now + RetentionMonths` em todas as `Applications` da org onde `RetainUntil IS NULL`.
- **Fixar `RetainUntil` uma única vez (`JobsController.cs:194`):** alterar para `Where(a => a.JobId == job.Id && a.RetainUntil == null)` (assim `Closed → Archived` preserva a data original de encerramento).
- **Quebrar cadeia de `RefreshToken` antes do `DELETE` (`AncillaryRetention`):** em transação curta por lote de famílias/linhas elegíveis (`ExpiresAt <= now - 30d`), executar primeiro `UPDATE "RefreshTokens" SET "ReplacedById" = NULL WHERE "Id" = ANY(@ids)` (garantindo que todos os membros da mesma `FamilyId` expirada entram juntos ou limpando `ReplacedById` de todo registro com `ExpiresAt <= @cutoff`), e em seguida `DELETE FROM "RefreshTokens" WHERE "Id" = ANY(@ids) AND "ExpiresAt" <= @cutoff`.

**Teste de regressão:** org com vaga `Published` e candidaturas de candidato B tem seu único admin (A) excluído → org fica `IsActive=false`, vaga vira `Closed`, entrevistas/assessments de B são cancelados, e candidaturas de B recebem `RetainUntil = now + 12m` (sendo purgadas após o prazo); `Closed → Archived` não altera `RetainUntil` já preenchido; família de `RefreshTokens` com 5 rotações encadeadas (`T1→T2→T3→T4→T5`) é purgada em lotes pequenos (`batch=2`) sem `23503`.

---

## IMPORTANT

### I1 — k-Anonimato (`k=5`): reconstrução temporal/cruzada, conflito de interesse membro-candidato e incompatibilidade de `stage-times` com `StageEnteredAt`

**Trechos e evidências:** `M8_SPEC.md:22-28, 56-59, 71-72`; `JobApplication.cs:78, 141, 160, 196`; `ApplicationService.cs:101-102, 120-140`; `InterviewsController.cs:52, 109`.

**Lacunas e impacto:**
1. **Reconstrução temporal (janelas móveis e `90d − 30d`):** avaliar `period=30d|90d|365d` sobre `now` contínuo permite polling (`T` vs `T+5min`) e subtração entre períodos aninhados (`count(90d) - count(30d) = 1`), isolando um único candidato. Em `stage-times`, retornar `mean` exato + `sampleSize` exato permite reconstruir a duração exata de um único candidato por álgebra simples: `d = n₂·mean₂ − n₁·mean₁`.
2. **Supressão complementar subespecificada e cruzamento `overview − sum(jobs)`:** se apenas 1 célula for suprimida (ou se a soma das células suprimidas for `1..4`) e o total for revelado, o valor suprimido é reconstruído ou estreitado (`0..4`). Da mesma forma, se a Org tem Vaga A (`10` candidaturas) e Vaga B (`1`, suprimida), `overview.total (11) − funnel(A) (10) = 1` reconstrói B.
3. **`distinctCandidateCount` vs contagem de eventos:** em `stage-times` (mesmo candidato voltando de etapa com `Correction` e saindo novamente), `overview` e `interviews` (1 candidato em 5 vagas ou com 5 entrevistas), `k=5` falha se contar linhas em vez de `COUNT(DISTINCT CandidateUserId) >= 5`.
4. **Conflito de interesse membro-candidato (`M8_SPEC.md:57` vs `:71`):** se um membro concorreu à vaga `jobId`, excluir apenas sua candidatura da contagem criaria diferença observável entre o que ele vê e o que um colega vê; e deixá-lo ler o funil/tempos dos concorrentes contradiz a política do M7 (`InterviewsController.CompetesForJobAsync` → `404`).
5. **Fórmula de `stage-times` incompatível com o modelo real:** `JobApplication.StageEnteredAt` é sobrescrito a cada movimento (`JobApplication.cs:196`) e só guarda a etapa atual; `ApplyAsync` e `WithdrawAsync` não gravam `ApplicationMovement`; `Reject` e `Reopen` gravam `FromStageId == ToStageId`. Não é possível derivar tempos históricos de `StageEnteredAt`.

**Correção concreta:**
- **Janelas fechadas de calendário UTC (atraso natural anti-polling):** fixar as janelas como `[D − N dias, D)` onde `D` é `00:00:00Z` do dia UTC corrente (excluindo o dia em andamento), eliminando ataques de polling intradia. Documentar explicitamente em `docs/SECURITY.md` a limitação matemática residual de diferenças entre períodos aninhados (`90d − 30d`) e de `overview − sum(jobs)` — ou suprimir/arredondar contagens quando a diferença entre janelas tiver `< 5` candidatos distintos.
- **Métrica de duração robusta (`stage-times`):** derivar intervalos exclusivamente da linha do tempo ordenada por candidatura: entrada inicial em `(entryStageId, AppliedAt)` + saídas em `ApplicationMovements` onde `FromStageId != ToStageId` (definindo explicitamente que `Rejected` e `Withdrawn` **não** entram como conclusão de etapa, ou se entrarem, usar `WithdrawnAt`/`Movement.At` de forma documentada; e em `Reopen`, contar apenas transições completas válidas `exitAt > entryAt`). Retornar **mediana (`percentile_cont(0.5)`)** arredondada (ex.: horas inteiras) e avaliar omitir `mean` exato (ou arredondar e documentar risco residual de diferenciação). Aplicar `COUNT(DISTINCT CandidateUserId) >= 5` em **todas** as métricas (`overview`, `funnel`, `stage-times`, `interviews`).
- **Algoritmo formal de supressão complementar:** em qualquer partição com total (ex.: `funnel` por status, `interviews` por status), (1) toda célula com `distinctCandidates < 5` retorna `suppressed: true` sem valor/amostra (indistinguível entre `0` e `1..4`); (2) se exatamente 1 célula foi suprimida, **ou** se `0 < sum(distinctCandidates das células suprimidas) < 5`, aplicar supressão secundária à menor célula não-suprimida (ou suprimir o total da partição).
- **Conflito de interesse em analytics:** se o ator possui candidatura em `jobId`, `GET .../analytics/jobs/{jobId}/funnel|stage-times` retorna **`404` uniforme** (alinhado ao M7). Em `overview` e `interviews`, excluir `CandidateUserId == actor` **antes** de calcular `distinctCandidateCount >= 5`.

**Teste de regressão:** 1 candidato com 6 entrevistas ou 6 movimentos na mesma etapa → suprimido (`distinctCandidateCount = 1 < 5`); 0 vs 1 vs 4 candidatos produzem resposta idêntica (`suppressed: true`, sem `sampleSize`); partição com 1 célula suprimida aciona supressão complementar; membro-candidato de `jobId` recebe `404` em `funnel`/`stage-times`; evento do dia UTC corrente não altera o agregado até a virada da janela fechada; durações de `stage-times` batem com movimentos reais incluindo `Correction`/`Reopen`/`Withdrawn`.

---

### I2 — Escopo incompleto de expurgo/anonimização (entidades e campos omitidos na spec)

**Trechos e evidências:** `M8_SPEC.md:34-41, 89`; `ApplicationDbContext.cs:96-104, 246-253, 475-520`; `Notifications.cs:54-66`; `JobApplication.cs:57, 69-74`; `CandidateInterviewQueries.cs:66-69`.

**Lacunas e impacto:**
1. **`JobFavorite` e `NotificationPreference`:** ambas têm FK `Restrict` para `AspNetUsers` e pertencem ao titular, mas não foram listadas para exclusão em `M8_SPEC.md:35-36`.
2. **`OrganizationInvitation` em `Revoked`/`Expired` e `NOT NULL`:** `Email`/`NormalizedEmail` são `IsRequired()` (`ApplicationDbContext.cs:507-508`), aparecem em `GET /invitations` (`InvitationsController.cs:53-55`), e existem também em convites `Revoked`/`Expired` dentro da janela de 90 dias. Falta índice em `NormalizedEmail` para localizar todos os convites do titular cross-org durante a exclusão.
3. **Usuário excluído que era entrevistador (`Lead`/`Panel`) em org que continua ativa:** seus `InterviewSlot`s ativos permanecem ocupando a agenda, `CandidateInterviewQueries.cs:66-69` lê `u.DisplayName` do `Lead`, e `InterviewService.RescheduleAsync:117` falha com `400` se um participante estiver inativo.
4. **`Notification` sem `TerminalAt` e sem `ApplicationId` indexado:** `Notifications.cs` só tem `SentAt?`; notificações que viram `Dead` (`NotificationDispatcher.cs:110, 136`) não gravam instante terminal, impossibilitando calcular "90 dias após transição terminal" (`M8_SPEC.md:40`). E o enum `DeliveryStatus` não possui valor `Expired`. Além disso, `Notification` não tem coluna `ApplicationId` (só dentro de `PayloadJson`), então purgar "notificações derivadas" por candidatura (`M8_SPEC.md:38`) exigiria varredura completa da tabela.
5. **Expurgo de `AuditEvent > 2 anos` ausente em `AncillaryRetention` (`M8_SPEC.md:89`):** `:41` define retenção de 2 anos, mas `:89` só menciona limpeza de `Ip` após 90 dias.
6. **Campos de `ApplicationUser` / Identity:** `DisplayName` é `NOT NULL` (`ApplicationDbContext.cs:64`), `PhoneNumber`, `AspNetUserClaims`, `AspNetUserLogins` e `AspNetUserTokens` precisam de limpeza explícita.

**Correção concreta:**
- Incluir `JobFavorites`, `NotificationPreferences` e `AspNetUserClaims`/`Logins`/`Tokens` no expurgo da conta (`DeletionExecutor`).
- Em `OrganizationInvitation`: adicionar índice em `NormalizedEmail`; na exclusão do titular, revogar `Pending` e substituir `Email`/`NormalizedEmail` por placeholder não-reversível único (ex.: `deleted-{id:N}@deleted.invalid` / `DELETED-{ID:N}@DELETED.INVALID`) em **todos** os status (`Pending`, `Accepted`, `Revoked`, `Expired`) onde `NormalizedEmail == user.NormalizedEmail || AcceptedByUserId == userId`.
- Para entrevistas abertas em orgs ainda ativas onde o usuário excluído era `InterviewParticipant`: desativar seus `InterviewSlot`s (`IsActive = false`) e cancelar a entrevista se ele era `Lead` (notificando candidato e painel via outbox) — ou exigir tratamento explícito antes de anonimizar `DisplayName` para `"Deleted User"`.
- Em `Notification`: adicionar `TerminalAt?` (preenchido ao atingir `Sent` ou `Dead`, com `AncillaryRetention` transicionando linhas `Pending`/`Failed` presas há >7 dias para `Dead` com `TerminalAt = now`, jamais tocando `Processing` com `LockedUntil >= now`), e índice parcial `("TerminalAt") WHERE "TerminalAt" IS NOT NULL`. Documentar que notificações de recrutadores não contêm PII (apenas UUIDs/códigos) e seguem o expurgo de 90 dias (dispensando scan em `PayloadJson` na purga de candidatura de 12 meses).
- Incluir explicitamente no `AncillaryRetention` o `DELETE` em lotes de `AuditEvents WHERE "At" <= now - 2 anos`.

**Teste de regressão:** após exclusão, 0 linhas em `JobFavorites`, `NotificationPreferences`, `Notifications` (do titular), `AspNetUserClaims/Logins/Tokens`; e-mail canário ausente em `OrganizationInvitations` em qualquer status; `Notification` `Dead` há 91 dias purgada, `Processing` com lease válido preservada; `AuditEvent` com >2 anos purgado.

---

### I3 — `GET /api/organizations/{orgId}/audit-events`: allowlist de ações, isolamento de eventos globais, cursor opaco e índices

**Trechos e evidências:** `M8_SPEC.md:62, 98`; `AuditEvent.cs:11-18`; `ApplicationDbContext.cs:96-104`.

**Lacunas e impacto:**
- `AuditEvent` hoje só tem índice em `At` (sem `(OrganizationId, At DESC, Id DESC)` nem índice parcial `("At") WHERE "Ip" IS NOT NULL`).
- Se eventos globais (`candidate.deletion.*`, `retention.resume.purged`, `retention.ip.cleared`, `storage.key_or_format_error`) receberem `OrganizationId` por engano ou se o endpoint não aplicar allowlist explícita de `Action`, um `OrganizationAdmin` descobriria pedidos de exclusão de titulares ou erros internos de storage.
- `M8_SPEC.md:98` sugere registrar *"org e cursor/request id interno"* no evento `admin.audit.read`; gravar o parâmetro `cursor` vindo do cliente em `AuditEvent.TargetId` (`MaxLength(100)`) cria vetor de truncamento/injeção de texto controlado pelo cliente na tabela de auditoria.
- Um `OrganizationAdmin` que possua candidatura legada na própria org poderia ver eventos (`evaluation.created`, `application.rejected`) sobre o próprio `applicationId`.

**Correção concreta:**
- Definir allowlist estática fechada de ações organizacionais legíveis em `GET /audit-events`; garantir que `candidate.deletion.*`, `retention.resume.purged`, `retention.ip.cleared` e `storage.key_or_format_error` sempre gravem `OrganizationId = null` e fiquem fora da allowlist.
- Criar índices `(OrganizationId, At DESC, Id DESC)` e parcial `("At") WHERE "Ip" IS NOT NULL` em `AuditEvents`.
- Cursor opaco: Base64Url de `(AtUtcTicks, Id)`, tamanho ≤ 128 chars, validado estritamente (`400` se inválido/adulterado), nunca contendo `OrganizationId` nem cláusulas de ordenação; `from`/`to` exigindo offset explícito (UTC), `from <= to`, janela máxima de 90 dias, `SetCommandTimeout(5s)`.
- Em `admin.audit.read`: gravar `TargetType = "Organization"`, `TargetId = orgId.ToString()` (nunca o `cursor` bruto do cliente) e nunca retornar `Ip` no DTO.

**Teste de regressão:** Recruiter → `404`; Org B → `404`; janela > 90 dias ou `from > to` ou cursor adulterado/gigante → `400`; resposta nunca contém campo `ip` nem eventos `auth.*`/`candidate.deletion.*`/`storage.*`; paginação por cursor percorre sem duplicar nem pular eventos com mesmo timestamp.

---

### I4 — Deriva de contrato e auditoria em `OrganizationsController` (`GET /members`, `PATCH/DELETE /members/{id}`) e impacto nos testes M1–M7

**Trechos e evidências:**
- `OrganizationsController.cs:69-79`: `GET /members` retorna array JSON com `Email` (`MemberResponse(Id, UserId, Email, DisplayName, Role, CreatedAt)`), sem filtro `u.IsActive`, sem rate limit e sem teto de linhas; usa checagem imperativa em vez de `[Authorize(Policy = "OrganizationRouteAdmin")]`.
- `AdversarialHarness.cs:147-156` e `RbacAndRateLimitRound2Tests.cs:41`: **toda** a suíte adversarial M1–M7 depende de `GET /members` retornar um array JSON com propriedade `email`.
- `OrganizationsController.cs:95, 113`: audita `"membership.role_changed"` e `"membership.removed"`, divergindo de `M8_SPEC.md:98` (`"admin.member.role_changed"`, `"admin.member.deactivated"`).
- `Program.cs:214`: `membership-write` é hoje IP-only `30/min`, enquanto `M8_SPEC.md:94` especifica `20/min` usuário + `60/min` IP.

**Correção concreta:**
- Decidir explicitamente na spec antes de codificar: **manter** o formato de array e `email` em `GET /members` (necessário para o Admin identificar membros com mesmo `DisplayName`, preservando compatibilidade com M1–M7 e `AdversarialHarness`), **acrescentando** `&& u.IsActive`, `[EnableRateLimiting("members-read")]`, `SetCommandTimeout(5s)` e teto seguro (ex.: `Take(500)` ou paginação documentada se optarem por migrar o contrato e os testes juntos).
- Alinhar os códigos de auditoria (preferir manter `membership.role_changed`/`membership.removed` ou renomear explicitamente para `admin.member.*` atualizando `docs/API_CONTRACTS.md` e a allowlist do `/audit-events`).
- Migrar `membership-write` para `AddUserOrIpPolicy(options, "membership-write", 20, 60, TimeSpan.FromMinutes(1))` e encadear no `GlobalLimiter` (verificando testes de rate limit existentes).

**Teste de regressão:** usuário desativado (`IsActive=false`) não aparece em `GET /members`; Recruiter → `404`; rate limit `members-read` e `membership-write` (usuário + IP); suíte M1–M7 continua verde.

---

### I5 — Governança dos jobs de background: `Testing`, `LastErrorCode` fechado e falhas permanentes (`Failed`) sem operador

**Trechos e evidências:** `M8_SPEC.md:32-33, 87-90`; `Program.cs:138`; `Dispatch.cs:68-80`.

**Lacunas e impacto:**
- Registrar `HostedService`s em `Testing` gera concorrência não-determinística nos testes (M6 e M7 desabilitam o `BackgroundService` em `Testing` e chamam métodos `*OnceAsync` determinísticos).
- Sem lista fechada (enum/constantes) para `DataRequest.LastErrorCode`, há risco de gravar `ex.Message` com PII, e-mail, caminho de disco ou SQL.
- Falta política explícita para `DataRequest` em `Failed` permanente sem operador (não pode marcar `Completed`, não pode ficar em loop quente e não pode deixar dados expostos após `ScheduledFor`).

**Correção concreta:**
- Desabilitar os `BackgroundService`s M8 em `Testing` (seguindo `Program.cs:138` e `Dispatch.cs:68-80`), expondo `DeletionExecutor.RunOnceAsync`, `RetentionPurger.RunOnceAsync` e `AncillaryRetentionService.RunOnceAsync`.
- Fechar `LastErrorCode` em enum/allowlist curta (`db_transient`, `lock_timeout`, `storage_io_error`, `storage_key_error`, `unexpected_error`) — nunca persistir ou logar `ex.Message`/`ex.StackTrace`.
- Como a Fase 0 bloqueia conta/sessões/visibilidade imediatamente no claim, um pedido que caia em `Failed` após `maxAttempts` (ex.: 5 tentativas com backoff exponencial) **já impediu o acesso aos dados**. Emitir métrica/log estruturado de alta severidade (`deletion_failed_total`, `requestId`, `lastErrorCode`, zero PII) + `AuditEvent("candidate.deletion.execution_failed", OrganizationId: null)` e documentar runbook operacional de retomada segura (`Failed → Executing` com `NextAttemptAt = now`, jamais forçando `Completed`).

**Teste de regressão:** `LastErrorCode` nunca contém mensagem de exceção/canários; falha injetada na Fase 2/3 deixa conta inativa, sessões revogadas e pedido recuperável em retry; após 5 falhas → `Failed` e para de entrar em loop quente.

---

### I6 — Provisionamento, backup separado, rotação e bloqueadores de produção do AES-GCM local até M9

**Trechos e evidências:** `M8_SPEC.md:46-48, 120`; `docs/SECURITY.md:53`.

**Lacunas e impacto:**
- Em M8 a chave mestra reside em variável de ambiente/configuração secreta (única KEK/DEK compartilhada por todos os arquivos) e o storage é em disco local single-instance.
- Armazenar a chave no mesmo backup/volume que `Storage:Root` anula a criptografia em repouso; perder a chave sem backup segregado destrói permanentemente todos os currículos; escalar horizontalmente com `LocalFileStorage` corrompe o acesso a arquivos entre instâncias.
- Sob AES-256-GCM com nonce aleatório de 96 bits (NIST SP 800-38D §8.3), o limite seguro de criptografias por chave é `≤ 2^32` invocações (colisão de nonce quebra confidencialidade e autenticidade GCM).

**Correção concreta:**
- Documentar em `docs/SECURITY.md` os **bloqueadores explícitos de deploy em produção até M9**: (1) injeção da chave exclusivamente via secret manager/variável de ambiente protegida (nunca repositório, banco, imagem, bundle ou volume de storage); (2) backup da chave segregado em cofre de segredos e teste periódico de restore em ambiente isolado; (3) restrição operacional a instância única até object storage privado (S3/Blob) em M9; (4) runbook de recriptografia offline controlada usando `PreviousKeys` + limite operacional de rotação bem abaixo de `2^32` arquivos (em M9: KMS + envelope encryption com DEK única por arquivo).

---

### I7 — Rate limits no `GlobalLimiter`, `no-store`, timeouts e teto de paginação

**Trechos e evidências:** `M8_SPEC.md:52, 92-94`; `Program.cs:209-214, 233-236`.

**Lacunas e impacto:**
- Todas as novas políticas (`analytics-read` 60/120, `analytics-job` 30/90, `members-read` 60/120, `audit-read` 60/120, `membership-write` 20/60) precisam ser criadas via `AddUserOrIpPolicy` **e** encadeadas em `options.GlobalLimiter` (`Program.cs:209-212`); omitir qualquer uma no `GlobalLimiter` desativa silenciosamente o teto por IP.
- `M8_SPEC.md:94` cita `page size máximo 100` enquanto M3–M7 padronizam `50`. Fixar teto consistente (`50` ou `100`, documentado em `API_CONTRACTS.md`), `SetCommandTimeout(5s)` em toda consulta de analytics/audit/members e propagação de `CancellationToken`.
- `Program.cs:234` já impõe `Cache-Control: no-store` em `/api/organizations/**` (incluindo `401`/`404`/`429`), o que cobre todas as rotas novas de M8.

**Teste de regressão:** 429 + `Retry-After` + `no-store` em todas as políticas M8 inclusive sob variações de path (`/`, caixa, `;x=1`, `%2F`); teto agregado por IP validado com múltiplas contas (padrão `N2a` em `RbacAndRateLimitRound2Tests.cs:49`).

---

## OPTIONAL

- **O1 — Sem cache de analytics no M8:** dispensar tabela/memória de cache no M8 e usar índices compostos no PostgreSQL (`Applications(OrganizationId, AppliedAt)`, `ApplicationMovements(OrganizationId, JobId, At)`, `ApplicationMovements(OrganizationId, ToStatus, At)`, `Interviews(OrganizationId, CreatedAt, Status)`), evitando superfície de invalidação pós-exclusão e risco de persistir grupos pré-supressão.
- **O2 — Rejeição explícita (`400`) de parâmetros proibidos em analytics:** além de não aceitá-los, rejeitar explicitamente query params como `candidateId`, `applicationId`, `userId`, `email`, `sort`, `minScore` com `400` (padrão `RecruiterApplicationsController.cs:53-54`), tornando o contrato verificável em teste.
- **O3 — Reconciliação de arquivos órfãos pré-commit (`Upload` crash):** se o processo morrer entre `SaveAsync` e `tx.CommitAsync` em `CandidateResumesController.Upload:80-82`, o arquivo fica sem linha no banco; planejar comando/job de auditoria de órfãos (com carência ≥24h sobre `mtime` para não colidir com uploads em voo) em M8/M9.
- **O4 — Guarda de imutabilidade de `AuditEvent` no `ApplicationDbContext`:** adicionar guarda em `ValidateTenantWrites()` bloqueando `Modified`/`Deleted` em `AuditEvent` via ChangeTracker (permitindo apenas os `ExecuteUpdateAsync`/`ExecuteDeleteAsync` condicionados a data do `AncillaryRetention`).

---

## Lacunas de modelo (FKs, índices, estados)

| Entidade | Lacuna identificada no código atual | Recomendação |
|---|---|---|
| `DataRequest` | Sem `Executing`/`Failed`, sem `ExecutionStartedAt`, `AttemptCount`, `LastErrorCode`, `LockedUntil`, `NextAttemptAt`, `Checkpoint`, `RowVersion` (`xmin`); índice único parcial só cobre `Pending` (`ApplicationDbContext.cs:201`) | Adicionar colunas de claim/lease/checkpoint/erro fechado + `RowVersion` (`xmin`); alterar `IX_DataRequests_OnePendingDeletionPerUser` para `WHERE "Type" = 'Deletion' AND "Status" IN ('Pending', 'Executing', 'Failed')`; adicionar índice parcial `("ScheduledFor") WHERE "Type" = 'Deletion' AND "Status" IN ('Pending', 'Executing')` |
| `ResumeFile` | Sem `PurgeStatus`, `PurgeLeaseUntil` e `RetainUntil?`; `CandidateResumesController.Delete` ignora 2 fases; `PendingScanIdsAsync` não filtra `PurgePending` | Adicionar `PurgeStatus` (`Active`/`PurgePending`), `PurgeLeaseUntil?` e índice parcial para purga/lease; opcional `RetainUntil?` apenas como dica (fonte de verdade = `NOT EXISTS Applications` sob `FOR UPDATE`) |
| `Notification` | Sem `TerminalAt?` para `Dead` (`Notifications.cs:54-66`), impedindo marco de 90 dias | Adicionar `TerminalAt?` preenchido em `Sent` e `Dead` (backfill na migration `COALESCE("SentAt", "CreatedAt")` para terminais existentes) + índice parcial `("TerminalAt") WHERE "TerminalAt" IS NOT NULL` |
| `OrganizationInvitation` | Sem índice em `NormalizedEmail` (isolado) para localizar convites do titular cross-org na exclusão; `Email`/`NormalizedEmail` são `NOT NULL` | Adicionar índice `("NormalizedEmail")` e `("Status", "ExpiresAt")`; na exclusão do titular, substituir por placeholder único não-reversível via `ExecuteUpdateAsync` na classe allowlisted |
| `AuditEvent` | Só possui índice em `At` (`ApplicationDbContext.cs:103`); faltam índices para consulta por org e limpeza de IP | Adicionar índices `(OrganizationId, At DESC, Id DESC)` e parcial `("At") WHERE "Ip" IS NOT NULL` |
| `RefreshToken` | FK auto-referencial `ReplacedById` é `Restrict` (`ApplicationDbContext.cs:94`); faltam índices em `ExpiresAt` e `CreatedAt` para `AncillaryRetention` | Adicionar índices `("ExpiresAt")` e parcial `("CreatedAt") WHERE "CreatedByIp" IS NOT NULL`; anular `ReplacedById` antes do `DELETE` em lote (B5) |
| `JobApplication` / `ApplicationMovement` / `Interview` | Faltam índices compostos para analytics e `RetentionPurger` (`RetainUntil`) | Adicionar índice parcial `("RetainUntil", "Id") WHERE "RetainUntil" IS NOT NULL` em `Applications`; índices de suporte a analytics `(OrganizationId, AppliedAt)`, `ApplicationMovements(OrganizationId, JobId, At)`, `ApplicationMovements(OrganizationId, ToStatus, At)`, `Interviews(OrganizationId, CreatedAt, Status)` |

---

## Conflitos com M1–M7

1. **M2/M4 `JobApplication.ResumeFileId` (`NOT NULL`, `Restrict`) + `ResumeFile → CandidateProfile` (`Cascade`) × `M8_SPEC.md:35` (B1):** impede apagar `ResumeFile`/`CandidateProfile` se `JobApplication` for mantida.
2. **M4/M5/M6/M7 guards no `ApplicationDbContext` (`ValidateTenantWrites`, `EnsureAssessmentImmutability`, `EnsureM7Guards`) e allowlist de `LayerDependencyTests` × jobs M8 (B1):** mutações/deleções cross-tenant e de histórico/entrevistas/convites/respostas quebram se feitas via ChangeTracker ou fora da allowlist.
3. **M1 `OrganizationsController.Create:34` (não valida `user.IsActive`) × `DeletionExecutor` (B2):** permite corrida de criação de organização ativa órfã durante a exclusão da conta.
4. **M2 `CandidateDataRightsController.CancelDeletion:114-120` (sem lock/update condicionado) × `DeletionExecutor` (B2):** permite sobrescrever `Executing → Cancelled`.
5. **M7 ordem global de locks (`SECURITY.md:181`) e `InterviewService.cs:252` (`SlotScope` após `Interview`) × `M8_SPEC.md:80, 88` (B2):** `RetentionPurger` travando `Applications` antes de `Organizations`/`Job` e `DeletionExecutor` omitindo `Job FOR SHARE` criam ciclos de deadlock.
6. **M2 `LocalFileStorage.DeleteAsync:42-44` (engole `IOException`) e `CandidateResumesController.Delete:147-150` (deleção imediata) × protocolo 2 fases e `DeletedAt + 90 dias` (B3).**
7. **M2 `CandidateResumesController.Download:119-128` (sem SHA-256) e M4 `ResumeScanService.cs:47-54` × AES-GCM / zero bytes parciais (B4).**
8. **M4 `JobsController.cs:194` (sobrescreve `RetainUntil` em `Closed → Archived`) e M1 `RefreshToken.ReplacedById` (`Restrict`) × políticas de retenção M8 (B5).**
9. **M5 `JobApplication.StageEnteredAt` (sobrescrito a cada etapa) e M4 `Withdraw` (sem `ApplicationMovement`) × cálculo de `stage-times` (I1).**
10. **M1 `OrganizationsController` (`GET /members` com `email` usado por `AdversarialHarness`, ações `membership.*`, `membership-write` IP-only 30/min) × `M8_SPEC.md:60, 94, 98` (I4).**

---

## Respostas às 9 perguntas da spec

1. **`k=5` com os períodos e dimensões permitidos impede reconstrução por consultas repetidas, grupos complementares ou combinação de métricas? Há necessidade de k maior ou de atraso/ruído adicional?**
   **Não isoladamente.** Mesmo com `k=5`, há 4 vetores de reconstrução no desenho atual: (a) **janelas móveis em tempo real** (`T` vs `T+5min` isola 1 novo evento); (b) **subtração entre períodos aninhados** (`90d − 30d` revela 1 registro na faixa `[31..90]`); (c) **diferenciação algébrica da média exata** (`n₂·mean₂ − n₁·mean₁` revela a duração exata de 1 candidato); e (d) **subtração estrutural** (`overview − sum(jobs/{jobId}/funnel)` e célula única suprimida dentro de partição com total conhecido). Aumentar `k` para 10 **não** resolve diferenciação (`10` vs `11` continua vazando `1`), e ruído de privacidade diferencial degrada excessivamente a utilidade para organizações pequenas. Considerando o modelo de ameaça real (Recruiter/Admin já acessam candidaturas individuais da própria org em M4/M5, **exceto** a própria candidatura/vaga concorrente), a correção proporcional para M8 é: (1) bloquear membro-candidato com `404` em `jobs/{jobId}/funnel|stage-times` e excluir `CandidateUserId == actor` dos agregados da org; (2) fixar **atraso por fechamento de dia UTC** (`[D−N, D)`, excluindo o dia corrente); (3) aplicar **supressão complementar formal** (inclusive quando a soma das células suprimidas for `1..4`); (4) contar sempre `COUNT(DISTINCT CandidateUserId) >= 5`; (5) priorizar mediana arredondada em `stage-times` (evitando `mean` exato em ponto flutuante); e (6) documentar em `docs/SECURITY.md` o risco residual de `90d − 30d` e `overview − sum(jobs)`.

2. **É aceitável manter `ApplicationEvent`/movimentos desidentificados para métricas e integridade, ou a exclusão deve apagar candidaturas inteiras quando a relação não puder ser provadamente irreversível?**
   **Deve apagar candidaturas inteiras e todos os filhos (ver B1).** No código atual, manter `JobApplication` com `ApplicationEvent`/`ApplicationMovement` é simultaneamente **inviável por FK** (`JobApplication.ResumeFileId` é `NOT NULL` + `Restrict` → impede apagar `ResumeFile` e `CandidateProfile`) e **insuficiente em privacidade** (`CandidateUserId` preserva correlação cross-org ao mesmo `AspNetUsers.Id` de auditoria/memberships; `WithdrawReason`, `ResumeSha256`, `IdempotencyKey` e timestamps correlacionáveis permanecem; e a UI de recrutador em `RecruiterApplicationsController` quebra sem `ResumeFile`/`CoreSnapshot`). Apagar a subárvore completa em ordem de FK resolve integridade, privacidade e reutiliza a mesma rotina do `RetentionPurger`.

3. **A estratégia de anonimizar `ApplicationUser` preservando chaves referenciadas e desativando orgs sem outro Admin mantém todas as invariantes de Membership, autoria e FK sem permitir reativação ou correlação indevida?**
   **Sim, desde que fechadas 5 lacunas (B2, B5, I2):** (a) corrigir `OrganizationsController.Create:34` para rejeitar `!user.IsActive` sob `AspNetUsers FOR UPDATE` (fechando o TOCTOU de org órfã ativa); (b) executar a desativação da conta (`IsActive = false`, novo `SecurityStamp`, revogação de todos `RefreshTokens`) **antes** de varrer orgs/memberships em loop até vazio; (c) ao desativar uma org sem outro Admin, fechar vagas abertas, cancelar entrevistas/assessments abertos, revogar convites pendentes e preencher `RetainUntil` nas candidaturas da org (evitando retenção infinita de terceiros); (d) limpar todos os campos de `AspNetUsers` (`Email = null`, `NormalizedEmail = null`, `UserName = "deleted-{id:N}"`, `DisplayName = "Deleted User"`, `PhoneNumber = null`, `PasswordHash` aleatório irrecuperável, `LockoutEnd = MaxValue`) e apagar `AspNetUserClaims/Logins/Tokens` (impedindo login, refresh e reativação, e liberando o e-mail para eventual novo cadastro independente); e (e) desativar `InterviewSlot`s e tratar papel `Lead` em entrevistas abertas de orgs que permaneceram ativas. O UUID preservado em `CreatedByUserId`/`ByUserId` continua sendo um pseudônimo interno de integridade/auditoria (nunca exposto como "anônimo" absoluto, como a própria spec corretamente adverte).

4. **A sequência de locks proposta é compatível com todos os fluxos atuais e elimina ciclos entre Organizations, advisory(user), Application, Interview e Notification? Quais corridas requerem teste adversarial adicional?**
   **É compatível após 4 correções obrigatórias (B2):** (1) no `RetentionPurger`, substituir o `FOR UPDATE SKIP LOCKED` inicial em `Applications` (`M8_SPEC.md:88`) por leitura `AsNoTracking` de IDs seguida de transação curta em ordem global estrita `Organizations FOR SHARE → Job FOR SHARE → Application FOR UPDATE SKIP LOCKED`; (2) no `DeletionExecutor`, incluir `Job FOR SHARE` antes de `Application FOR UPDATE` (evitando ciclo com `JobsController.Close/Archive`) e **nunca** adquirir `AdvisoryLocks.SlotScope` antes de `Application` (pois `InterviewService.cs:252` adquire `SlotScope` após `Interview`); (3) nunca atualizar `AspNetUsers` na mesma transação que segura locks de `Organizations`/`Job`/`Application`; (4) serializar `CancelDeletion` × `DeletionExecutor` com `UPDATE` condicionado ao estado/`FOR UPDATE` em `DataRequest`. **Corridas adversariais obrigatórias:** `CancelDeletion × DeletionExecutor.Claim`; `OrganizationsController.Create × DeletionExecutor`; `InvitationAccept × DeletionExecutor`; `Remove/ChangeRole (outro admin) × DeletionExecutor`; `DeletionExecutor × DeletionExecutor` (2 instâncias); `RetentionPurger × PipelineService.Move × JobsController.Close`; `CandidateResumesController.Delete × ApplyAsync × RetentionPurger`; `AncillaryRetention × AuthService.RefreshAsync`.

5. **O protocolo de duas fases para apagar binário local é seguro diante de falha entre storage e banco, nova candidatura, leitura concorrente e múltiplas instâncias?**
   **Não na forma atual, mas torna-se seguro com as correções de B3.** Hoje falha porque: (a) `LocalFileStorage.DeleteAsync:42-44` engole `IOException`/`UnauthorizedAccessException`, permitindo que a fase 3 apague o registro no banco deixando o binário órfão no disco; (b) `ResumeFile` não possui `PurgeStatus`/`PurgeLeaseUntil`; (c) `CandidateResumesController.Delete` ignora as 2 fases; e (d) `ResumeScanService` e downloads não filtram `PurgePending`. Com: Fase 1 (`ResumeFile FOR UPDATE SKIP LOCKED` + checagem `DeletedAt IS NOT NULL AND NOT EXISTS Applications` → `PurgePending` + lease → commit) → Fase 2 (`storage.DeleteAsync` idempotente se ausente e lançando `StorageException` em erro real de I/O) → Fase 3 (`DELETE FROM ResumeFiles WHERE PurgeStatus='PurgePending'`), o protocolo resiste a crash entre storage e DB, bloqueia nova candidatura (`ApplyAsync` exige `DeletedAt IS NULL AND PurgeStatus='Active'` sob `FOR SHARE`), elimina leituras concorrentes e suporta múltiplas instâncias sem trabalho duplicado.

6. **AES-256-GCM com chave por configuração local atende ao escopo de M8? Quais requisitos de provisionamento, backup separado, rotação e recuperação de chave devem bloquear deploy até M9?**
   **Sim, atende ao escopo de M8 (single-instance / dev / staging controlado)** desde que implementados os controles de B4: `AAD = magic || version || keyIdLen || keyId || storageKey`, descriptografia autenticada integral em memória antes de retornar bytes (zero bytes parciais), verificação de tamanho + SHA-256 em `CandidateResumesController.Download` e `ResumeScanService`, escrita atômica via temporário privado (`0600`), fail-closed na inicialização fora de Dev/Testing, e proibição de fallback para plaintext. **Requisitos que devem bloquear deploy em produção até M9:** (1) provisionamento da chave exclusivamente via secret manager/env (nunca no código, banco, imagem, bundle ou mesmo volume do storage); (2) backup segregado da chave em cofre separado + teste comprovado de recuperação (perda da chave = perda irreversível de todos os currículos); (3) garantia de instância única de API (sem escalonamento horizontal enquanto o storage for disco local); (4) runbook documentado de recriptografia offline via `PreviousKeys` e monitoramento de volume bem abaixo do limite NIST SP 800-38D (`2^32` arquivos por chave com IV aleatório de 96 bits), migrando em M9 para object storage privado + KMS com envelope encryption (DEK única por arquivo).

7. **Os prazos de 30 dias para IP em RefreshToken, 90 dias para IP em AuditEvent e 2 anos para eventos de auditoria são tecnicamente seguros e proporcionais? Que retenção operacional mínima deve ser mantida para replay, resposta a incidente e investigação?**
   **Sim, são tecnicamente seguros e proporcionais** (mantendo a ressalva de que não constituem atestado jurídico de conformidade LGPD):
   - **`RefreshToken` (IP: 30d da criação; linha: `ExpiresAt + 30d`):** a vida útil absoluta da família é 14 dias (`AuthService.cs:27`). Manter a linha até `ExpiresAt + 30d` preserva integralmente a detecção de replay (`AuthService.cs:79-85` precisa da linha consumida durante toda a validade da família de 14 dias) mais 30 dias de janela forense; limpar `CreatedByIp` após 30d cobre a vida útil completa da sessão + 16 dias de resposta a incidente. **Retenção operacional mínima:** jamais apagar linhas de `RefreshToken` antes de `ExpiresAt` (quebraria detecção de replay de família ativa!) e corrigir a FK `ReplacedById` (`Restrict`) antes do `DELETE` (B5).
   - **`AuditEvent.Ip` (90 dias):** janela operacional padrão para resposta a incidentes, detecção de credential stuffing e investigação de abuso, minimizando persistência prolongada de IP. **Mínimo operacional:** ≥30 dias (alinhar também logs de proxy reverso/edge/SIEM fora do banco!).
   - **`AuditEvent` sem IP (2 anos):** proporcional para trilha administrativa contendo apenas IDs e códigos allowlisted (sem PII direta). Lembrar de implementar o expurgo >2 anos no `AncillaryRetention` (I2).

8. **Os estados, checkpoints e retentativas de exclusão são recuperáveis após crash sem expor dados após `ScheduledFor`, e o que deve acontecer com falhas permanentes sem operador?**
   **Serão recuperáveis após as correções de B2 e I5:** (a) **proteção imediata após `ScheduledFor`:** a Fase 0 (claim + `IsActive = false` + novo `SecurityStamp` + revogação de todos `RefreshTokens` + `CandidateProfile.Visibility = Private`) executa na primeira transação atômica — portanto, mesmo se um crash ou falha de I/O interromper fases seguintes, a conta já está bloqueada e o perfil ocultado no instante do vencimento; (b) **recuperação pós-crash:** `Executing` carrega `LockedUntil` (lease de 5 min), `NextAttemptAt` e `Checkpoint` explícito por fase; **nunca** voltar `Executing` para `Pending` em falha transitória (evita que `CancelDeletion` cancele pedido já parcialmente destruído); (c) **falhas permanentes (`Failed`) sem operador:** após esgotar `maxAttempts` (ex.: 5 tentativas com backoff exponencial), parar o loop quente, **nunca** marcar `Completed`, manter a conta desativada/isolada, emitir métrica/alerta de severidade alta (`deletion_failed_total`, `requestId`, `lastErrorCode` fechado, zero PII) + `AuditEvent("candidate.deletion.execution_failed", OrganizationId: null)`, e disponibilizar re-enfileiramento operacional seguro (ou reexecução controlada após correção da causa raiz, ex. permissão/disco).

9. **Quais dados de `Interview`, `Notification`, `OrganizationInvitation`, `AssessmentAssignment` e campos livres de eventos ainda precisam de expurgo ou anonimização explícita além da lista desta spec?**
   Checklist completo validado contra `ApplicationDbContext.cs`:
   - **`Interview` / `InterviewParticipant` / `InterviewSlot`:** `Location`, `MeetingUrl`, `CandidateUserId`, slots e participantes são apagados com as candidaturas do titular; **adicional necessário:** quando o titular atuou como **entrevistador** (`InterviewParticipant`/`InterviewSlot`) em org que permanece ativa, desativar seus `InterviewSlot`s e cancelar entrevistas abertas onde ele era `Lead` (evitando bloqueio permanente de agenda e `400` no reagendamento).
   - **`Notification` e `NotificationPreference`:** apagar todas as `Notifications` onde `RecipientUserId == userId` **e** todas as `NotificationPreferences` do titular (esquecidas na spec, FK `Restrict`); adicionar `TerminalAt?` para expurgo de `Dead` após 90 dias. Notificações enviadas a terceiros (recrutadores) têm apenas UUIDs/códigos no `PayloadJson` e expiram em 90 dias.
   - **`OrganizationInvitation`:** `Email` e `NormalizedEmail` (`NOT NULL`, protegidos por `EnsureM7Guards`) devem ser anonimizados com placeholder único não-reversível em **todos** os status (`Pending` revogado, `Accepted`, `Revoked`, `Expired`) associados ao e-mail ou `AcceptedByUserId` do titular (não só `Pending`/`Accepted`).
   - **`AssessmentAssignment` (+ filhos):** além de `AssessmentAnswer.Text`, `AssessmentAnswerOption` e `AssessmentResult`, a exclusão da candidatura elimina também `SubmitIdempotencyKey`, `SubmitBodyHash` e metadados de aceite; quando o titular atuou como recrutador (`AssignedByUserId`, FK `Restrict`), o vínculo permanece apontando ao `ApplicationUser` anonimizado.
   - **`JobApplication`, eventos, perfil e auth:** `JobApplication.WithdrawReason` (texto livre ≤ 300 chars, omitido na spec!), `CoverLetter`, `CoreSnapshot`/`DetailsSnapshot`/`ContactSnapshot`, `ResumeSha256`, `IdempotencyKey`, `IdempotencyBodyHash`; `ApplicationMovement.Note` (≤ 500 chars); `Evaluation.Comment` e `CriteriaScoresJson`; `ApplicationNote.Text`; `JobFavorite` (esquecido na spec, FK `Restrict`); `ResumeFile.OriginalFileName` (PII) e hashes; `AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens`, `ApplicationUser.DisplayName` (`NOT NULL` → `"Deleted User"`), `PhoneNumber`, `Email`, `UserName`; e `AuditEvent` (> 2 anos). Notas/avaliações/histórico de vaga (`JobStatusHistory.Reason`) escritos pelo titular **como recrutador** sobre terceiros em org ativa permanecem sob a retenção da vaga/candidatura daquele terceiro, com autoria referenciando apenas o `ApplicationUser` anonimizado.

---

## Tabela resumo de testes adversariais mínimos (`Adversarial/M8`)

`Adversarial/M8` deve cobrir, no mínimo: matriz RBAC/IDOR de analytics, `/members` e `/audit-events` (Recruiter, Admin, Candidate, PlatformAdmin, org inativa, org/job cruzados, membro-candidato da vaga → `404` uniforme) (I1, I3, I4); k-anonimato com `0/1/4/5/6` candidatos distintos (inclusive 1 candidato com 6 eventos/entrevistas → suprimido), supressão complementar (1 célula suprimida ou soma suprimida `< 5`), janela UTC fechada (evento do dia corrente fora), ausência de PII/ids/texto/canários em JSON/logs e rejeição de parâmetros proibidos (I1, O2); exclusão completa com todas as 20 FKs `Restrict` (`CandidateProfile`, 6 coleções, `ResumeFile` ativo e soft-deleted, `JobApplication`+movimentos/eventos/notas/avaliações/assessments/entrevistas/slots, `JobFavorite`, `Notification`, `NotificationPreference`, `OrganizationInvitation` em todos os status, `AspNetUserClaims/Logins/Tokens`) + `LayerDependencyTests` (B1, I2); corridas determinísticas `CancelDeletion × Claim`, falha transitória pós-Fase 0 bloqueando cancelamento e login, `OrganizationsController.Create × DeletionExecutor` sem org órfã, `RetentionPurger × Move × Close` sem `40P01`, crash pós-claim recuperado pós-lease (B2, I5); protocolo 2 fases do binário com falha injetada de `IOException` em `storage.DeleteAsync` (linha não apagada), retry concluindo limpeza, crash entre Fase 2 e 3, currículo ativo não-corrente preservado e scanner ignorando `PurgePending` (B3); AES-256-GCM round-trip, nonce distinto, adulteração de ciphertext/tag/nonce/header e troca de arquivo (`AAD`), bloqueio de plaintext legado, zero bytes parciais, recálculo SHA-256 em `CandidateResumesController.Download` e `ResumeScanService`, limpeza de `.tmp-*`, e startup fail-closed sem chave fora de Dev/Testing (B4); desativação de org pelo último admin fechando vagas abertas e preenchendo `RetainUntil`, `Closed → Archived` preservando `RetainUntil`, purga em lote de cadeia `RefreshToken.ReplacedById`, expurgo de `Notification` `Dead` (90d, preservando `Processing` com lease) e `AuditEvent` (>2 anos, IP >90d) (B5, I2); cursor opaco/janela 90d/allowlist/ausência de `Ip` em `/audit-events` (I3); rate limits encadeados (usuário + IP) com sondagens de path e `Cache-Control: no-store` central (I4, I7).
