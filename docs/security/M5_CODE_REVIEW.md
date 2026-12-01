# M5 — Revisão de código do diff de correção (`cbcb05d..7ded69e`)

**Escopo:** revisão somente leitura do diff `git diff cbcb05d..7ded69e -- src/` (commit `7ded69e` — correção dos findings adversariais `M5-ADV-001` a `M5-ADV-007`), confrontada com `docs/M5_SPEC.md`, `docs/security/M5_DESIGN_REVIEW.md`, `docs/API_CONTRACTS.md` e `docs/QA_REPORT.md` (seção `## M5`). Nenhum arquivo em `src/` foi alterado.

## Veredito e resumo por severidade

- **BLOCKER:** 0 (o `BLOCKER` original `M5-ADV-001` de escalonamento de privilégio — leitura de detalhe/notas/avaliações, `move`, `reject`, `hire`, `reopen` e download de currículo da própria candidatura — foi fechado).
- **IMPORTANT:** 2 — (**I1**) lacuna residual de `M5-ADV-001`: `IsOwnedBy(actor)` / `CandidateUserId != actor` ficou ausente em `PipelineController.Kanban` e `RecruiterApplicationsController.List` (e contagens em `JobStagesController.List`), vazando etapas ocultas (`VisibleToCandidate=false`) e status interno `"Rejected"` da própria candidatura para um candidato adicionado depois como membro da org; (**I2**) lacuna residual de `M5-ADV-002`: `JobApiSupport.TryParseNamedEnum` aceita combinações separadas por vírgula (`"Active, Withdrawn"` → `Rejected` via OR bit-a-bit do `Enum.TryParse` do .NET mesmo sem `[Flags]`), e `OrganizationsController.cs:159` ainda usa `Enum.TryParse` cru sem `TryParseNamedEnum`.
- **OPTIONAL:** 3 — (**O1**) `conflict_of_interest` em `Update`/`Delete` de avaliações/notas para candidato re-adicionado atuando em candidaturas concorrentes; (**O2**) ausência de `dir=asc|desc` e parâmetros proxy adicionais no Kanban (`maxScore`, `recommendation`); (**O3**) sentinela `uint.MaxValue` em `IfMatch()` e consulta completa `CountsAsync` quando `single == true` em `JobStagesController`.

---

## Verificação dos findings `M5-ADV-001..007`

| Finding | Status | Evidência no diff `cbcb05d..7ded69e` |
|---|---|---|
| **M5-ADV-001** (BLOCKER — autoacesso/automutação) | **Parcialmente fechado** (escalonamento fechado; vazamento residual em **I1**) | `JobApplication.IsOwnedBy(Guid userId)` (`JobApplication.cs:52`) aplicado em `PipelineService.RunAsync` (`PipelineService.cs:73`), `RecruiterApplicationsController.Get` (`RecruiterApplicationsController.cs:89`) e `DownloadResume` (`RecruiterApplicationsController.cs:128`), e `FeedbackControllerBase.ResolveAsync` (`EvaluationsController.cs:68`, `hideOwnApplication: true` por padrão, cobrindo `GET/PUT evaluations` e `GET/PUT/DELETE notes`, mantendo `409 conflict_of_interest` em `POST evaluations`/`POST notes`). **Faltou filtrar em `PipelineController.Kanban` e `RecruiterApplicationsController.List` (ver I1).** |
| **M5-ADV-002** (IMPORTANT — enums numéricos `"+1"`) | **Fechado para `"+1"` no M3–M5** (resíduo de vírgula e M1 em **I2**) | `JobApiSupport.TryParseNamedEnum<T>` (`JobApiSupport.cs:72-78`) exige `char.IsAsciiLetter(text[0])`, rejeitando `"1"`, `"-1"` e `"+1"` em `JobStagesController`, `ApplicationActionsController`, `EvaluationsController`, `ApplicationNotesController`, `PipelineController.Kanban` (`PipelineController.cs:40`), `RecruiterApplicationsController.List` (`RecruiterApplicationsController.cs:58`) e `CandidateApplicationsController.List`. **Ver I2 para bypass por vírgula e `OrganizationsController.cs:159`.** |
| **M5-ADV-003** (IMPORTANT — direção de `FastTrack`/`Correction`) | **Fechado** | `JobApplication.MoveTo` (`JobApplication.cs:130-132`) agora impõe `distance > 1 && reason != ReasonCode.FastTrack` → `400` e `distance == -1 && reason != ReasonCode.Correction` → `400`, preservando `+1` sem motivo (ou motivo de movimento) e `distance < -1` → `409`. Sem regressão. |
| **M5-ADV-004** (IMPORTANT — ordem `404 → 428/412` em etapas) | **Fechado** | `JobStagesController` (`JobStagesController.cs:41-71, 101-106`) removeu `RequireIfMatch` pré-serviço e passou `IfMatch()` (`null` se ausente, `uint.MaxValue` se malformado) ao `JobStageService`. `JobStageService.RunAsync` (`JobStageService.cs:110-121`) valida: `Job` (`404`) → org ativa e membership (`404`) → `stageId` pertence à vaga (`404`) → `ifMatch is null` (`428`) → `RowVersion != ifMatch` (`412`) → `Draft|Paused` (`409`). Sem regressão de RBAC/404 uniforme. |
| **M5-ADV-005** (IMPORTANT — índices únicos de `JobStages`) | **Fechado** | `ApplicationDbContext.cs:290-292` passou a usar nomes explícitos `HasIndex(x => x.JobId, "IX_JobStages_OneApplication" / "OneOffer" / "OneHired")`. Migration `20261201140820_FixJobStageUniqueIndexesM5.cs` cria `IX_JobStages_OneApplication` e `IX_JobStages_OneOffer` com filtros `"Kind" = 'Application'` e `"Kind" = 'Offer'` (e `Down()` reverso completo). `20261201140820_FixJobStageUniqueIndexesM5.Designer.cs:1225-1236` e `ApplicationDbContextModelSnapshot.cs:1223-1234` estão 100% coerentes com os três índices. |
| **M5-ADV-006** (IMPORTANT — resposta `POST`/`PUT` de etapa) | **Fechado** | `JobStagesController.Add` (`201`) e `Update` (`200`) passam `single: true` para `Run(...)` (`JobStagesController.cs:48,55,80-84`), retornando um único `StageResponse`, enquanto `GET` e `PUT /order` continuam retornando lista ordenada. |
| **M5-ADV-007** (IMPORTANT — Kanban `Core` + `sort`/`minScore`) | **Fechado** (refinamentos em **O2**) | `PipelineController.Card` (`PipelineController.cs:23-24, 94-106`) passou a expor `fullName, headline, city, state, country` extraídos exclusivamente de `CoreSnapshot` (sem `Details`/`Contact`/`CandidateUserId`). `sort` aceita apenas `appliedAt` ou `stageEnteredAt` (`400` para `score`/`strongYes`/outros) e `minScore != null` retorna `400`. |

---

## IMPORTANT

### I1 — Lacuna residual de `M5-ADV-001`: `IsOwnedBy(actor)` ausente em `PipelineController.Kanban` e `RecruiterApplicationsController.List`

**Evidência:**
- `src/TalentFlow.Api/Controllers/PipelineController.cs:48-77`:
  ```csharp
  IQueryable<JobApplication> Filtered()
  {
      var query = db.Applications.AsNoTracking().Where(a => a.JobId == jobId && a.Status == statusFilter);
      ...
  ```
  Não filtra `a.CandidateUserId != actor` nem nas contagens (`line 64`) nem na busca dos cartões (`line 73`).
- `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:65-80`:
  ```csharp
  var query = db.Applications.AsNoTracking().Where(a => a.JobId == jobId);
  ```
  Não filtra `a.CandidateUserId != UserId()`, devolvendo `ApplicationListItem(a.Id, a.Status.ToString(), ..., a.CurrentStageId, stage?.Name, stage?.Order)` para a própria candidatura do ator.
- `src/TalentFlow.Api/Controllers/JobStagesController.cs:35-36`: `ApplicationCount` também inclui a própria candidatura em etapas ocultas (canal lateral menor).

**Impacto:**
Se um candidato `U` se candidata à vaga `J` e depois é adicionado como `Recruiter` ou `OrganizationAdmin` da organização, `U` já recebe `404` em `GET /applications/{ownId}`, `GET /notes`, `GET /evaluations` e ações de pipeline — **porém** continua vendo a própria candidatura em `GET /api/organizations/{orgId}/jobs/{jobId}/pipeline` e `GET /api/organizations/{orgId}/jobs/{jobId}/applications`. Isso vaza diretamente:
1. O nome e a ordem de **etapas internas (`VisibleToCandidate = false`)** em que `U` foi colocado;
2. O status interno **`"Rejected"`** (via `?status=Rejected` no Kanban ou na lista), contornando o mapeamento neutro `"Closed"` do candidato;
3. `stageEnteredAt` de transições internas ocultas.

Contraria `docs/security/M5_DESIGN_REVIEW.md:148` (I2 vinculante) e `I3`.

**Correção sugerida:**
Filtrar `a.CandidateUserId != UserId()` em `PipelineController.Filtered()` (`PipelineController.cs:57`) e em `RecruiterApplicationsController.List` (`RecruiterApplicationsController.cs:65`) (e opcionalmente em `JobStagesController.List`/`CountsAsync` para consistência das contagens).

**Teste de regressão:**
Candidato `U` aplica à vaga `J`, é movido para etapa oculta (`VisibleToCandidate = false`, ex.: `"Resume Screening"`) e depois adicionado como `Recruiter` da org. Consultar `GET .../jobs/{jobId}/pipeline` e `GET .../jobs/{jobId}/applications` autenticado como `U`: o `applicationId` de `U` **não** pode aparecer nos cartões/itens, e a contagem da etapa oculta não deve incluir `U`. Repetir após rejeitar `U` consultando `?status=Rejected`: `U` não aparece.

---

### I2 — `TryParseNamedEnum` ainda aceita combinações separadas por vírgula (OR bit-a-bit) e `OrganizationsController` não o utiliza

**Evidência:**
- `src/TalentFlow.Api/Controllers/JobApiSupport.cs:72-78`:
  ```csharp
  public static bool TryParseNamedEnum<T>(string? value, out T parsed) where T : struct, Enum
  {
      parsed = default;
      var text = value?.Trim();
      return !string.IsNullOrEmpty(text) && char.IsAsciiLetter(text[0])
          && Enum.TryParse(text, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);
  }
  ```
  Em .NET, `Enum.TryParse<T>` interpreta vírgulas como combinação bit-a-bit **mesmo em enums sem `[Flags]`**. Como o primeiro caractere é letra ASCII, entradas como:
  - `"Active, Withdrawn"` (`1 | 2 = 3`) passam em `char.IsAsciiLetter(text[0])`, produzem `ApplicationStatus.Rejected` (`3`) e passam em `Enum.IsDefined(parsed)` (`true`);
  - `"StrongNo, No"` (`1 | 2 = 3`) produz `Recommendation.Yes` (`3`);
  - `"RequirementsNotMet, PositionFilled"` (`1 | 2 = 3`) produz `ReasonCode.CandidateDeclined` (`3`);
  - `"Application, ResumeScreening"` (`1 | 2 = 3`) produz `StageKind.Assessment` (`3`).
- Adicionalmente, `git grep "Enum\.TryParse" 7ded69e -- src/` mostra que `src/TalentFlow.Api/Controllers/OrganizationsController.cs:159` (`TryParseRole`) ainda faz `Enum.TryParse(role, true, out value) && Enum.IsDefined(value)` sem rejeitar strings numéricas (`"1"`, `"+1"`, `"2"`), e os parsers do M2 (`CandidateProfileController.cs:96`, `CandidateCollectionsController.cs:90`) usam `!int.TryParse` local em vez do helper central (rejeitam `"1"`/`"+1"`, mas também aceitam vírgula).

**Impacto:**
Strings malformadas compostas com vírgula são silenciosamente convertidas em outro valor de enum válido (ex.: passar `"StrongNo, No"` grava `Yes` numa avaliação; passar `"Active, Withdrawn"` filtra por `Rejected`), e `OrganizationsController` aceita papéis numéricos em `POST/PATCH /members`.

**Correção sugerida:**
Em `JobApiSupport.TryParseNamedEnum<T>`, exigir `text.All(char.IsAsciiLetter)` (ou `!text.Contains(',')` somado a `char.IsAsciiLetter(text[0])`, já que nenhum enum do domínio usa dígitos ou underscore no nome), e adotar `JobApiSupport.TryParseNamedEnum` também em `OrganizationsController.cs:159` (e idealmente em `CandidateProfileController`/`CandidateCollectionsController`).

**Teste de regressão:**
Enviar `"Active, Withdrawn"` em `GET .../pipeline?status=...`, `"StrongNo, No"` em `POST .../evaluations`, `"RequirementsNotMet, PositionFilled"` em `POST .../reject`, `"Application, ResumeScreening"` em `POST .../stages` e `"+1"` / `"1"` em `POST /api/organizations/{id}/members` → todos devem retornar `400 Bad Request` sem eco.

---

## OPTIONAL

### O1 — `conflict_of_interest` ausente em `PUT /evaluations/{id}` e `PUT`/`DELETE /notes/{id}` para membro re-adicionado que virou candidato da mesma vaga
- **Arquivo:** `src/TalentFlow.Api/Controllers/EvaluationsController.cs:162-194`, `src/TalentFlow.Api/Controllers/ApplicationNotesController.cs:67-113`.
- **Detalhe:** `Create` bloqueia qualquer ator que tenha candidatura em `jobId` (`Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor)` → `409 conflict_of_interest`), mesmo ao tentar avaliar/anotar **outro** candidato da mesma vaga. Já `Update`/`Delete` dependem apenas de `app.IsOwnedBy(actor)` em `ResolveAsync`. No cenário de borda em que um recrutador avaliou/anotou um concorrente, saiu da org, candidatou-se à vaga `J` e foi re-adicionado à org, ainda conseguiria editar/deletar seu feedback anterior sobre o concorrente.
- **Sugestão:** Replicar a checagem `Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)` em `EvaluationsController.Update` e `ApplicationNotesController.Update`/`Delete`.

### O2 — Kanban: ausência de `dir=asc|desc` e parâmetros proxy adicionais além de `minScore`
- **Arquivo:** `src/TalentFlow.Api/Controllers/PipelineController.cs:29-48, 74`.
- **Detalhe:** `Kanban` aceita `sort=appliedAt|stageEnteredAt` sempre em ordem decrescente (sem suporte a `dir=asc|desc` mencionado em `M5_DESIGN_REVIEW.md:217,345`) e rejeita apenas `minScore` (`400`), ignorando silenciosamente outros nomes como `maxScore` ou `recommendation` (sem filtrar nem ordenar por eles — portanto sem risco de ranking, apenas divergência de rigor na allowlist de query string).

### O3 — Detalhes menores em `JobStagesController`
- **Arquivo:** `src/TalentFlow.Api/Controllers/JobStagesController.cs:79-84, 102-106`.
- **Detalhe:** `CountsAsync` consulta todas as etapas da vaga mesmo quando `single == true` (`POST`/`PUT /{stageId}` só usa o count da etapa alterada); e `IfMatch()` usa `uint.MaxValue` como sentinela para cabeçalho malformado (padrão já existente em M4; seguro na prática, mas um `enum`/`discriminated result` evitaria depender de `xmin != uint.MaxValue`).
