# M6 — Reverificação independente (`f0d8f9e`) e revisão geral de código de segurança

**Escopo:** revisão somente leitura de `git show f0d8f9e -- src/` (fechamento de `M5-I1`, `M5-I2` e `M6-ADV-001..005`) e revisão geral de código do M6 (`QuestionnairesController`, `QuestionnaireService`, `ApplicationAssessmentsController`, `AssessmentAssignmentService`, `CandidateAssessmentsController`, `CandidateAssessmentService`, `CandidateAssessmentQueries`, `AssessmentExpiryService`, `Questionnaires.cs`, `Assignments.cs`, `ApplicationDbContext.cs` e migration `20261201145709_AddAssessmentsM6.cs`), confrontadas com `docs/M6_SPEC.md`, `docs/security/M6_DESIGN_REVIEW.md`, `docs/security/M5_CODE_REVIEW.md`, `docs/API_CONTRACTS.md`, `docs/SECURITY.md` e `docs/QA_REPORT.md`. Nenhum arquivo em `src/` ou `tests/` foi alterado.

---

## Veredito e resumo por severidade

- **Reverificação de `f0d8f9e`:** `M5-I1`, `M5-I2`, `M6-ADV-002`, `M6-ADV-003`, `M6-ADV-004` e `M6-ADV-005` estão **fechados sem regressão**; `M6-ADV-001` está **fechado para a mesma `VersionId`**, porém permanece um vetor residual por versão irmã clonada do mesmo questionário (registrado como **I1** abaixo). Nenhum afrouxamento de RBAC e nenhuma violação da ordem global de locks de `docs/SECURITY.md`.
- **BLOCKER:** **0**
- **IMPORTANT:** **2** — (**I1**) vazamento de gabarito/enunciados via versão irmã clonada do mesmo `Questionnaire` (`v2` clonada de `v1`) + TOCTOU na checagem `TakesVersionAsync` fora da transação em `QuestionnairesController.CreateDraft`; (**I2**) `QuestionnaireService.CreateAsync` valida o teto de 100 questionários por organização e a membership sem adquirir `Organizations FOR UPDATE`, permitindo ultrapassar o teto sob concorrência.
- **OPTIONAL:** **5** — (**O1**) `GET /api/candidates/me/assessments` executa `ExpireDueAsync(now, 50)` global cross-tenant em toda leitura `GET`; (**O2**) `400` antes de `404` em `ApplicationAssessmentsController.List` (`sort`/`minScore`) e `CandidateAssessmentsController.Submit` (`Idempotency-Key > 64`) + ausência de rejeição de `char.IsControl` em `Idempotency-Key` no `Submit`; (**O3**) `Questionnaire.ArchivedAt` não verificado em `ReplaceDraftAsync`/`PublishAsync`; (**O4**) warning de compilação `CS9107` em `ApplicationAssessmentsController.cs:24`; (**O5**) N+1 em `CandidateAssessmentQueries.ExportOwnAsync` e trade-off do teto de 200 atribuições abertas por org sem lock global.

---

## Parte 1 — Reverificação do commit `f0d8f9e`

### Matriz de fechamento

| Item | Status | Evidência em `f0d8f9e` |
|---|---|---|
| **M5-I1** (`IsOwnedBy` / `CandidateUserId != actor` em listagens e contagens) | **FECHADO** | Filtrado em `PipelineController.cs:60` (contagens e cartões), `RecruiterApplicationsController.cs:69` (`List`), `JobStagesController.cs:36,97` (`List` e `CountsAsync`). Varredura completa de `db.Applications`/`Db.Applications` em `src/TalentFlow.Api/Controllers/` e `src/TalentFlow.Infrastructure/Services/` confirma que nenhuma rota de leitura/contagem/ação de recrutador expõe a própria candidatura do ator (`JobStageService.cs:85,100` mantém propositalmente todas as candidaturas para proteger invariantes de remoção/reordenação de etapas). Bônus: `M5-O1` também foi fechado em `EvaluationsController.cs:181` e `ApplicationNotesController.cs:79,105`. |
| **M5-I2** e **M6-ADV-005** (parser central de enum sem `+`/`-`/dígitos/vírgula) | **FECHADO** | `JobApiSupport.TryParseNamedEnum<T>` (`JobApiSupport.cs:20-28`) agora exige `!string.IsNullOrEmpty(text) && text.All(char.IsAsciiLetter) && Enum.TryParse(...) && Enum.IsDefined(parsed)`. Varredura de `Enum.TryParse`/`Enum.Parse` em todo `src/` (M1–M6) confirma **zero** parsers fora do helper central: `OrganizationsController.cs:159`, `CandidateProfileController.cs:96` e `CandidateCollectionsController.cs:90` foram migrados para `JobApiSupport.TryParseNamedEnum`. Todos os enums do domínio usam exclusivamente letras ASCII. |
| **M6-ADV-001** (membro com atribuição própria lendo gabarito/enunciados/nota) | **FECHADO para a mesma `VersionId`** *(resíduo em **I1**)* | `ApplicationAssessmentsController.Get` (`lines 73-76`) passou a checar se o ator possui atribuição da mesma `assignment.VersionId` e retorna `404` uniforme, alinhando-se a `QuestionnairesController.GetVersion` (`line 117`), `CreateDraft` (`line 101`) e `AssessmentAssignmentService.AssignAsync` (`lines 63-65`). `GET /questionnaires` (`List`) e `GET /questionnaires/{id}` (`Get`) devolvem apenas metadados/resumos (`VersionSummary`), sem enunciados, opções, `isCorrect` ou `points`. **Porém, ver I1 para o bypass via versão irmã clonada (`v2` de `v1`) e TOCTOU em `CreateDraft`.** |
| **M6-ADV-002** (TOCTOU de rebaixamento de Admin / remoção de membership sob lock) | **FECHADO** | `QuestionnaireService` introduziu `ActorAllowedAsync(orgId, actor, adminOnly, ct)` (`lines 172-175`) chamado **após** adquirir o lock `FOR UPDATE` em `CreateDraftAsync` (`adminOnly: false`), `ReplaceDraftAsync` (`false`), `DiscardDraftAsync` (`false`), `ArchiveAsync` (`true`) e `TransitionAsync` (`PublishAsync`/`RetireAsync`, `true`). Sob `READ COMMITTED`, o rebaixamento/remoção comitado antes da liberação do lock é enxergado e bloqueado com `404`. |
| **M6-ADV-003** (ordem `404 → 428/412 → 409 → 400` em `PUT /versions/{versionId}`) | **FECHADO** | `QuestionnairesController.Replace` (`lines 130-132`) passa `() => ToDrafts(request.Questions)` de forma lazy para `QuestionnaireService.ReplaceDraftAsync` (`line 84`), que só executa o parse do corpo após validar `404`, `428`/`412` e `409 version_not_draft`. |
| **M6-ADV-004** (`sort`/`minScore` em listagens relacionadas a assessments) | **FECHADO** | `RecruiterApplicationsController.List` (`lines 51-54`) rejeita `sort != "appliedAt"` e `minScore != null` com `400`; `ApplicationAssessmentsController.List` (`lines 51-53`) rejeita qualquer `sort` ou `minScore` com `400`; `PipelineController.Kanban` já rejeitava. |

### Verificação cruzada de RBAC vs `docs/API_CONTRACTS.md`
- **Nenhum afrouxamento encontrado.** Todas as rotas administrativas do M5 (`hire`, `reopen`) e do M6 (`POST /questionnaires/{id}/archive`, `POST .../versions/{vId}/publish`, `POST .../versions/{vId}/retire`) mantêm `[Authorize(Policy = "OrganizationRouteAdmin")]` no controller **e** revalidação de `OrganizationRole.OrganizationAdmin` após o lock dentro da transação. Rotas de candidato do M6 exigem `[Authorize(Roles = "Candidate")]` (`PlatformAdmin` → `403`). Todas as rotas organizacionais exigem `OrganizationRouteMember` (`404` uniforme para outsider, outra org, `PlatformAdmin` e `Recruiter` em rota Admin).

### Verificação cruzada de ordem de locks vs `docs/SECURITY.md:153`
- Ordem declarada: **`advisory(user) → Job → Application → Questionnaire → Version → Assignment`** (`AspNetUsers` nunca travada fora de `AuthService`/`OrganizationsController.Create`).
- Conferência de todos os fluxos M6:
  - `CandidateAssessmentService.RunAsync`: `advisory(AssessmentScope, user)` → `Job FOR SHARE` → `Application FOR UPDATE` → `Assignment FOR UPDATE`.
  - `AssessmentAssignmentService.AssignAsync`: `Job FOR SHARE` → `Application FOR UPDATE` → `Questionnaire FOR SHARE` → `Version FOR SHARE` → `INSERT Assignment`.
  - `AssessmentAssignmentService.CancelAsync`: `Job FOR SHARE` → `Application FOR UPDATE` → `Assignment FOR UPDATE`.
  - `PipelineService` (`Reject`/`Hire`): `Job FOR SHARE` → `Application FOR UPDATE` → `CancelOpenAssignmentsAsync` (`UPDATE Assignment`).
  - `ApplicationService.WithdrawAsync`: `Application FOR UPDATE` → `CancelOpenAssignmentsAsync` (`UPDATE Assignment`).
  - `QuestionnaireService`: `Questionnaire FOR UPDATE` (`CreateDraft`, `Archive`) ou `Questionnaire FOR SHARE → Version FOR UPDATE` (`ReplaceDraft`, `DiscardDraft`, `Publish`, `Retire`).
  - `CandidateAssessmentQueries.ExpireAsync`: `UPDATE ... WHERE Id IN (SELECT ... FOR UPDATE SKIP LOCKED)` (nunca bloqueia nem inverte ordem).
- **Zero ciclos ou inversões detectadas.**

---

## Parte 2 — Revisão geral de código do M6 (Achados)

### IMPORTANT

#### I1 — Vazamento de gabarito/enunciados via versão irmã clonada do mesmo `Questionnaire` e TOCTOU em `CreateDraft`

**Evidência:**
- `src/TalentFlow.Api/Controllers/QuestionnairesController.cs:188-192`:
  ```csharp
  private async Task<bool> TakesVersionAsync(Guid versionId, CancellationToken ct)
  {
      var actor = this.UserId();
      return await db.AssessmentAssignments.AsNoTracking().AnyAsync(a => a.VersionId == versionId
          && db.Applications.Any(x => x.Id == a.ApplicationId && x.CandidateUserId == actor), ct);
  }
  ```
- `src/TalentFlow.Api/Controllers/ApplicationAssessmentsController.cs:73-76` e `src/TalentFlow.Infrastructure/Services/AssessmentAssignmentService.cs:63-65`: usam o mesmo predicado restrito a `a.VersionId == versionId`.
- `src/TalentFlow.Api/Controllers/QuestionnairesController.cs:96-105`: em `CreateDraft`, `sourceId` é consultado e passado para `TakesVersionAsync(source, ct)` **antes** de `service.CreateDraftAsync` abrir transação e travar `Questionnaire FOR UPDATE`.

**Impacto:**
1. **Bypass direto do bloqueio de gabarito por versão irmã clonada:** `POST /questionnaires/{Q}/versions` cria `v2` (Draft) como **cópia integral** das perguntas, opções, `IsCorrect` e `Points` de `v1`. Se um membro `U` (ex-candidato adicionado à org) tem atribuição da versão `v1` (mesmo `Pending`, antes de iniciar o cronômetro) e qualquer colega cria `v2` (Draft ou Published) clonada de `v1`, `TakesVersionAsync(v2)` retorna `false` porque `a.VersionId == v1 != v2`. Com isso, `U` consegue:
   - ler o gabarito completo e os pontos de `v1` via `GET /api/organizations/{orgId}/questionnaires/{Q}/versions/{v2}` (`200 OK`);
   - clonar `v2` (se publicada) via `POST /api/organizations/{orgId}/questionnaires/{Q}/versions` (`201 Created`, recebendo o conteúdo completo no corpo);
   - ler respostas, enunciados e nota de pares que submeteram `v2` via `GET .../applications/{peerApp}/assessments/{peerAssignV2}` (`200 OK`).
2. **TOCTOU em `CreateDraft`:** como `sourceId` é lido fora da transação (sem lock em `Questionnaire`), quando `copyFromVersionId` é omitido (`null`), uma alteração concorrente entre a linha 99 do controller e a linha 53 do `QuestionnaireService.CreateDraftAsync` pode selecionar uma versão de origem diferente da validada em `TakesVersionAsync`.

**Correção sugerida:**
- Estender a checagem de conflito de interesse do nível de `VersionId` para o nível de **`QuestionnaireId`** (qualquer versão pertencente ao mesmo `Questionnaire` em que o ator possua atribuição vinculada à sua candidatura) — tanto em `QuestionnairesController.GetVersion`/`CreateDraft`/`Replace`, quanto em `ApplicationAssessmentsController.Get` e `AssessmentAssignmentService.AssignAsync`.
- Mover a checagem de `CreateDraft` para **dentro** de `QuestionnaireService.CreateDraftAsync`, **após** `LockQuestionnaireAsync` (eliminando o TOCTOU).

**Teste de regressão:**
Candidato `U` recebe atribuição `Pending` de `v1` do questionário `Q` e é adicionado como membro/Admin da org. Outro Admin cria `v2` (Draft) clonada de `v1` (e opcionalmente publica `v2`). Como `U`: `GET /questionnaires/{Q}/versions/{v2}`, `POST /questionnaires/{Q}/versions` (default ou `copyFromVersionId = v2`) e `GET .../applications/{peerApp}/assessments/{peerAssignV2}` devem todos retornar `404` uniforme sem vazar enunciados, `isCorrect` ou `points`; questionário distinto `Q2` não atribuído a `U` continua retornando `200`.

---

#### I2 — Teto de 100 questionários por organização sem lock e TOCTOU em `QuestionnaireService.CreateAsync`

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/QuestionnaireService.cs:25-42`:
  ```csharp
  await using var tx = await db.Database.BeginTransactionAsync(ct);
  if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
  if (await db.Questionnaires.CountAsync(q => q.OrganizationId == orgId && q.ArchivedAt == null, ct) >= AssessmentLimits.MaxQuestionnairesPerOrganization)
      return new(QuestionnaireOutcome.LimitReached);
  ```
  Diferente de `JobsController.Create` (`JobsController.cs:94`), que trava a linha de `"Organizations"` `FOR UPDATE` antes de revalidar o ator e contar as vagas ativas, `CreateAsync` não adquire nenhum lock de serialização por organização.

**Impacto:**
Sob `READ COMMITTED`, quando a organização possui 99 questionários não arquivados, N requisições `POST /api/organizations/{orgId}/questionnaires` concorrentes passam simultaneamente pelo `CountAsync < 100` e todas são persistidas, violando o teto `MaxQuestionnairesPerOrganization = 100` (`docs/M6_SPEC.md:56`, `docs/API_CONTRACTS.md:318`). Além disso, uma remoção de membership ou desativação de organização concorrente não é serializada contra a criação.

**Correção sugerida:**
Travar a linha da organização (`SELECT * FROM "Organizations" WHERE "Id" = {orgId} AND "IsActive" = TRUE FOR UPDATE`) no início de `QuestionnaireService.CreateAsync`, seguido de `ActorAllowedAsync(orgId, actor, adminOnly: false, ct)` e da contagem `CountAsync`, espelhando exatamente `JobsController.Create` (sem risco de deadlock com a ordem global, pois `Organizations` precede `Job → Application → Questionnaire → Version → Assignment`).

**Teste de regressão:**
Popular 99 questionários não arquivados na org e disparar 3 `POST /api/organizations/{orgId}/questionnaires` simultâneos com títulos distintos: exatamente 1×`201 Created`, 2×`409 limit_reached`, 0×`500`, e contagem final no banco exatamente igual a `100`.

---

### OPTIONAL

#### O1 — `GET /api/candidates/me/assessments` executa expiração global cross-tenant em toda leitura `GET`
- **Arquivo:** `src/TalentFlow.Infrastructure/Services/CandidateAssessmentService.cs:37-41` e `src/TalentFlow.Infrastructure/Persistence/CandidateAssessmentQueries.cs:76,95-108`.
- **Detalhe:** `ListAsync` chama `queries.ExpireDueAsync(now, 50, ct)` sem filtrar pelo `userId` do chamador. Isso provoca escrita (UPDATE + 2 DELETEs) em atribuições vencidas de **outras organizações e outros usuários** a cada requisição `GET` (até 120/min por candidato), além de poder deixar uma atribuição vencida do próprio chamador sem expirar na listagem caso existam >50 atribuições globais com `DueAt` anterior.
- **Sugestão:** Escopar a expiração lazy de `ListAsync` apenas às atribuições do próprio `userId` (join com `Applications WHERE CandidateUserId == userId`), deixando o sweep global exclusivamente no `AssessmentExpiryService`.

#### O2 — Ordem `400` antes de `404` em duas bordas e ausência de `char.IsControl` em `Idempotency-Key` no `Submit`
- **Arquivos:** `src/TalentFlow.Api/Controllers/ApplicationAssessmentsController.cs:51-54` e `src/TalentFlow.Api/Controllers/CandidateAssessmentsController.cs:83` / `src/TalentFlow.Domain/Assessments/Assignments.cs:106`.
- **Detalhe:**
  1. Em `ApplicationAssessmentsController.List`, `if (sort is not null)` e `if (minScore is not null)` retornam `400` antes de `ResolveAsync` (`404`), divergindo de `RecruiterApplicationsController.List` (onde `JobExistsAsync` roda antes) e da ordem `404 → 428/412 → 409 → 400`. Não constitui oráculo (ambos IDs válidos e inválidos recebem `400`).
  2. Em `CandidateAssessmentsController.Submit`, `idempotencyKey.Length > 64` retorna `400` antes do `404` de posse, e nem o controller nem `AssessmentAssignment.Submit` rejeitam caracteres de controle (`key.Any(char.IsControl)`), ao contrário de `ApplicationService.ApplyAsync:41`.

#### O3 — `Questionnaire.ArchivedAt` não validado em `ReplaceDraftAsync` e `PublishAsync`
- **Arquivo:** `src/TalentFlow.Infrastructure/Services/QuestionnaireService.cs:71-90, 111-116, 182-191`.
- **Detalhe:** `LockVersionAsync` trava o `Questionnaire` pai `FOR SHARE`, mas não rejeita `parent.ArchivedAt is not null`. Se um questionário com `Draft` aberto for arquivado, ainda é possível editar e publicar esse `Draft` (embora `AssignAsync` continue bloqueando a atribuição com `409 questionnaire_archived`).
- **Sugestão:** Verificar `parent.ArchivedAt is not null` em `ReplaceDraftAsync` e `PublishAsync` retornando `QuestionnaireOutcome.Archived` (`409 questionnaire_archived`).

#### O4 — Warning de compilação `CS9107` em `ApplicationAssessmentsController.cs:24`
- **Arquivo:** `src/TalentFlow.Api/Controllers/ApplicationAssessmentsController.cs:24, 99`.
- **Detalhe:** O parâmetro `TimeProvider time` do construtor primário é repassado para `FeedbackControllerBase(db, time)` e novamente capturado na linha 99 (`time.GetUtcNow()`), gerando `warning CS9107`. Usar a propriedade herdada `Time.GetUtcNow()` elimina o warning.

#### O5 — N+1 em `CandidateAssessmentQueries.ExportOwnAsync` e teto de 200 atribuições abertas sem lock global
- **Arquivos:** `src/TalentFlow.Infrastructure/Persistence/CandidateAssessmentQueries.cs:197-211` e `src/TalentFlow.Infrastructure/Services/AssessmentAssignmentService.cs:81-83`.
- **Detalhe:** `ExportOwnAsync` executa 4 consultas por atribuição submetida dentro de um loop `foreach` sem `SetCommandTimeout(5s)` (mitigado pelo rate limit `candidate-export` 3/h); e o teto de 200 atribuições abertas por organização (`MaxOpenAssignmentsPerOrganization`) não serializa atribuições concorrentes sobre candidaturas distintas (trade-off aceitável para evitar adquirir `Organizations FOR UPDATE` após `Job`/`Application` ou criar contenção global em `AssignAsync`, mas vale manter documentado).


---

## Reverificação 2d0605e

**Escopo:** revisão final somente leitura de `git show 2d0605e -- src/ docs/` cruzada com todas as rotas do M6 (incluindo clonagem e `POST /api/candidates/me/data-export`), com a matriz global de locks e FKs de M1–M6 (`AuthService`, `OrganizationsController`, `JobsController`, `ApplicationDbContext`) e com `docs/SECURITY.md` e `docs/API_CONTRACTS.md`. Nenhum arquivo em `src/` ou `tests/` foi alterado; `dotnet` não foi executado.

### Veredito

- **PASS (0 `BLOCKER`, 0 `IMPORTANT`, 2 `OPTIONAL` novos).**
- **I1 (vazamento de gabarito por versão irmã clonada + TOCTOU em `CreateDraft`):** **FECHADO**, sem bypass residual.
- **I2 (corrida no teto de 100 questionários por organização em `CreateAsync`):** **FECHADO**, sem risco de deadlock com M1–M6.
- **Bônus fechados em `2d0605e`:** **O2** (`404` antes de `400` em `ApplicationAssessmentsController.List:51-55` e `CandidateAssessmentsController.Submit:83-87`, + rejeição de `char.IsControl` em `Idempotency-Key` no domínio `Assignments.cs:106`), **O3** (`Questionnaire.ArchivedAt` rejeitado com `409 questionnaire_archived` em `ReplaceDraftAsync:88` e `PublishAsync:125,161`, mantendo `RetireAsync`/`DiscardDraftAsync` operacionais) e **O4** (`CS9107` removido em `ApplicationAssessmentsController.cs:24,96`). **O1** e **O5** foram formalmente registrados como pendências para o M9 em `docs/ROADMAP.md`.
- **RBAC:** **zero regressão** (políticas `OrganizationRouteMember`, `OrganizationRouteAdmin` e `Roles = "Candidate"` intactas; revalidações pós-lock reforçadas em `CreateAsync`, `CreateDraftAsync` e `ReplaceDraftAsync`).

### Matriz de verificação de `2d0605e`

| Verificação | Status | Evidência concreta |
|---|---|---|
| **I1 — Isolamento de gabarito/enunciados/opções/pontos/nota em TODAS as versões irmãs** | **FECHADO** | Regra centralizada em `src/TalentFlow.Infrastructure/Services/AssessmentAccessRules.cs:14-24` (`TakesQuestionnaireAsync` e `TakesQuestionnaireOfVersionAsync`), verificando qualquer atribuição do ator vinculada a qualquer versão do mesmo `QuestionnaireId` sob o filtro de tenant da organização. Aplicada em: `QuestionnairesController.GetVersion:114` (`404`), `QuestionnaireService.CreateDraftAsync:57` (sob `Questionnaire FOR UPDATE` — fecha o TOCTOU contra `AssignAsync`, que segura `Questionnaire FOR SHARE`), `QuestionnaireService.ReplaceDraftAsync:85` (sob `Questionnaire FOR SHARE → Version FOR UPDATE`), `AssessmentAssignmentService.AssignAsync:63` (sob `Questionnaire FOR SHARE`) e `ApplicationAssessmentsController.Get:73` (`TakesQuestionnaireOfVersionAsync`). |
| **Varredura de bypass residual (clonagem, listagens, candidato, export LGPD)** | **SEM BYPASS** | Conferidas todas as rotas que referenciam entidades M6 (`QuestionnairesController`, `ApplicationAssessmentsController`, `CandidateAssessmentsController`, `CandidateDataRightsController`): `GET /questionnaires`, `GET /questionnaires/{id}`, `POST /archive`, `POST /publish`, `POST /retire`, `DELETE /versions/{vId}` e `GET .../applications/{app}/assessments` nunca retornam enunciados, opções, `isCorrect`, `points`, respostas ou nota. Rotas de candidato (`/api/candidates/me/assessments/**`) usam DTOs explícitos sem `IsCorrect`/`Points`/`ObjectiveScore`/`VersionId`/`OrganizationId` e só retornam perguntas em `InProgress`. `POST /api/candidates/me/data-export` (`CandidateAssessmentQueries.ExportOwnAsync:197-211`) exporta exclusivamente atribuições `Submitted` do próprio `userId`, contendo apenas `Prompt`, `Kind`, texto das opções efetivamente marcadas pelo próprio candidato e `Text` livre — nunca `Pending`/`InProgress`, nunca opções não marcadas, nunca `IsCorrect`, `Points` ou `AssessmentResult`. |
| **I2 — Teto de 100 questionários com `Organizations FOR UPDATE` e análise de deadlock (M1–M6)** | **FECHADO (sem deadlock)** | `QuestionnaireService.CreateAsync:31-35` adquire `SELECT * FROM "Organizations" WHERE "Id" = {orgId} AND "IsActive" = TRUE FOR UPDATE` como **primeiro** lock da transação, revalida `ActorAllowedAsync` e conta `Questionnaires` não arquivados sob o lock (idêntico a `JobsController.Create:94` e `OrganizationsController.LockOrganizationAsync:155`). Análise do grafo de espera em M1–M6 (incluindo FKs implícitas `FOR KEY SHARE`): (1) quando `CreateAsync` aguarda `Organizations(orgId)`, ainda não detém nenhum lock (impossível formar ciclo); (2) após deter `Organizations(orgId) FOR UPDATE`, `SaveChangesAsync` adquire apenas `FOR KEY SHARE` em `AspNetUsers(actor)` (FK `Questionnaires.CreatedByUserId`); as únicas transações que tomam `AspNetUsers FOR UPDATE` são `AuthService` (`RefreshAsync`, `LogoutAsync`, `LogoutAllAsync`, que não tocam `Organizations`) e `OrganizationsController.Create` (que insere uma `Organization` recém-criada e invisível, nunca tocando `Organizations` existentes); (3) transações M3–M6 que tomam `Job`/`Application`/`Questionnaire`/`Version` só executam `INSERT`s com FK em `Organizations(orgId)` no `SaveChangesAsync` final e nunca tomam outro lock após isso, enquanto `CreateAsync` nunca trava `Job`/`Application`/`Questionnaire`/`Version` existentes. Grafo acíclico. |
| **RBAC vs `docs/API_CONTRACTS.md`** | **CONFORME** | Sem afrouxamento: `archive`, `publish` e `retire` mantêm `[Authorize(Policy = "OrganizationRouteAdmin")]` + `ActorAllowedAsync(..., adminOnly: true)` pós-lock; rotas organizacionais mantêm `OrganizationRouteMember`; rotas do candidato mantêm `[Authorize(Roles = "Candidate")]`. |

### Achados da reverificação (`2d0605e`)

- **BLOCKER:** **0**
- **IMPORTANT:** **0**
- **OPTIONAL:** **2**

#### O6 — Defesa em profundidade nas mutações sem vazamento de conteúdo (`DiscardDraft`, `Publish`, `Retire`, `Archive`)
- **Arquivos:** `src/TalentFlow.Infrastructure/Services/QuestionnaireService.cs:102-169`.
- **Detalhe:** Nenhuma dessas quatro rotas devolve enunciados, opções, `isCorrect`, `points` ou nota (retornam apenas `204`, `VersionSummary` ou `{ id, archivedAt }`), e um membro que esteja fazendo o questionário já não consegue obter o `ETag` da versão via `GET`/`POST`/`PUT` (`404`). Ainda assim, para fechar também o conflito de interesse de governança (impedir um Admin/Recruiter participante do questionário de arquivá-lo, aposentá-lo ou descartar um rascunho irmão), pode-se opcionalmente adicionar `TakesQuestionnaireAsync` em `DiscardDraftAsync`, `ArchiveAsync` e `TransitionAsync`.

#### O7 — `FOR NO KEY UPDATE` em `Organizations` (contenção) e precisão documental em `docs/SECURITY.md:153`
- **Arquivos:** `src/TalentFlow.Infrastructure/Services/QuestionnaireService.cs:31`, `src/TalentFlow.Api/Controllers/JobsController.cs:94`, `docs/SECURITY.md:153`.
- **Detalhe:**
  1. Embora `Organizations FOR UPDATE` seja livre de deadlocks, ele bloqueia `FOR KEY SHARE` oriundos de `INSERT`s concorrentes em tabelas filhas com FK para `Organizations` (atribuições, respostas, movimentações, avaliações) durante `CreateAsync` e `JobsController.Create`. Em PostgreSQL, `FOR NO KEY UPDATE` manteria a serialização exata entre `CreateAsync`, `JobsController.Create` e `OrganizationsController.LockOrganizationAsync`, liberando `FOR KEY SHARE` concorrentes.
  2. `docs/SECURITY.md:153` afirma genericamente `AspNetUsers is never locked` no resumo do M6; para precisão com o M1 (como já feito na linha 128), vale especificar "`AspNetUsers` is never locked outside `AuthService` and `OrganizationsController.Create`".
