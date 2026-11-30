# M5 — Revisão independente de desenho de segurança (Recruitment Pipeline)

**Escopo:** revisão somente leitura de `docs/M5_SPEC.md`, confrontada com `docs/SECURITY.md`, `docs/DOMAIN_RULES.md`, `docs/API_CONTRACTS.md`, `docs/MEMORY.md` (lições M1–M4 e ordem global de locks) e o código real do M3/M4 (`src/TalentFlow.Domain/Applications/*`, `src/TalentFlow.Infrastructure/Services/ApplicationService.cs`, `src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs`, `src/TalentFlow.Infrastructure/Persistence/AdvisoryLocks.cs`, `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs`, `src/TalentFlow.Api/Controllers/JobsController.cs`). Nenhum arquivo de `src/`, `tests/` ou documentação existente foi alterado; `dotnet` não foi executado. Os itens abaixo são lacunas, conflitos e riscos de desenho antes da implementação.

## Resumo por severidade

- **BLOCKER:** 3 — (**B1**) contradições e lacunas críticas na máquina de estados e integração com o M4 (`Offer` removível vs "`Hired` só a partir de `Offer`", `move` genérico atingindo `Hired` por Recruiter, `Withdraw` do M4 sobrescrevendo `Rejected`/`Hired`, e efeito de `Rejected`/`Hired` sobre `RevealTo(visibility)` — ocultação de contato do contratado ou reabertura abusiva); (**B2**) conflito direto entre `ApplicationMovement` e `ApplicationEvent` (quebra da regra 12 do M4 em `docs/DOMAIN_RULES.md:48`) e ausência de contrato fechado para a linha do tempo/visão do candidato; (**B3**) decisões vinculantes em aberto no modelo de etapas e dados subjetivos (regra de reordenação de etapas ocupadas *"documentar regra; validar"*, exclusão de etapas com histórico em `ApplicationMovement`, e definição de visibilidade/edição/retenção de `ApplicationNote` e `Evaluation`).
- **IMPORTANT:** 10 — (**I1**) IDOR/BOLA na cadeia `org → job → stage / application → evaluation / note`; (**I2**) policies erradas do M1 (`OrganizationMember`/`OrganizationAdmin` em vez de `OrganizationRouteMember`/`OrganizationRouteAdmin`), autoavaliação por membro adicionado após candidatar-se e TOCTOU de `Membership`; (**I3**) vazamento ao candidato via etapas ocultas (`VisibleToCandidate=false`), projeção neutra de rejeição e isolamento em `CandidateApplicationQueries`; (**I4**) isolamento entre recrutadores (notas `Author` vs `Team`, avaliações de outros avaliadores / viés de ancoragem, `displayName` sem vazar `CandidateUserId`/ex-membros); (**I5**) privacidade M4 no Kanban, bloqueio a ranking indireto/proxy de score e higiene de texto livre/critérios; (**I6**) concorrência, ordem global de locks (`advisory → Job → ResumeFile/Application`), reordenação sob índice único `(JobId, Order)`, idempotência de `move` e concorrência de `Evaluation`; (**I7**) amplificação N+1, contagem limitada e DoS no Kanban (`GET .../pipeline`); (**I8**) teto por IP ausente em `configuração de etapas` e rate limits por metadata; (**I9**) auditoria, logs e erros sem conteúdo de `Note`/`Comment`/`Criterion`; (**I10**) migration segura com backfill de `JobStages` + `CurrentStageId` para vagas/candidaturas M3/M4, criação do template em `JobsController.Create` e imutabilidade/FKs.
- **OPTIONAL:** 4 — (**O1**) retenção e anonimização (LGPD/M8) de notas e avaliações (**RISCO**); (**O2**) campo `StageEnteredAt` faltante no modelo `Application`; (**O3**) reabertura repetida `Rejected ↔ Active` (**RISCO**); (**O4**) unicidade de `Criterion` em `CriteriaScores`, `TextRules` em `JobStage.Name` e rejeição de enums numéricos.
- **RISCO:** 1 — (**R1**) manutenção da barreira única `RevealTo(visibility)` (e fechamento de `JobApplication.CanShowContact` — M4 O1) ao estender os DTOs de detalhe do recrutador no M5.

Os `BLOCKER` exigem decisão explícita antes de iniciar a implementação. Os demais especificam controles e testes vinculantes a incorporar na spec pós-revisão.

---

## BLOCKER

### B1 — Contradições e lacunas críticas na máquina de estados e na integração com `Withdraw` e `RevealTo` do M4

**Trechos da spec e do código existente:**
- `docs/M5_SPEC.md:6-7`: invariantes de `JobStage` permitem `≥ 2` etapas onde apenas a primeira (`Application`) e a última (`Hired`) não são removíveis — permitindo remover `Offer` em `Draft`/`Paused`.
- `docs/M5_SPEC.md:16`: *"Active na etapa Offer → Hired (e para a etapa `Hired`): somente OrganizationAdmin e só a partir de Offer; Hired é terminal"*.
- `docs/M5_SPEC.md:14`: *"Active → mover para etapa posterior (qualquer posterior, mas pular etapas exige `ReasonCode`)"*.
- `docs/M5_SPEC.md:15`: *"Rejected → Active (reabrir): somente OrganizationAdmin, `ReasonCode` obrigatório, volta à etapa em que estava."*
- `docs/M5_SPEC.md:17`: *"Withdrawn é terminal e imutável pelo recrutador (409 ao tentar mover/rejeitar/avaliar)."*
- `src/TalentFlow.Domain/Applications/JobApplication.cs:77-84`: `Withdraw` verifica **apenas** `if (Status == ApplicationStatus.Withdrawn) return null;`.
- `src/TalentFlow.Domain/Applications/JobApplication.cs:93-105`: `RevealTo(visibility)` exibe `Details` e `Contact` **somente** quando `Status == ApplicationStatus.Active`.

**Impacto:**
1. **Impossibilidade de contratar se `Offer` for removida:** se a vaga tiver `Offer` removida em `Draft`/`Paused` (permitido pela linha 7), a regra *"só a partir de `Offer`"* impede qualquer contratação naquela vaga; e se houver mais de uma etapa `Kind=Offer`, ou `Offer` após `Hired`, a regra fica ambígua.
2. **Bypass de RBAC no endpoint de movimentação:** sem proibir explicitamente `toStage.Kind == JobStageKind.Hired` na ação genérica de mover, um `Recruiter` poderia mover `Active` direto para a etapa `Hired` (pulo com `ReasonCode`), contornando a exigência de `OrganizationAdmin` e da etapa `Offer`.
3. **Candidato corrompendo estados terminais `Hired` e `Rejected`:** o código atual de `JobApplication.Withdraw` (M4) aceita desistência de qualquer estado diferente de `Withdrawn`. Sem atualizar a máquina de estados no M5, um candidato já **`Hired`** ou **`Rejected`** conseguiria chamar `POST /api/candidates/me/applications/{id}/withdraw` e sobrescrever `Status` para `Withdrawn`!
4. **Quebra de privacidade/operação em `RevealTo(visibility)` para `Hired` e `Rejected`:**
   - Ao transitar para `Hired`, `Status` deixa de ser `Active`, fazendo `RevealTo` **ocultar `Details` e `Contact` (e-mail/telefone) justamente do candidato contratado** (ou obrigando decisão explícita se `Hired` mantém acesso ao contato consentido enquanto `VisibleToApplied`).
   - Em `Rejected`, se `Details`/`Contact` ficam ocultos (desejável), um `OrganizationAdmin` poderia usar `Reopen` (`Rejected → Active`) como forma de re-expor dados de contato se não houver auditoria/critério claro — e a spec também não diz se `Reopen` é permitido em vaga `Closed` ou apenas `Published`/`Paused`.
5. **Escopo de `Evaluation` e `ApplicationNote` em estados terminais e vaga `Archived`:** a linha 17 bloqueia mover/rejeitar/avaliar em `Withdrawn`, mas omite se `ApplicationNote` também é bloqueada em `Withdrawn`, se `Evaluation`/`Note` podem ser criadas/editadas em `Rejected`/`Hired` e se são bloqueadas com vaga `Archived`.

**Correção sugerida:**
1. **Invariante de `Offer`:** decidir e documentar explicitamente: (a) `Offer` também é obrigatória e não removível (exigindo `≥ 3` etapas fixas: `Application` primeira, `Offer` penúltima ou antes de `Hired`, `Hired` última, cada um único por `Kind`), **OU** (b) exigir que exista pelo menos uma etapa `Kind=Offer` ativa antes de contratar e proibir remover a última etapa `Kind=Offer` (recomendado: `Application`, `Offer` e `Hired` únicos quanto ao `Kind` e não removíveis; mínimo `≥ 3` etapas).
2. **Proibir `Hired` no `move` genérico:** a transição para `Kind=Hired` (e `Status=Hired`) ocorre **exclusivamente** pela ação dedicada `POST .../hire` (`OrganizationRouteAdmin`), exigindo `CurrentStage.Kind == Offer` e `Status == Active`; o endpoint de `move` rejeita `toStage.Kind == Hired` com `409` (e `toStage.Order < currentStage.Order - 1` com `409`).
3. **Atualizar `JobApplication.Withdraw` no M5:** permitir `Withdraw` **somente** quando `Status == Active` (idempotente `200` se já `Withdrawn`; **`409`** se `Rejected` ou `Hired` — ou, se produto permitir desistir após `Rejected`? Não faz sentido; `Rejected` e `Hired` são estados decididos pela organização, devendo retornar `409`).
4. **Definir `RevealTo` por estado:** decidir explicitamente se `Hired` preserva `Details`/`Contact` (enquanto perfil `VisibleToApplied` e consentido) e confirmar que `Rejected` e `Withdrawn` **ocultam** ambos (`Details` e `Contact`). Definir se `Reopen` (`Rejected → Active`) é permitido em `Published`/`Paused`/`Closed` (nunca `Archived`).
5. **Fechar matriz de `Evaluation` e `ApplicationNote`:** definir explicitamente: em `Withdrawn` e vaga `Archived`, bloquear criação/edição de `Evaluation` e `ApplicationNote` (`409`); decidir se em `Rejected`/`Hired` avaliações são somente leitura (`409`) e se notas pós-decisão são bloqueadas ou permitidas.

**Teste de regressão:**
- Remover `Offer` em `Draft` → rejeitado (`409`/`400`); Recruiter chamando `move` para `stage(Hired)` → `409`; Recruiter chamando `hire` → `404`; Admin chamando `hire` fora de `Offer` → `409`; candidato chamando `withdraw` em candidatura `Rejected` e `Hired` → `409` sem alterar estado; verificar `RevealTo` em `Active`, `Withdrawn`, `Rejected`, `Hired` e após `Reopen` com perfil `VisibleToApplied` e `Private`; criar/editar `Evaluation`/`Note` em `Withdrawn` e vaga `Archived` → `409`.

---

### B2 — Conflito direto entre `ApplicationMovement` e `ApplicationEvent` (quebra de `DOMAIN_RULES.md:48`) e ausência de contrato fechado para o histórico do candidato

**Trechos da spec e do contrato M4:**
- `docs/DOMAIN_RULES.md:48` (M4, regra 12 — vinculante para o M5): *"O que o M5 deve respeitar: movimentações de etapa entram como **novos `ApplicationEvent`** (nunca reescrevem os existentes)"*.
- `docs/M5_SPEC.md:9`: cria uma segunda entidade `ApplicationMovement` (`ApplicationId, FromStageId?, ToStageId?, FromStatus, ToStatus, ByUserId, At, ReasonCode, Note?`) com *"Mesma guarda de imutabilidade do `ApplicationEvent`"*, sem mencionar `ApplicationEvent`.
- `docs/M5_SPEC.md:25`: *"Leitura do candidato (via `CandidateApplicationQueries`): nome da etapa atual somente se `VisibleToCandidate`, status e datas; histórico apenas com nomes de etapas visíveis e datas; rejeição aparece como 'Encerrada/Não selecionado' sem ReasonCode detalhado, sem Note, sem avaliações, sem nome de quem moveu."*

**Impacto:**
1. **Duas tabelas concorrentes de histórico:** o M4 já grava `ApplicationEvent` (`Applied`, `Withdrawn`) e expõe `events: [{ type, at }]` tanto para candidato quanto para recrutador. Criar `ApplicationMovement` sem definir a relação com `ApplicationEvent` gera ambiguidade grave: `Withdrawn` fica só em `ApplicationEvent` enquanto `Rejected`/`Hired`/movimentos ficam só em `ApplicationMovement`? Ou cada transição grava nas duas tabelas? Duas fontes de verdade divergem facilmente e quebram a ordenação/completude do histórico.
2. **Risco de vazamento de campos internos no histórico do candidato:** `ApplicationMovement` guarda `Note` (interna), `ReasonCode` (interno), `ByUserId` (interno) e `ToStageId` de etapas com `VisibleToCandidate = false`. Sem um contrato explícito de projeção para o candidato (incluindo o que ocorre com a etapa atual quando a candidatura está numa etapa `VisibleToCandidate = false` e se movimentos entre etapas ocultas são omitidos da linha do tempo do candidato), um join simples vaza transições internas, nomes de etapas internas ou timestamps de movimentos internos.

**Correção sugerida:**
- Decidir explicitamente antes de implementar entre:
  - **Opção A (recomendada — aderente a `DOMAIN_RULES.md:48`):** manter `ApplicationMovement` como registro interno rico (com `ReasonCode`, `Note`, `FromStageId`, `ToStageId`, `ByUserId`, imutável no `DbContext`) **e** gravar também o evento correspondente em `ApplicationEvent` (novos `ApplicationEventType`: `StageChanged`, `Rejected`, `Hired`, `Reopened`, sem `Note` nem `ReasonCode`), **OU**
  - **Opção B (tabela única):** evoluir `ApplicationMovement` para ser a fonte canônica de histórico (migrando `Applied`/`Withdrawn` ou unificando a leitura) e atualizar explicitamente `docs/DOMAIN_RULES.md:48` documentando a mudança de decisão.
- Fechar o DTO da resposta do candidato (`GET /api/candidates/me/applications` e `GET /api/candidates/me/applications/{id}`):
  - `status` externo: `Active`, `Withdrawn`, `Hired` ou estado neutro `"Closed"`/`"NotSelected"` (nunca expor `ReasonCode` nem `Note`);
  - `currentStage`: nome da etapa atual se `VisibleToCandidate == true`, ou nome da última etapa visível (ou `null`, escolher e fixar na spec!) quando estiver numa etapa interna;
  - `timeline`/`events`: incluir apenas `Applied`, `Withdrawn`, `Hired`, encerramento neutro e entradas em etapas com `VisibleToCandidate == true` (omitir transições cujo destino tenha `VisibleToCandidate == false`, omitir `ReasonCode`, `Note`, `ByUserId` e `displayName` de recrutadores).

**Teste de regressão:**
- Mover candidatura por etapas visível → oculta → oculta → visível → `Rejected` (com `ReasonCode=RequirementsNotMet` e `Note="SEGREDO_INTERNO"`) → `Reopen` → `Offer` → `Hired`.
- Consultar `GET /api/candidates/me/applications` e `GET /api/candidates/me/applications/{id}`: comprovar ausência de `SEGREDO_INTERNO`, `RequirementsNotMet`, nomes das etapas ocultas, `ByUserId`, nomes de recrutadores, avaliações e notas; comprovar que `ApplicationEvent`/`ApplicationMovement` rejeitam `UPDATE` e `DELETE` via `DbContext`.

---

### B3 — Decisões em aberto que afetam integridade de etapas e ciclo de vida de notas/avaliações

**Trechos da spec:**
- `docs/M5_SPEC.md:7`: *"nenhuma etapa com candidaturas pode ser removida (409). Reordenar não pode inverter a posição relativa de etapas ocupadas de forma a invalidar movimentos já feitos (**documentar regra; validar**)."*
- `docs/M5_SPEC.md:10-11`: `Evaluation` menciona edição com `If-Match`, mas não especifica se existe `DELETE` nem se outros recrutadores veem avaliações antes de avaliar; `ApplicationNote` não especifica se existe edição/exclusão, se tem `If-Match`, se `Visibility` pode ser alterada depois de criada, nem se `OrganizationAdmin` vê notas `Author` de terceiros.
- `docs/M5_SPEC.md:31`: *"Movement→Application/Stage Restrict"*.

**Impacto:**
1. **Regra indefinida de reordenação e remoção de etapas com histórico:**
   - Se a etapa `S` tem `0` candidaturas em `CurrentStageId == S`, mas **já foi alvo** de um `ApplicationMovement` passado, a FK `Restrict` (`M5_SPEC.md:31`) impedirá fisicamente o `DELETE` de `S` (gerando `500`/erro de banco se o domínio checar só `CurrentStageId`!).
   - Sem definir objetivamente a regra de reordenação (ex.: *"a ordem relativa das etapas que possuem candidaturas ativas ou histórico de movimentos não pode mudar"*, OU *"reordenação só é permitida enquanto a vaga não tiver nenhuma candidatura, `Applications.Count == 0`"*), cada implementador interpretará uma invariante diferente — e inverter etapas ocupadas invalida a noção de "etapa posterior/anterior adjacente" na máquina de estados.
2. **Semântica indefinida de `ApplicationNote` e `Evaluation`:**
   - Sem decidir se `OrganizationAdmin` pode ler/apagar notas `Visibility=Author` de um `Recruiter`, há risco direto de quebra de confidencialidade (ou falha de autorização inconsistente).
   - Sem decidir se `ApplicationNote` é imutável (append-only) ou editável/deletável (com `If-Match` e apenas pelo `AuthorUserId`), a superfície de rotas e auditoria fica aberta.

**Correção sugerida:**
1. **Reordenação e remoção de etapas:** fixar regra objetiva e simples:
   - Remoção de etapa proibida (`409 stage_in_use`) se **qualquer** `Application.CurrentStageId == stageId` **OU** qualquer `ApplicationMovement` referenciar `FromStageId == stageId || ToStageId == stageId`.
   - Reordenação: preservar estritamente a ordem relativa de todas as etapas que tenham candidaturas (`CurrentStageId`) ou histórico (`ApplicationMovement`), mantendo `Application` sempre na posição `1` e `Hired` sempre na última posição (e `Offer` antes de `Hired`) — **ou**, mais simples e 100% à prova de inconsistência, bloquear reordenação quando já houver candidaturas na vaga (`409`, permitindo apenas adicionar/renomear/remover etapas vazias).
2. **Ciclo de vida de `ApplicationNote` e `Evaluation`:**
   - `ApplicationNote`: definir rotas (`POST`, `GET`, opcionalmente `PUT`/`DELETE` apenas pelo `AuthorUserId` com `If-Match`, ou append-only); **confirmar que `Visibility=Author` é legível apenas pelo `AuthorUserId` (nem `OrganizationAdmin` lê)** e que alterar `Author → Team` exige ser o autor (e decidir se `Team → Author` é permitido).
   - `Evaluation`: criação/edição apenas pelo próprio `EvaluatorUserId` (sem `DELETE` ou apenas pelo autor antes de estado terminal), `If-Match` obrigatório na edição; definir explicitamente a visibilidade entre avaliadores (ver I4).

**Teste de regressão:**
- Mover candidatura da etapa custom `S1` para `S2` (deixando `S1` com 0 candidaturas atuais, mas com histórico em `ApplicationMovement`) → tentar remover `S1` em `Paused` deve retornar `409` (não `500`/`204`).
- Tentar reordenar violando a regra definida (ex.: inverter duas etapas ocupadas, mover `Application` para posição 2 ou `Hired` para posição intermediária) → `409`/`400` preservando ordem anterior.
- `OrganizationAdmin` listando/lendo nota `Visibility=Author` criada por `Recruiter` → omitida da lista e `404` por ID.

---

## IMPORTANT

### I1 — IDOR / BOLA na cadeia `org → job → stage / application → movement / evaluation / note`

**Trechos da spec:**
- `docs/M5_SPEC.md:18`: *"Etapa de destino deve pertencer à MESMA vaga e organização da candidatura (validar `(stage.Id, stage.JobId == application.JobId)`; IDs de outra vaga/org => 404 uniforme)."*
- `docs/M5_SPEC.md:22`: *"filhos por `(child.Id == id && child.ApplicationId == app.Id && app.JobId == job.Id)`; 404 uniforme cross-tenant/cross-job."*

**Lacuna e impacto:**
- A spec menciona a checagem de `(stage.Id, stage.JobId)` apenas na movimentação, omitindo **outros três vetores diretos de IDOR/BOLA**:
  1. **`Evaluation.StageId`:** criar avaliação para `app` da Vaga A passando `stageId` da Vaga B (mesma org ou outra org) violaria o isolamento entre vagas e serviria de oráculo de existência de etapas de outra vaga;
  2. **CRUD e reordenação de `JobStages`:** renomear/remover etapa só por `stageId` sem `stage.JobId == jobId` (mesma org) permite a um recrutador alterar etapas de outra vaga via rota de uma vaga diferente; no payload de reordenação (`orderedStageIds`), aceitar subconjunto, duplicatas ou IDs de outra vaga corrompe a tabela ou gera oráculo;
  3. **Edição/leitura/exclusão de `Evaluation` e `ApplicationNote` por ID:** consultar só por `noteId`/`evaluationId` sem verificar `(child.Id == id && child.ApplicationId == appId && app.JobId == jobId)` sob o filtro de tenant permite cross-application/cross-job IDOR.
- Além disso, o cliente nunca deve poder injetar `OrganizationId`, `JobId`, `ApplicationId`, `CurrentStageId`, `Status`, `ByUserId`, `EvaluatorUserId`, `AuthorUserId`, `FromStageId` ou `At` via body (mass assignment).

**Correção sugerida:**
- Impor em TODAS as queries de escrita e leitura sob `/api/organizations/{orgId}/jobs/{jobId}/...`:
  - Todas as entidades M5 (`JobStage`, `ApplicationMovement`, `Evaluation`, `ApplicationNote`) implementam `ITenantEntity` (filtro global de tenant + `ValidateTenantWrites`);
  - `JobStage`: sempre `(s.Id == stageId && s.JobId == jobId)`; na reordenação, exigir que `orderedStageIds` seja uma permutação exata de todas as etapas existentes da vaga `jobId` (qualquer ID ausente/alheio/duplicado → `404` se ID estranho ou `400` se lista incompleta/duplicada, sem vazar existência de IDs alheios — preferir `404` uniforme quando um `stageId` não pertence à vaga);
  - `Evaluation`: validar `(stage.Id == req.StageId && stage.JobId == jobId)` **e** `(app.Id == appId && app.JobId == jobId)`; na edição por ID, validar `(e.Id == evalId && e.ApplicationId == appId && e.EvaluatorUserId == actorUserId)`;
  - `ApplicationNote`: validar `(app.Id == appId && app.JobId == jobId)` e para `Author` exigir `n.AuthorUserId == actorUserId`, sempre com `404` uniforme.
- Usar DTOs de entrada explícitos sem nenhum campo controlado pelo servidor.

**Teste de regressão:**
- Na mesma organização (Vagas A e B) e entre organizações (Org X e Org Y): tentar mover para `stageId` da Vaga B/Org Y, criar `Evaluation` com `stageId` da Vaga B/Org Y, renomear/remover/reordenar `stageId` da Vaga B pela rota da Vaga A, editar/ler `Evaluation`/`Note` da candidatura A pela rota da candidatura B ou Vaga B → todos devem retornar `404 application/problem+json` sem alterar estado.

---

### I2 — Escalonamento de privilégio: policies do M1 citadas na spec, autoavaliação de membro que já era candidato e TOCTOU de `Membership`

**Trechos da spec:**
- `docs/M5_SPEC.md:22`: *"com policies declarativas existentes (OrganizationMember/OrganizationAdmin; org ativa; routeOrg == tenant...); Recruiter chamando rota de Admin => 404."*
- `docs/M5_SPEC.md:23`: *"Autoavaliação: o próprio candidato nunca acessa rotas de recrutador."*
- `docs/M5_SPEC.md:28`: *"revalidação da Membership do ator e da org ativa DENTRO da transação"* (mencionada apenas em movimentos).

**Lacuna e impacto:**
1. **Policies erradas citadas na spec:** `OrganizationMember` e `OrganizationAdmin` são as policies do M1 (`Program.cs:126-127`), que não usam o `OrganizationRouteHandler` (`routeOrg == tenant`) nem o `OrganizationNotFoundResultHandler` (`404` uniforme). As policies corretas do M3/M4 são **`OrganizationRouteMember`** e **`OrganizationRouteAdmin`** (`Program.cs:128-129`). Usar as do M1 quebraria o `404` uniforme e a validação `routeOrg == X-Organization-Id`.
2. **Falha na premissa de autoavaliação (membro adicionado após candidatar-se):** o M4 bloqueia autocandidatura apenas no momento do `POST /applications`. Se o usuário U se candidata à vaga J da Org A e **depois** o Admin da Org A adiciona U como `Recruiter` (ou `OrganizationAdmin`) da Org A, U passa a ter acesso às rotas de recrutador da Org A. Sem bloqueio explícito `app.CandidateUserId == actorUserId`, U pode **ver notas internas e avaliações sobre si mesmo**, **mover a própria candidatura para `Offer`**, **dar a si mesmo `StrongYes`** e (se Admin) **contratar-se (`Hired`)**!
3. **TOCTOU de `Membership` e `Organization.IsActive` fora de movimentos:** a linha 28 exige revalidação dentro da transação apenas para mover/rejeitar/contratar/reabrir, omitindo **configuração de etapas**, **criação/edição de `Evaluation`** e **criação/edição de `ApplicationNote`**, além de não explicitar a revalidação de `Role == OrganizationAdmin` dentro da transação em `Hire` e `Reopen`.

**Correção sugerida:**
- Declarar exclusivamente `[Authorize(Policy = "OrganizationRouteMember")]` nos controllers M5 e `[Authorize(Policy = "OrganizationRouteAdmin")]` nas ações de `Hire` e `Reopen` (garantindo `404` uniforme para `Recruiter`, outsider e `PlatformAdmin`).
- Em **todas** as operações de recrutador sobre uma candidatura específica (leitura de detalhe, movimento, rejeição, contratação, reabertura, avaliação, anotação e download de currículo — e filtrar no Kanban se necessário ou bloquear ações), rejeitar quando `app.CandidateUserId == actorUserId`:
  - Em mutações (`move`, `reject`, `hire`, `reopen`, `evaluate`, `note`): retornar **`404`** (ou `409 self_application_action` — preferir **`404`** na leitura de notas/avaliações da própria candidatura para não vazar que existem avaliações/notas internas sobre si!).
- Revalidar `Organization.IsActive` e `Membership` ativa (e `OrganizationAdmin` para `Hire`/`Reopen`) dentro da transação em **todas** as mutações M5 (etapas, movimentos, avaliações e notas), seguindo exatamente `JobsController.ActorAllowedAsync`.

**Teste de regressão:**
- Candidato U aplica à vaga J; Admin da Org A adiciona U como `Recruiter` (e depois `OrganizationAdmin`); U tenta ler detalhe/notas/avaliações, mover, avaliar, rejeitar ou contratar a própria candidatura `appId` → rejeitado (`404`/`409` conforme contrato, nunca `200`/`201`, sem vazar notas/avaliações).
- Rebaixar Admin para Recruiter ou remover Membership sob lock `FOR UPDATE` da vaga/candidatura antes de `Hire`, `Reopen`, `StageConfig`, `Evaluation` e `Note` → `404` sem gravar estado/auditoria.

---

### I3 — Vazamento ao candidato por etapas internas (`VisibleToCandidate=false`), projeção de rejeição e isolamento de `CandidateApplicationQueries`

**Trechos da spec:**
- `docs/M5_SPEC.md:6,25`: *"VisibleToCandidate bool"*; *"Leitura do candidato (via `CandidateApplicationQueries`): nome da etapa atual somente se `VisibleToCandidate`, status e datas; histórico apenas com nomes de etapas visíveis e datas; rejeição aparece como 'Encerrada/Não selecionado' sem ReasonCode detalhado, sem Note, sem avaliações, sem nome de quem moveu."*

**Lacuna e impacto:**
- **Etapa atual oculta (`VisibleToCandidate=false`):** a spec não define o que o candidato recebe quando `CurrentStage.VisibleToCandidate == false`: `currentStage: null` ou a última etapa visível? E se o recrutador alternar `VisibleToCandidate` posteriormente, o histórico mostra o flag atual da etapa ou um snapshot?
- **Vazamento de ritmo/existência de etapas ocultas no histórico:** se a timeline do candidato incluir entradas com `stageName: null` + `at: timestamp` para movimentos entre etapas internas, o candidato infere transições internas (ex.: triagem interna negativa). Movimentos cujo destino tenha `VisibleToCandidate == false` devem ser **totalmente omitidos** da projeção do candidato.
- **Allowlist de `IgnoreQueryFilters`:** `M5_SPEC.md:47` diz *"Allowlist de IgnoreQueryFilters inalterada (ou só classes explicitamente justificadas)"*. O candidato precisa ler `JobStages` (nomes visíveis) e `ApplicationMovements` (histórico filtrado) de vagas de várias organizações — tudo isso deve passar **exclusivamente** por `CandidateApplicationQueries` (sem adicionar nenhuma nova classe na allowlist de `IgnoreQueryFilters`!), sempre filtrando por `CandidateUserId == sub` primeiro e nunca consultando `Evaluations` ou `ApplicationNotes`.

**Correção sugerida:**
- Manter a allowlist de `IgnoreQueryFilters` estritamente em 3 classes (`MembershipQueries`, `PublicJobQueries`, `CandidateApplicationQueries`).
- Em `CandidateApplicationQueries`, projetar para o candidato **somente** campos permitidos:
  - `currentStageName`: `stage.VisibleToCandidate ? stage.Name : lastVisibleStageName` (ou `null` — fixar na spec antes de implementar);
  - `status`: mapear `Rejected` para representação neutra (ex.: `"Closed"` ou `"NotSelected"` — nunca incluir `ReasonCode` nem `Note`);
  - `events`/`timeline`: apenas `Applied`, `Withdrawn`, `Hired`, encerramento neutro e movimentos cujo `ToStage.VisibleToCandidate == true` (somente `{ type, stageName?, at }`, sem `fromStageId`, `toStageId`, `reasonCode`, `note`, `byUserId`, `byDisplayName`).
- Nenhuma query de candidato toca `Evaluations` ou `ApplicationNotes`.

**Teste de regressão:**
- Candidatura movida por etapas ocultas e visíveis, avaliada com `StrongNo` + comentário `"COMMENT_SECRET"`, anotada com `Team`/`Author` `"NOTE_SECRET"`, rejeitada com `ReasonCode=RequirementsNotMet` + `Note="REJECT_SECRET"`. Inspecionar JSON completo de `GET /api/candidates/me/applications` e `GET /api/candidates/me/applications/{id}` com allowlist de chaves: zero ocorrências de qualquer segredo, etapa oculta, `ReasonCode`, `ByUserId` ou `displayName` de recrutador.

---

### I4 — Isolamento entre recrutadores: notas `Author` vs `Team`, avaliações de terceiros (viés de ancoragem) e `displayName` no histórico

**Trechos da spec:**
- `docs/M5_SPEC.md:10`: `Evaluation` única por `(ApplicationId, StageId, EvaluatorUserId)`.
- `docs/M5_SPEC.md:11`: `ApplicationNote`, `Visibility {Author, Team}` (*"`Author`: só o autor lê; `Team`: membros da org com acesso à vaga"*).
- `docs/M5_SPEC.md:34`: *"Detalhe da candidatura para o recrutador inclui estágio, histórico (sem expor ByUserId além de membros da mesma org como `displayName` do ator) e suas avaliações/notas conforme visibilidade."*

**Lacuna e impacto:**
1. **Notas `Visibility = Author`:** sem regra fechada, um `OrganizationAdmin` poderia ver notas privadas (`Author`) de um `Recruiter` ou um recrutador poderia ler/editar/deletar nota `Author` alheia via endpoint por `noteId`.
2. **Viés de ancoragem (*anchoring*) e privacidade entre avaliadores:** exibir avaliações de outros recrutadores na mesma etapa antes que o avaliador atual envie a sua induz viés de ancoragem e cria pressão de grupo; além disso, a spec não deixa claro se outro recrutador (ou `OrganizationAdmin`) pode sobrescrever uma avaliação alheia.
3. **Vazamento acidental de `CandidateUserId` ou dados de usuário em `actorDisplayName`:** `ApplicationEvent`/`ApplicationMovement` tem `ByUserId` que, em eventos `Applied` e `Withdrawn`, é o **`CandidateUserId`**! Um join ingênuo `ByUserId → AspNetUsers` no histórico do recrutador poderia expor `ApplicationUser.DisplayName` (dado ao vivo da conta!) ou `ByUserId` do candidato, violando o isolamento de identidade do M4.

**Correção sugerida:**
- **Notas `Author`:** filtrar estritamente `n.Visibility == NoteVisibility.Team || n.AuthorUserId == actorUserId` em TODAS as leituras (inclusive para `OrganizationAdmin`!); mutação/exclusão de nota (se existir) restrita a `n.AuthorUserId == actorUserId`, retornando `404` para terceiros.
- **Avaliações:** escrita/edição estritamente no par `(ApplicationId, StageId, actorUserId)` — ninguém edita avaliação de outro avaliador (`404` se tentar por `evaluationId` alheio). Decidir explicitamente na spec sobre visibilidade entre avaliadores: (a) **blind review por etapa** (membro só vê avaliações de terceiros naquela etapa após submeter a sua, enquanto `OrganizationAdmin` vê todas), ou (b) todos os membros ativos da org veem avaliações da etapa (documentando o risco de ancoragem em `docs/SECURITY.md`).
- **Histórico para recrutador:** nunca serializar `ByUserId` no DTO; resolver `actorDisplayName` apenas para ações de staff (`Membership` da mesma organização) — para `Applied`/`Withdrawn`, retornar `actorDisplayName: null` (ou `"Candidate"`), nunca consultar `AspNetUsers` do candidato ao vivo.

**Teste de regressão:**
- Recruiter A cria nota `Author` (`"PRIVADA_A"`) e nota `Team` (`"EQUIPE_A"`). Recruiter B e OrganizationAdmin consultam detalhe e lista de notas: ambos veem `"EQUIPE_A"` e **nunca** `"PRIVADA_A"`; `GET`/`PUT`/`DELETE` por `noteId` da nota `Author` por B ou Admin → `404`.
- Recruiter B tentando editar `Evaluation` de A por ID → `404`.
- Histórico retornado ao recrutador não contém campo `byUserId`, `candidateUserId` nem `email`.

---

### I5 — Privacidade M4 no Kanban, bloqueio a ranking indireto/proxy de score e higiene de texto livre / atributos sensíveis

**Trechos da spec:**
- `docs/M5_SPEC.md:10,15,19,24,34`: *"CriteriaScores? (lista de {Criterion ≤ 60, Score 1–5}, ≤ 10)"*; *"a UI/API pode mostrar CONTAGENS de recomendações por candidatura, nunca um escore agregado usado para ordenar ou decidir"*; *"Kanban mostra apenas Core (nome, cidade, data), nunca CandidateUserId, e-mail ou telefone sem consentimento"*.

**Lacuna e impacto:**
1. **Proxy de ranking/score:** mesmo sem um campo explícito `score`, permitir ordenação ou filtragem por `StrongYesCount`, `CriteriaScores` ou `Recommendation` no Kanban/listagens transforma a contagem em ranking automatizado de fato, violando o princípio de M4/M5 (`DOMAIN_RULES.md:47`, `M5_SPEC.md:19`).
2. **Exposição de `Details`/contato no Kanban:** se um cartão de Kanban carregar o snapshot inteiro ou consultar `CandidateProfiles` ao vivo, vaza `Details`/contato de perfis `Private` ou candidaturas `Withdrawn`/`Rejected`.
3. **Texto livre subjetivo e atributos sensíveis:** `ReasonCode` fechado protege contra motivos discriminatórios estruturados, mas `ApplicationMovement.Note`, `Evaluation.Comment`, `Evaluation.CriteriaScores[].Criterion` e `ApplicationNote.Text` podem receber texto malicioso (caracteres de controle `\0`, bidi/RTLO `\u202E`, payloads XSS para frontend futuro) ou critérios discriminatórios (ex.: `Criterion = "Idade"` ou `"Aparência"`).

**Correção sugerida:**
- **Kanban allowlist:** cartão do Kanban contém exclusivamente `{ applicationId, status, currentStageId, appliedAt, stageEnteredAt, fullName, headline, city, state, country, recommendationCounts? }` — derivado apenas de `CoreSnapshot` + estado + contagens brutas `{ strongNo, no, yes, strongYes }` (sem `averageScore`, `totalScore`, `rank`, `candidateUserId`, `details`, `contact`, `email`, `phone`).
- **Ordenação e filtros por allowlist fechada:** `sort` restrito a `("appliedAt" | "stageEnteredAt")`, `dir` a `("asc" | "desc")`; filtros restritos a `status`, `from`, `to` (e opcionalmente `stageId` validado contra `jobId`). Rejeitar qualquer tentativa de ordenar/filtrar por avaliação/score com `400`.
- **Higiene de texto livre:** aplicar `TextRules` (rejeitar `\0`, controle, bidi/RTLO, limites rígidos, texto puro sem HTML, erros `400` sem eco) em `JobStage.Name`, `ApplicationMovement.Note`, `Evaluation.Comment`, `Evaluation.CriteriaScores[].Criterion` e `ApplicationNote.Text`; aplicar `SensitiveAttributeRules.EnsureNone` (heurística M3) em `Evaluation.CriteriaScores[].Criterion` e `JobStage.Name` (ou documentar explicitamente o escopo e a obrigatoriedade de revisão humana e escape no frontend em `docs/SECURITY.md`).

**Teste de regressão:**
- Candidato com `shareContactInfo=true`, `shareProfileDetails=true` e `VisibleToApplied`: verificar que o cartão em `GET .../pipeline` contém **apenas** campos da allowlist `Core` (sem `email`, `phone`, `summary`, `details`, `candidateUserId`, `averageScore`, `rank`).
- Enviar `?sort=score`, `?sort=strongYes`, `?minScore=4` → `400`; enviar `Note`/`Comment`/`Criterion` com `\0` ou `\u202E` → `400` sem eco.

---

### I6 — Concorrência, ordem global de locks, índice único `(JobId, Order)` na reordenação, idempotência de `move` e concorrência de `Evaluation`

**Trechos da spec e estado atual (`MEMORY.md:23`):**
- `docs/M5_SPEC.md:7,14,28,29,30,31,42`.
- `docs/MEMORY.md:23`: *"NUNCA travar `AspNetUsers` FOR UPDATE fora do `AuthService`... Ordem: `advisory → Job FOR SHARE → ResumeFile FOR SHARE → Application`."*

**Lacuna e impacto:**
1. **Ordem de leitura de `JobStage` no `ApplyAsync` (M4+M5):** ao passar a preencher `CurrentStageId` na criação da candidatura (`M5_SPEC.md:8`), `ApplicationService.ApplyAsync` **deve** consultar `JobStages` (etapa `Kind=Application`) **somente após** `LockJobSharedAsync(jobId)`, garantindo serialização com `StageConfig` (`Jobs FOR UPDATE`).
2. **Deadlock ou falha `23505` ao reordenar etapas sob índice `UNIQUE (JobId, Order)` (`M5_SPEC.md:31`):** um índice único não-deferível no PostgreSQL rejeita atualizações sequenciais do EF Core que trocam a ordem de duas etapas (ex.: `Order 2 ↔ Order 3` falha no primeiro `UPDATE` com `23505`).
3. **Idempotência de `move` (`M5_SPEC.md:14`) vs `If-Match`:** a spec diz *"mover para a mesma etapa = 200 idempotente sem novo movimento"*, mas não define a ordem de checagem (`404 → 428/412 → estado` — como no `Withdraw` do M4) nem se o no-op exige `If-Match` válido (e o que ocorre num retry de rede após timeout, quando o `If-Match` anterior já ficou obsoleto e devolve `412`).
4. **Concorrência de `Evaluation` (`M5_SPEC.md:30`):** *"uma criada, outra 409/atualização conforme If-Match, sem 500"* deixa ambíguo se a API usa `POST` + `PUT` ou `PUT` upsert, e exige capturar **somente** `PostgresErrorCodes.UniqueViolation` (`23505`, lição M3 O3 — nunca engolir `DbUpdateException` genérica!).
5. **Ordem de lock no `StageConfig` e `Move` × `Withdraw`:** confirmar que `StageConfig` trava `Jobs (FOR UPDATE)` e nunca trava `Applications` antes de `Jobs`; `Move`/`Reject`/`Hire`/`Reopen` travam `Jobs (FOR SHARE)` → `Applications (FOR UPDATE)` e nunca travam `AspNetUsers` nem `ResumeFiles`; `Withdraw` trava apenas `Applications (FOR UPDATE)` e valida `Status == Active` sob o lock.

**Correção sugerida:**
- Documentar a ordem global completa do sistema: `advisory(scope, user) → Organizations (FOR UPDATE) → Jobs (FOR SHARE/UPDATE) → JobStages / ResumeFiles (FOR SHARE/UPDATE) → Applications (FOR UPDATE/INSERT)` — **nunca** `AspNetUsers FOR UPDATE` fora de `AuthService`/`OrganizationsController.Create`.
- Na reordenação de `JobStages`, usar estratégia livre de colisão transitória no índice `UNIQUE (JobId, Order)` (ex.: deslocamento temporário `+1000` em transação ou constraint `UNIQUE ("JobId", "Order") DEFERRABLE INITIALLY DEFERRED`).
- Em `move` para a mesma etapa: manter estritamente a ordem `404 (org/job/app/stage) → 428 (sem If-Match) / 412 (If-Match velho) → estado (409 se não Active ou vaga Archived) → 200 no-op sem novo movimento e sem alterar ETag`.
- Em `Evaluation`: definir explicitamente `POST /evaluations` (cria; corrida `23505` → `409 evaluation_already_exists`) e `PUT /evaluations/{evalId}` (edita com `If-Match` obrigatório `428`/`412`) — capturando **exclusivamente** `SqlState == "23505"` no `POST`.

**Teste de regressão:**
- Trocar a ordem de duas etapas (`Order 2 ↔ Order 3`) em `Draft` → `200 OK` sem `23505`; 2 `POST /evaluations` simultâneos do mesmo avaliador/etapa → 1×`201`, 1×`409`, 0×`500`; 10 iterações de `Move` × `Withdraw`, `Move` × `StageConfig`, `Move` × `Archive`, `Move` × `Move` com mesmo `If-Match` → zero `500`/`40P01`.

---

### I7 — Amplificação N+1, contagem sem teto e risco de DoS no Kanban (`GET .../pipeline`)

**Trechos da spec:**
- `docs/M5_SPEC.md:33-34`: *"`GET .../pipeline`: etapas com contagem e cartões paginados por etapa (≤ 50 por página; `page*pageSize ≤ 1000`; filtros por allowlist: status, intervalo de datas; contagem limitada); `no-store`; nenhum CandidateUserId."*

**Lacuna e impacto:**
- Com até 12 etapas e `pageSize = 50`, uma única chamada `GET .../pipeline` pode devolver até **600 cartões** e, se implementada com um loop por etapa, disparar 24+ queries por request (`120 req/min` usuário, `360 req/min` IP).
- Sem definir o limite concreto da *"contagem limitada"* (ex.: `<= 1000` com `countCapped: bool` ou `hasMore`, como M3/M4), uma vaga com milhares de candidaturas executa `COUNT(*)` integral repetidamente.
- Faltam também definição de `CommandTimeout` curto (5 s), filtro opcional `stageId` para paginar uma única coluna sem recarregar as outras 11, e os índices compostos necessários em `Applications`.

**Correção sugerida:**
- Definir `GET .../pipeline` com:
  - Filtro opcional `stageId` (validado contra `jobId` → `404` se alheio);
  - `pageSize` padrão `20`, máximo `50`, `page * pageSize <= 1000` (400 fora da faixa);
  - Contagem limitada a `1000` por etapa (ex.: `COUNT` com `LIMIT 1001` por etapa ou query agrupada com cap) retornando `{ count, countCapped }` (ou `hasMore`), sem `COUNT(*)` ilimitado;
  - Evitar N+1 (ex.: 1 query agrupada de contagens + 1 query com window function `ROW_NUMBER() OVER (PARTITION BY "CurrentStageId" ...)` ou busca restrita ao `stageId` filtrado), com `CommandTimeout = 5 s` e índice composto `(OrganizationId, JobId, CurrentStageId, AppliedAt)` / `(OrganizationId, JobId, CurrentStageId, StageEnteredAt)`.

**Teste de regressão:**
- `GET .../pipeline` com `pageSize=51`, `page=21&pageSize=50` (`>1000`), `page=0`, `from > to`, `status=Invalid`, `status=1`, `stageId` de outra vaga → `400` (e `404` para `stageId` alheio); verificar `Cache-Control: no-store` e ausência de N+1/timeout em vaga com 12 etapas.

---

### I8 — Rate limits: teto por IP ausente em `configuração de etapas` e seleção estrita por metadata

**Trechos da spec:**
- `docs/M5_SPEC.md:37`: *"Rate limits (por metadata/nome, teto por IP encadeado, NUNCA path literal): movimentos 120/min usuário + 360/min IP, avaliação/anotação 60/min + 180/min IP, **configuração de etapas 30/min**, leituras 120/min + 360/min IP. `no-store` em tudo."*

**Lacuna e impacto:**
- A política de **configuração de etapas** (`30/min`) omitiu o teto encadeado por IP (inconsistente com a própria frase *"teto por IP encadeado"* e com M2–M4). Sem o teto por IP, vários membros atrás do mesmo IP não têm teto agregado em operações que adquirem `Jobs FOR UPDATE`!
- Também é necessário nomear explicitamente as políticas (`pipeline-move`, `pipeline-review-write`, `pipeline-stage-write`, `pipeline-read`), encadeá-las em `options.GlobalLimiter` via `AddUserOrIpPolicy` em `Program.cs`, e garantir `429 application/problem+json` + `Retry-After` + `no-store`.

**Correção sugerida:**
- Fixar **`pipeline-stage-write`: `30/min` usuário + `90/min` IP** (encadeado no `GlobalLimiter`), junto com `pipeline-move` (`120/min` + `360/min` IP), `pipeline-review-write` (`60/min` + `180/min` IP) e `pipeline-read` (`120/min` + `360/min` IP), todas por `[EnableRateLimiting(...)]` e antes do middleware de tenant (`Program.cs:217`).

**Teste de regressão:**
- Exercitar as 4 políticas M5 validando teto por usuário e teto encadeado por IP, `429 application/problem+json` + `Retry-After` + `no-store`, e sondagens com `/`, caixa, `;` e `%2F` sem bypass.

---

### I9 — Auditoria, logs e mensagens de erro sem conteúdo de notas, avaliações ou PII

**Trechos da spec:**
- `docs/M5_SPEC.md:37,46`: *"AuditEvent para configuração de etapas, movimento, rejeição, contratação, reabertura, criação/edição de avaliação e anotação — somente ids e códigos, sem Note/Comment/Text."*

**Lacuna e impacto:**
- `AuditEvent` (`ApplicationDbContext.cs:73-81`) possui `Action`, `TargetType`, `TargetId` (max 100), `ActorUserId`, `OrganizationId`, `Ip`. Sem padronizar as ações e impedir que `Note`, `Comment`, `Criterion`, `JobStage.Name` ou nomes do candidato entrem em `TargetId`, `ILogger` ou respostas `400`/`409`, existe risco de vazar texto livre interno em logs/auditoria ou ecoar entradas inválidas em `ValidationProblemDetails`.

**Correção sugerida:**
- Fixar catálogo fechado de `AuditEvent.Action` (`job.stages.updated`, `application.moved`, `application.rejected`, `application.hired`, `application.reopened`, `application.evaluation.created`, `application.evaluation.updated`, `application.note.created`, etc.), gravando apenas `TargetType` (`"Job"` / `"Application"` / `"Evaluation"` / `"ApplicationNote"`) e `TargetId = id.ToString()` (opcionalmente `ReasonCode` apenas se houver coluna dedicada ou sem texto livre — nunca `Note`, `Comment`, `Text`, `Criterion` ou nome de candidato).
- Erros `400` retornam somente nome do campo e mensagem genérica (sem eco).

**Teste de regressão:**
- Criar nota (`"CANARY_NOTE_991"`), avaliação (`"CANARY_COMMENT_992"`, critério `"CANARY_CRIT_993"`), movimentação com nota (`"CANARY_MOVE_994"`) e erros `400` com canários; consultar `AuditEvents` no banco e corpos de resposta de erro garantindo zero ocorrências dos canários.

---

### I10 — Migration segura com backfill de `JobStages` + `CurrentStageId`, criação do template em `JobsController.Create` e integridade relacional

**Trechos da spec:**
- `docs/M5_SPEC.md:6,8,31,44,47`: *"Toda vaga nasce com o template de 7 etapas do domínio"*; *"migration nova sobre o schema do M4, com backfill de CurrentStageId das candidaturas existentes"*; *"Índices únicos `(JobId, lower(Name))`, `(JobId, Order)`, `(ApplicationId, StageId, EvaluatorUserId)`."*

**Lacuna e impacto:**
1. **Backfill em bancos já populados (M3/M4):** vagas existentes no banco não têm `JobStages` e candidaturas existentes não têm `CurrentStageId`. Adicionar `CurrentStageId NOT NULL` diretamente quebra `dotnet ef database update` em ambientes existentes; deixar `CurrentStageId` nullable permanentemente permite candidaturas sem etapa.
2. **Acoplamento com `JobsController.Create`:** o M3 (`JobsController.cs:88-115`) hoje só insere `Job` e `AuditEvent`. No M5, `JobsController.Create` precisa criar as 7 `JobStages` na mesma transação (sobrando 0 vagas sem template).
3. **Unicidade case-insensitive `(JobId, lower(Name))`:** sem coluna `NormalizedName` (padrão M2 em `Skill`/`LanguageProficiency`) ou índice funcional explícito na migration, a restrição fica apenas em memória e pode ser violada sob concorrência ou variações de espaços/caixa.
4. **Imutabilidade de `ApplicationMovement`:** a guarda em `ApplicationDbContext.ValidateTenantWrites` protege `SaveChanges`, mas não `ExecuteUpdateAsync`/`ExecuteDeleteAsync` (lição M4 O4).

**Correção sugerida:**
- Na migration M5 (`Up()`):
  1. Criar `JobStages` (com `NormalizedName` ou índice único funcional `(JobId, lower(Name))`, mais `UNIQUE (JobId, Order)` deferível ou tratado na reordenação, FKs `JobId → Jobs Restrict` e `OrganizationId → Organizations Restrict`);
  2. Adicionar `CurrentStageId` (temporariamente nullable) e `StageEnteredAt` em `Applications`;
  3. SQL de backfill idempotente: para toda `Job` sem etapas, inserir o template de 7 etapas com `OrganizationId = job.OrganizationId`; atualizar `Applications.CurrentStageId` para a etapa `Kind = 'Application'` da vaga e `StageEnteredAt = AppliedAt`;
  4. Alterar `CurrentStageId` e `StageEnteredAt` para `NOT NULL` e adicionar FK `Applications.CurrentStageId → JobStages(Id) Restrict`;
  5. Criar `ApplicationMovements`, `Evaluations` e `ApplicationNotes` com todas as FKs `Restrict` (incluindo `OrganizationId → Organizations` e `ByUserId`/`EvaluatorUserId`/`AuthorUserId → AspNetUsers`), índices compostos de Kanban e `Down()` reverso completo.
- Em `ApplicationDbContext.ValidateTenantWrites`: bloquear `Modified`/`Deleted` para `ApplicationMovement` (como já faz para `ApplicationEvent`), e avaliar trigger PostgreSQL `BEFORE UPDATE OR DELETE` nas tabelas de histórico imutável.

**Teste de regressão:**
- Teste de migração/backfill: inserir vaga M3/M4 sem etapas e candidatura associada (ou validar contra schema pós-migration), comprovar que toda vaga criada via `POST /api/organizations/{orgId}/jobs` nasce com exatamente 7 etapas (`Order` 1..7, `Application` primeira, `Hired` última), que `CurrentStageId` é `NOT NULL` e que tentar duplicar nome de etapa diferindo apenas por caixa/espaços retorna `409`/`400`.

---

## OPTIONAL e RISCOS

### O1 — Retenção e anonimização (LGPD / M8) de `ApplicationNote`, `Evaluation` e `ApplicationMovement.Note` (**RISCO**)

- **Trechos:** `docs/M5_SPEC.md:9,10,11` vs `docs/DOMAIN_RULES.md:18,45` e `docs/SECURITY.md:112`.
- **Impacto:** Notas e comentários de avaliação frequentemente contêm dados pessoais e opiniões sobre o titular (dados pessoais sob LGPD). Com `ApplicationMovement` imutável e FKs `Restrict` em todas as tabelas filhas, o M8 precisará de caminho controlado e auditável para expurgar/anonimizar esses registros ao vencer `RetainUntil` ou em pedido de exclusão do titular.
- **Correção sugerida:** Documentar em `docs/DOMAIN_RULES.md` e `docs/SECURITY.md` que `Evaluation`, `ApplicationNote` e `ApplicationMovement.Note` herdam o prazo `RetainUntil` da candidatura e entram no escopo de expurgo/anonimização do M8 (sem alegar conformidade integral com a LGPD).
- **Teste de regressão:** Verificação documental em `docs/SECURITY.md` e `docs/DOMAIN_RULES.md` + garantia de que nenhum binário ou dado pessoal de avaliação/nota é copiado para logs/auditoria.

### O2 — Campo `StageEnteredAt` ausente no modelo `Application`

- **Trechos:** `docs/M5_SPEC.md:8` (só adiciona `CurrentStageId` e `Status`) vs `docs/M5_SPEC.md:19` (*"ordenação do Kanban só por data de candidatura/data de entrada na etapa"*).
- **Impacto:** Sem `StageEnteredAt` persistido em `Applications`, ordenar o Kanban por data de entrada na etapa exige subconsulta `MAX(At)` em `ApplicationMovements` (custo elevado e `NULL` para candidaturas ainda em `Application`).
- **Correção sugerida:** Adicionar `StageEnteredAt` (`DateTimeOffset`, inicializado com `AppliedAt`, atualizado em toda movimentação real e no backfill) + índice `(OrganizationId, JobId, CurrentStageId, StageEnteredAt)`.
- **Teste de regressão:** Mover candidatura B depois de A para a mesma etapa e verificar ordenação por `stageEnteredAt` `asc`/`desc` estável.

### O3 — Reabertura repetida (`Rejected ↔ Active`) (**RISCO**)

- **Trechos:** `docs/M5_SPEC.md:15`.
- **Impacto:** Alternâncias repetidas `Rejected → Active → Rejected` por um `OrganizationAdmin` inflam o histórico imutável e, no M7, poderiam disparar notificações em excesso ao candidato.
- **Correção sugerida:** Manter a operação restrita a `OrganizationAdmin` com `ReasonCode` obrigatório, `If-Match` e rate limit `pipeline-move` (`120/min`), registrando o risco operacional para o M7 (evitar re-notificações repetidas).
- **Teste de regressão:** Validar que cada reabertura grava `ApplicationMovement` imutável + `AuditEvent` e exige `If-Match` atualizado.

### O4 — Validação de `CriteriaScores`, `JobStage.Name` e enums sem valores numéricos

- **Trechos:** `docs/M5_SPEC.md:6,10,15`.
- **Impacto:** Sem proibir duplicatas de `Criterion` (case-insensitive) dentro de uma `Evaluation`, o mesmo critério pode ser repetido 10 vezes; sem aplicar `TextRules`, caracteres de controle/bidi (`\0`, `\u202E`) entram em nomes de etapas exibidos ao candidato; e enums parseados sem bloquear dígitos/`+`/`-` aceitam `"1"`/`"+1"` (lição M3/M4).
- **Correção sugerida:** Aplicar `TextRules` em todos os campos de texto do M5; validar `CriteriaScores` (≤ 10, `Score` em `1..5`, `Criterion` único case-insensitive por avaliação); rejeitar strings numéricas (incluindo `+` e `-`) em todos os enums (`Kind`, `Recommendation`, `Visibility`, `ReasonCode`, `Status`).
- **Teste de regressão:** Enviar `CriteriaScores` com 11 itens, `Score=0`/`6`, critérios duplicados (`"System Design"` e `"system design"`), e enums numéricos (`"1"`, `"+1"`) → `400` sem eco.

### R1 — Manutenção da barreira central `RevealTo(visibility)` e remoção da propriedade pública `JobApplication.CanShowContact` (**RISCO**)

- **Trechos:** `docs/M5_SPEC.md:24,34`; `src/TalentFlow.Domain/Applications/JobApplication.cs:97,104-105`.
- **Impacto:** No código atual do M4, `JobApplication.CanShowContact` ainda é `public` sem exigir `ProfileVisibility` (M4 O1). Ao expandir `RecruiterApplicationsController` e criar o endpoint de Kanban no M5, qualquer chamada acidental a `CanShowContact` em vez de `RevealTo(visibility)` reintroduziria vazamento de contato de perfis `Private`.
- **Correção sugerida:** Tornar `CanShowContact` `private` em `JobApplication.cs` (mantendo `RevealTo(ProfileVisibility)` como única API pública) antes ou junto com a implementação do M5.
- **Teste de regressão:** Em `GET .../applications/{id}` (detalhe ampliado do M5) e `GET .../pipeline`, alternar perfil do candidato para `Private` após aplicar com `shareContactInfo=true` e `shareProfileDetails=true` → `Details` e `Contact` devem ser `null`/ausentes em todas as leituras de recrutador.
