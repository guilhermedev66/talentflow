# M6 — Revisão independente de desenho de segurança (Assessments)

**Escopo:** revisão somente leitura de `docs/M6_SPEC.md` (rascunho de outro agente), confrontada com `docs/M5_SPEC.md`, `docs/security/M5_DESIGN_REVIEW.md`, `docs/DOMAIN_RULES.md` (M2–M5), `docs/SECURITY.md` e o código existente: `ApplicationDbContext` (filtro de tenant e `ValidateTenantWrites`), `CandidateApplicationQueries` (allowlist de `IgnoreQueryFilters`), `ApplicationService.WithdrawAsync`, `PipelineService`, `ApplicationActionsController`, `FeedbackControllerBase`, `JobApplication` (`RevealTo`, `IsOwnedBy`, idempotência do M4) e `ResumeScanService` (único `BackgroundService`). Nenhum arquivo de `src/` ou `tests/` foi alterado; `dotnet` não foi executado. Os itens abaixo são lacunas, conflitos e riscos de **desenho**, anteriores à implementação.

## Resumo por severidade

- **BLOCKER:** 4
  - **B1** — Caminho do candidato × filtro de tenant: as rotas `/api/candidates/me/assessments...` leem e escrevem entidades `ITenantEntity` sem tenant; a spec não define a allowlist de `IgnoreQueryFilters` nem a origem de `OrganizationId` nas escritas do candidato.
  - **B2** — Visibilidade das respostas incompleta e em conflito com `RevealTo` (M5 regra 9): só `Withdrawn` oculta, mas `Rejected` também deve ocultar; nota/`ObjectiveScore` e rascunhos sem regra; consentimento e dados livres do candidato sem tratamento de retenção.
  - **B3** — Cronômetro e máquina de estados da atribuição: perguntas legíveis antes do `start`, ausência do estado "iniciada", prazo efetivo e tolerância de 30 s indefinidos, `start`/`PUT`/`submit` sem ordem de checagem.
  - **B4** — Gabarito e nota: semântica de pontuação indefinida, nota devolvida ao candidato e reatribuição da mesma versão formam oráculo de gabarito; unicidade "ativa" ambígua.
- **IMPORTANT:** 7 — **I1** IDOR/mass assignment/oráculos na cadeia questionário→versão→pergunta→opção→atribuição→resposta; **I2** matriz de RBAC contraditória e membro-candidato lendo o gabarito do próprio teste; **I3** locks, expiração em background e integração com `Withdraw`/`Reject`/`Hire`/`Move`; **I4** `Idempotency-Key`, limites de corpo e validação de entrada; **I5** antiancoragem e vazamento da nota para Kanban/lista/detalhe; **I6** rate limits, tetos de quantidade e N+1; **I7** auditoria, logs, erros, retenção/LGPD/exportação.
- **OPTIONAL:** 4 — **O1** heurística de atributos sensíveis nos enunciados; **O2** `ApplicationEvent` para atribuição/submissão; **O3** minimização de telemetria e antifraude; **O4** semântica de arquivamento/título/unicidade.

Os `BLOCKER` exigem decisão explícita antes de iniciar a implementação. Os demais viram controles e testes vinculantes na spec pós-revisão. Lacunas de modelo e conflitos com M4/M5 estão nas duas seções finais.

---

## BLOCKER

### B1 — Caminho do candidato × filtro de tenant (`IgnoreQueryFilters`, escrita sem tenant)

**Trechos:**
- `M6_SPEC.md:11-17`: todas as entidades são `ITenantEntity`.
- `M6_SPEC.md:27`: *"Candidato: apenas `/api/candidates/me/assessments...` do próprio `CandidateUserId`"*.
- Código: `ApplicationDbContext.cs:341-342` (`HasQueryFilter(TenantOrganizationId != null && OrganizationId == TenantOrganizationId)`) e `:361-371` (`ValidateTenantWrites`). `CandidateApplicationQueries.cs:25-27`: *"The ONLY place (besides MembershipQueries and PublicJobQueries) that bypasses the tenant query filter"*; `LockOwnAsync` exige que *"the caller sets the tenant before saving"*. `SECURITY.md:15,98`: a allowlist é verificada por `LayerDependencyTests`.

**Impacto:**
1. O candidato **não tem tenant** (a rota é global e não envia `X-Organization-Id`; ele pode ter candidaturas em N organizações). Com o filtro global ativo, toda leitura de `AssessmentAssignment`/`Question`/`AssessmentAnswer` retorna vazio; para "funcionar", o implementador usará `IgnoreQueryFilters` espalhado em controllers/serviços, violando a allowlist (ou **afrouxando o filtro**).
2. `ValidateTenantWrites` rejeita (ou, pior, é contornado) a escrita de `AssessmentAnswer`/`AssessmentResult` sem tenant. Se o implementador resolver aceitando `OrganizationId` do cliente ou lendo-o de um valor do payload, nasce um vetor de cross-tenant write.
3. O job de expiração (`M6_SPEC.md:22`) também roda sem tenant e exige bypass próprio — outro ponto fora da allowlist.
4. Resolver a atribuição só por `AssignmentId` com `IgnoreQueryFilters` sem a cláusula de posse transforma qualquer GUID em IDOR global.

**Correção sugerida:**
- Criar **uma** classe nova `CandidateAssessmentQueries` (e documentá-la como a 4ª entrada da allowlist, com teste em `LayerDependencyTests`); o job de expiração é um método **dessa mesma** classe/serviço, em `UPDATE ... WHERE` set-based.
- Toda consulta do candidato é `Assignment.Application.CandidateUserId == sub` (join por `Application`), com **projeção explícita** (records), nunca entidade. Nunca `AssignmentId` sozinho.
- Nas escritas do candidato, `OrganizationId` vem **sempre do `Application.OrganizationId`** da candidatura travada (`LockOwnAsync`), nunca do corpo. Rotas do candidato não aceitam nem exigem `X-Organization-Id`; role `Candidate` obrigatória (`PlatformAdmin` → 403, como em M2).
- Resposta ao candidato não devolve `OrganizationId`, `VersionId`, `QuestionnaireId` nem `AssignedByUserId` (só nome da organização e título da vaga, como no M4).

**Teste de regressão:** (a) `LayerDependencyTests` falha se `IgnoreQueryFilters` aparecer fora de `MembershipQueries`, `PublicJobQueries`, `CandidateApplicationQueries` e `CandidateAssessmentQueries`; (b) candidato B pedindo `assignmentId` do candidato A (mesma ou outra org) → 404 idêntico ao de ID inexistente; (c) POST `submit` com `organizationId` extra no corpo é ignorado e a linha gravada tem o `OrganizationId` da candidatura; (d) candidato que também é membro de outra org não acessa atribuições por `X-Organization-Id` forjado.

---

### B2 — Visibilidade das respostas incompleta e em conflito com `RevealTo` (M5)

**Trechos:**
- `M6_SPEC.md:8`: *"ficam ocultas ao recrutador quando a candidatura está `Withdrawn` (mesma regra de `RevealTo`)"*; `:28`: *"`Withdrawn` → respostas e texto ocultos"*.
- `DOMAIN_RULES.md` M5 regra 9: *"`Active` e `Hired` mostram Details e contato; **`Rejected` e `Withdrawn` ocultam ambos**"*.
- `M6_SPEC.md:16`: `Text` livre até 4000 caracteres; `:3`: expurgo só no M8.

**Impacto:**
1. **A "mesma regra de `RevealTo`" não é a mesma regra:** `RevealTo` oculta em `Rejected` e `Withdrawn`; a spec só trata `Withdrawn`. Texto livre de 4000 caracteres contém com frequência e-mail, telefone e narrativa pessoal — exatamente o que o M4/M5 escondem após a rejeição. Um recrutador (ou o Admin que reabre) continuaria lendo respostas de candidatos reprovados, o que contradiz a decisão vinculante de ocultar dados após `Rejected`.
2. Nada diz o que acontece com **`ObjectiveScore`/`ObjectiveMax`**, com o **status da atribuição** e com **rascunhos** (`PUT` de respostas não enviadas) nos estados `Withdrawn`/`Rejected`. Rascunho não enviado é dado que o candidato **não** entregou à organização; expô-lo ao recrutador (ou retê-lo) quebra a premissa de "enviados deliberadamente" (`:8`).
3. Sem consentimento específico: o consentimento M4 (`m4-consent-v1`) cobre o snapshot da candidatura, não respostas a questionários criados depois. Respostas **não** passam pelo `shareProfileDetails`; é preciso decidir e registrar a base (a candidatura ao processo seletivo + aviso explícito na tela de início, versão do texto gravada).
4. `Hired`: sem regra; a regra M5 diz que `Hired` mostra.

**Correção sugerida:**
- Uma única função de domínio `JobApplication.RevealAssessmentTo()` (ou o mesmo `RevealTo`) usada por **toda** rota de recrutador que devolva resposta/nota/status detalhado: `Active` e `Hired` mostram; `Rejected` e `Withdrawn` ocultam **respostas, texto e nota** (continua visível apenas o fato "atribuída/enviada/expirada", sem conteúdo).
- Rascunhos: **nunca** visíveis ao recrutador, em nenhum estado; recrutador só lê atribuição `Submitted`. Na transição para `Expired`/`Cancelled` os rascunhos são apagados na mesma transação (minimização); o conjunto enviado é imutável.
- Registrar `AssessmentNoticeVersion` (texto do aviso exibido no `start`) na atribuição, como o `ConsentVersion` do M4; sem aviso aceito no `start` não há resposta.
- Atualizar `DOMAIN_RULES.md` e o item "Privacidade" da spec com esta matriz de estado.

**Teste de regressão:** matriz `Active/Hired/Rejected/Withdrawn/Reopened` × `Submitted/Pending/Expired` × `lista/detalhe/answers/score` com canário `ANSWER_SECRET_42` no texto: ausente em `Rejected` e `Withdrawn` (corpo e `AuditEvents`), presente em `Active` e `Hired`; reabrir `Rejected→Active` volta a exibir; rascunho com canário nunca aparece para recrutador e é removido do banco ao expirar/cancelar.

---

### B3 — Cronômetro e máquina de estados da atribuição

**Trechos:**
- `M6_SPEC.md:15`: `Status {Pending, Submitted, Expired, Cancelled}`, `StartedAt?`.
- `M6_SPEC.md:21`: *"`GET` da avaliação pendente (perguntas sem gabarito/pontos); `POST start` registra `StartedAt` no servidor (inicia o cronômetro); … Servidor valida prazo (`DueAt`) e `TimeLimitMinutes` (tolerância 30 s)"*.

**Impacto:**
1. **O `GET` devolve as perguntas antes do `start`.** O candidato lê o teste inteiro, pesquisa/consulta terceiros ou IA sem o relógio correr e só então chama `start` e envia em segundos. O limite de tempo vira decorativo.
2. Não existe estado "iniciada": `Pending` com `StartedAt` não nulo e `Pending` sem `StartedAt` são estados diferentes, mas o índice único e a expiração os tratam igual.
3. Indefinidos: `start` repetido (deve ser idempotente e **nunca** reiniciar o relógio); `start` após `DueAt`; `PUT` de rascunho antes do `start` ou depois do limite; `submit` sem `start` (se permitido, o limite nunca é aplicado); onde se aplica a tolerância (se também estender `DueAt`, o prazo calendário ganha 30 s indevidos); relógio de referência (app vs banco); fuso/`DateTimeOffset`.
4. `TimeLimitMinutes` está na **versão** (imutável), mas o prazo efetivo só pode ser calculado no `start`; sem gravar o resultado, uma regra futura mudaria atribuições em andamento.

**Correção sugerida:**
- Adicionar o estado `InProgress` (ou coluna `ExpiresAt` não nula após o `start`). Transições: `Pending → InProgress → Submitted`; `Pending|InProgress → Expired|Cancelled`; tudo mais é terminal.
- `GET` da atribuição antes do `start` devolve **somente metadados** (título, número de perguntas, limite de tempo, `DueAt`, aviso); as perguntas só vêm depois do `start` e só enquanto `InProgress`. Depois de `Submitted`, o candidato **não** relê as perguntas (ou recebe apenas as próprias respostas, sem gabarito).
- `start` (idempotente): exige `Pending`, `now <= DueAt`, candidatura `Active`, vaga não `Archived`; grava `StartedAt = now` **uma vez** e `ExpiresAt = min(DueAt, StartedAt + TimeLimitMinutes)`; repetir devolve o mesmo `StartedAt`/`ExpiresAt` com 200.
- `PUT` e `submit` exigem `InProgress` e `now <= ExpiresAt` (+ tolerância de 30 s **somente** para o `ExpiresAt` derivado do limite de tempo, nunca para `DueAt`); `submit` sem `start` → 409 `assessment_not_started`. Relógio único: `TimeProvider` do servidor (testável com relógio fake).
- Ordem de respostas fixa: 404 (posse) → 428/412 (`If-Match`) → 409 (estado/prazo) → 400 (conteúdo). Prazo vencido grava a transição para `Expired` e responde 409 `assessment_expired` sem aceitar conteúdo.

**Teste de regressão:** `GET` antes do `start` sem perguntas; `start` duplo não altera `StartedAt`; `submit` sem `start` → 409; `submit` em `ExpiresAt + 29 s` (limite de tempo) → 200 e em `+31 s` → 409; `submit` em `DueAt + 1 s` com limite maior → 409 (sem tolerância no prazo); `PUT` rascunho após `ExpiresAt` → 409; relógio fake em todos os casos.

---

### B4 — Gabarito, pontuação e reatribuição formam um oráculo

**Trechos:**
- `M6_SPEC.md:9`: *"Gabarito, pesos e notas internas nunca vão ao candidato"* (`ObjectiveScore` não é citado).
- `M6_SPEC.md:14`: `Points? (0–100; só em escolha)`, `IsCorrect` por opção; `:17`: `ObjectiveScore?`, `ObjectiveMax?`; `:15`: *"Único ativo por (ApplicationId, VersionId)"*; `:20`: *"Sem reatribuição para a mesma versão enquanto houver ativa"*.

**Impacto:**
1. A regra de pontuação de `MultiChoice` não existe (tudo-ou-nada ou parcial). Parcial por opção devolve informação por opção; combinada com qualquer retorno da nota, permite inferir o gabarito.
2. Se `ObjectiveScore`/`ObjectiveMax` voltarem ao candidato (a spec não proíbe), cada submissão revela quantos pontos acertou. Combinado com **reatribuição** (a atribuição `Expired`/`Cancelled` deixa de ser "ativa"; `Submitted` pode não contar como ativa), o mesmo teste pode ser feito de novo e o candidato faz busca binária no gabarito. O recrutador pode, por erro ou colusão, reatribuir indefinidamente.
3. `ObjectiveMax` revela o total de pontos e, por diferença, quais perguntas valem mais.
4. `Points` sem `IsCorrect` consistente (ex.: `SingleChoice` com 0 ou 2 corretas; `MultiChoice` sem correta; `ShortText` com `Points`) produz nota ambígua ou negativa e erro 500 no cálculo.
5. Sem versão `Published` com validação de "pontuável", qualquer rascunho vira publicável.

**Correção sugerida:**
- Decisão vinculante: **o candidato nunca recebe nota, pontos, acertos nem `ObjectiveMax`**; a resposta de `submit` é só `{ status: "Submitted", submittedAt }`. Quem lê a nota é o recrutador/Admin (ver I5).
- Pontuação determinística e documentada: `SingleChoice` = `Points` se a opção marcada é a correta, senão 0; `MultiChoice` = tudo-ou-nada (conjunto selecionado == conjunto correto); texto não pontua (nunca por IA/heurística). Calculada **no servidor, uma vez**, dentro da transação do `submit`, sobre a versão congelada.
- Validar na **publicação** (400 `version_invalid`): ≥ 1 pergunta; escolha com 2–10 opções; `SingleChoice` com exatamente 1 correta; `MultiChoice` com ≥ 1 correta; `Points` somente com `IsCorrect` configurado e `Points` ≥ 0; soma dos pontos ≤ teto (ex.: 1000); texto sem opções e sem `Points`.
- Unicidade: índice único parcial `(ApplicationId, VersionId) WHERE Status IN ('Pending','InProgress','Submitted')`. Reatribuir a mesma versão só se a anterior estiver `Cancelled`/`Expired` **sem** `StartedAt` (nunca iniciada); depois de iniciada, nova tentativa exige **nova versão** (outra `QuestionnaireVersion`). Máximo de atribuições por candidatura (ex.: 5).

**Teste de regressão:** nenhuma resposta ao candidato contém `score`, `points`, `isCorrect`, `max` (varrer o JSON de `GET`, `start`, `PUT`, `submit` e replay); reatribuir mesma versão após `Submitted` ou `Expired` iniciada → 409; publicar versão com `SingleChoice` sem correta → 400; `MultiChoice` parcial recebe 0; cálculo repetido com os mesmos dados dá o mesmo resultado; canário de gabarito ausente em `AuditEvents` e erros.

---

## IMPORTANT

### I1 — IDOR/BOLA, mass assignment e oráculos na cadeia questionário → versão → pergunta → opção → atribuição → resposta

**Trechos:** `M6_SPEC.md:7` (filhos por `(child.Id == id && child.ParentId == parent.Id)`), `:16` (`SelectedOptionIds?`), `:21` (*"opções pertencentes à pergunta"*), `:32` (*"IDs de outra pergunta/versão/org → 400 genérico ou 404"*).

**Lacunas e impacto:**
- *"400 genérico **ou** 404"* é decisão em aberto: 400 vs 404 diferenciados vira oráculo de existência de `questionId`/`optionId` de outra organização (UUID, mas ainda um oráculo). 
- `POST .../applications/{id}/assessments` recebe `versionId`: deve ser resolvido pelo tenant (`Version.QuestionnaireId` da própria org); `versionId` de outra org ou de outra org via `questionnaireId` forjado deve ser **404 uniforme**, jamais 400.
- Corpo do candidato nunca pode trazer `OrganizationId`, `AssignmentId` (vem da rota), `Status`, `StartedAt`, `ObjectiveScore`, `AssignedByUserId`, `DueAt`. DTOs explícitos.
- `SelectedOptionIds` é uma lista no cliente: duplicados, vazia em obrigatória, mais de uma em `SingleChoice`, opções de outra pergunta da mesma versão, opções de versão diferente. Todas as respostas inválidas devem produzir **o mesmo 400** (`answers_invalid`), sem apontar qual pergunta/opção falhou além do campo.
- `PUT` de rascunho: semântica de substituição total (idempotente) vs merge; com `If-Match` na atribuição.

**Correção sugerida:** uma única rotina de resolução `(org → job → application → assignment)` para recrutador e `(sub → assignment)` para candidato; opções validadas por join `(OptionId, QuestionId, VersionId)` contra a versão congelada; erro único e genérico; `PUT` substitui por inteiro, com `If-Match` (428/412).

**Teste de regressão:** matriz IDOR (outra org, outra vaga, outra candidatura, outro candidato, atribuição de outra versão) → 404 idêntico byte a byte; `optionId` de outra pergunta / de outra versão / inexistente → mesmo 400; campos extras no corpo são ignorados (a linha gravada tem os valores do servidor); duplicados e excesso de opções → 400.

---

### I2 — Matriz de RBAC contraditória e membro-candidato lendo o gabarito

**Trechos:** `M6_SPEC.md:26`: *"criar/editar Draft/publicar/aposentar: OrganizationAdmin e Recruiter (publicar e aposentar só Admin)"* — a frase afirma e nega a mesma permissão. `:8`/`:28`: candidatura própria → 404 apenas nas rotas de recrutador **sobre a candidatura**.

**Impacto:**
1. Ambiguidade de implementação: um `Recruiter` pode ou não publicar? Publicar congela o teste e o libera para candidatos; é decisão de Admin (consistente com `hire`/`reopen`).
2. **Conflito de interesse não coberto:** o M5 (regra 12) bloqueia avaliação/nota por quem também é candidato da vaga. Aqui, um membro que se candidatou **antes** de entrar na organização (o M4 só bloqueia candidatura de quem já é membro) tem acesso de leitura às rotas de **questionário/versão**, que expõem `IsCorrect` e `Points` do **seu próprio teste**. É vazamento de gabarito direto; o 404 de `IsOwnedBy` não cobre porque a rota é da versão, não da candidatura.
3. Rotas de questionário não são escopadas por vaga; qualquer recrutador da organização lê/edita qualquer questionário. Aceitável, mas precisa estar escrito.

**Correção sugerida:**
- Matriz fechada: criar/editar Draft/clonar/descartar Draft e atribuir/cancelar atribuição = `Recruiter` e `OrganizationAdmin`; **publicar e aposentar = só `OrganizationAdmin`** (`OrganizationRouteAdmin`; Recruiter → 404 uniforme, como `hire`).
- Em toda rota de recrutador que devolve `IsCorrect`/`Points`/enunciado de uma versão atribuída: se o ator possui **qualquer** candidatura (não removida) com atribuição daquela versão (ou, mais simples, qualquer candidatura em vaga da organização), responder 404 uniforme. Versão sem atribuição ao ator continua legível.
- Declarar que o escopo de questionários é a organização inteira.

**Teste de regressão:** `Recruiter` publicando/aposentando → 404; membro adicionado depois de candidatar-se e que recebeu atribuição: `GET` da versão/perguntas com gabarito → 404, `POST` de atribuição/cancelamento sobre a própria candidatura → 404; sem atribuição própria → 200.

---

### I3 — Locks, expiração em background e integração com `Withdraw`/`Reject`/`Hire`/`Move`

**Trechos:** `M6_SPEC.md:22` (*"Desistência/rejeição da candidatura → atribuição `Cancelled` na mesma transação do movimento"*; job de background), `:23` (*"advisory(candidato) → Job FOR SHARE → Application FOR UPDATE → Assignment FOR UPDATE"*). Código: `ApplicationService.WithdrawAsync:120-137` usa só `LockOwnAsync` (Application) e `PipelineService.RunAsync` tem a ordem Job SHARE → Application UPDATE; `SECURITY.md:128` fixa a ordem global **advisory(user) → Job → Application → ResumeFile**.

**Lacunas e impacto:**
- A ordem proposta é compatível, mas está **incompleta**: não cobre `QuestionnaireVersion` (atribuir exige versão `Published`; `retire` concorrente deixaria atribuir uma `Retired`), nem `Questionnaire` (criar versão Draft contígua exige lock da linha para o contador `Number`), nem o `Result`.
- `Hire` e `Reject` do M5 não citam atribuição; só rejeição/desistência cancelam. **`Hired`** deixaria atribuição `Pending` aberta e `Move` para fora da etapa `Assessment` também (candidato continua podendo enviar). Falta regra: a atribuição só é executável com candidatura `Active`; movimento para fora de `Assessment` não cancela, mas bloqueia `start`/`submit` enquanto a candidatura não estiver na etapa `Assessment`? (decidir).
- `Reopen` (M5) depois de `Rejected`: a atribuição `Cancelled` não volta; a decisão precisa estar escrita.
- A expiração em background roda sem lock de `Application`; um `UPDATE ... SET Status='Expired' WHERE Status IN ('Pending','InProgress') AND ExpiresAt < now` concorrente com um `submit` precisa de condição de estado na própria cláusula (ou `FOR UPDATE SKIP LOCKED`), senão sobrescreve `Submitted` por `Expired` (perda de dados) ou o contrário.
- `PipelineService` e `WithdrawAsync` passam a depender do módulo de assessments (acoplamento Application→Assessments; arquitetura em camadas, `ARCHITECTURE.md`).

**Correção sugerida:**
- Ordem global estendida e documentada em `SECURITY.md`: **advisory(user) → Job → Application → Questionnaire → Version → Assignment**; `AspNetUsers` nunca. Atribuir: Job SHARE → Application **UPDATE** (a checagem `Active`+etapa não pode mudar) → Version SHARE (confere `Published`) → insert. Publicar/aposentar: Version UPDATE (sem Application). Criar Draft: Questionnaire UPDATE.
- Cancelamento em lote por transição (`Reject`, `Withdraw`, `Hire`): um método de domínio/serviço `CancelOpenAssignmentsAsync(applicationId)` chamado **dentro** da transação do movimento, após o lock da `Application`, `UPDATE` condicionado a `Status IN (Pending, InProgress)`.
- Expiração: `UPDATE` set-based com a mesma condição de estado e `xmin`/`WHERE Status` (nunca lê-modifica-grava sem condição); rodar idempotente por lote com `LIMIT`; checagem lazy usa a mesma função.
- Documentar o resultado de cada corrida (um vence, o outro 409; nenhum 500/`40P01`).

**Teste de regressão:** corridas determinísticas `submit×cancel`, `submit×expiração`, `submit×withdraw`, `submit×reject`, `assign×assign` (duas atribuições → 1 `201` e 1 `409`), `assign×retire`, `publish×assign`, `move para fora da etapa × start`; sem 500/`40P01`; `Expired` nunca sobrescreve `Submitted`; `Hired`/`Rejected` deixam 0 atribuições abertas; o teste de ordem de locks do `SECURITY.md` cobre as novas tabelas.

---

### I4 — `Idempotency-Key`, limites de corpo e validação de entrada

**Trechos:** `M6_SPEC.md:21` (*"`POST submit` único com `Idempotency-Key` … envio duplicado com mesma chave → replay; sem chave igual → 409"*), `:16` (`Text ≤ 4000`), `:32` (`TextRules`).

**Lacunas:**
- Escopo, TTL, hash do corpo e mapeamento de erro da chave não seguem o M4 (`DOMAIN_RULES.md` M4 regra 3: escopo `(usuário, vaga, chave)`, 24 h, hash do corpo, corpo diferente → **422** `idempotency_key_reused`). A frase "sem chave igual → 409" é ambígua.
- Onde guardar a chave (colunas em `AssessmentAssignment`, como o M4 faz em `Application`); o replay deve devolver a **resposta original** sem recalcular nota.
- Limite de **corpo**: 30 perguntas × 4000 caracteres ≈ 120 KB de texto, mais opções; sem teto de request (padrão do Kestrel é 30 MB), um `PUT` de rascunho grande e frequente é amplificação de escrita. Falta limite por pergunta de `ShortText` (ex.: 500) vs `LongText` (4000), no máximo de IDs por `SelectedOptionIds` (≤ 10) e limite de profundidade/array.
- `TextRules` rejeita caracteres de controle; respostas `LongText` legítimas têm `\n`/`\t`. Decidir o conjunto permitido (permitir `\n`, `\r\n`, `\t`; rejeitar `\0`, demais controles e bidi), normalização Unicode e contagem em *code points* ou UTF-16.
- Texto exato "texto puro" não é validado contra HTML; é aceitável (o frontend escapa), mas deve estar escrito como no M4.

**Correção sugerida:** idempotência idêntica ao M4 (mesma chave+corpo → 200 com a resposta original; corpo diferente → 422; chave diferente em atribuição já `Submitted` → 409 `assessment_already_submitted`); corpo máximo de ~256 KB nas rotas de resposta (atributo de limite por endpoint); limites por tipo; regra de caracteres por tipo; `Idempotency-Key` ≤ 64.

**Teste de regressão:** replay devolve o mesmo corpo/`submittedAt`; corpo diferente com mesma chave → 422; duplo `submit` concorrente com chaves diferentes → 1 `200` e 1 `409`; corpo > limite → 413; `\0`, `‮`, `​` em `Text` → 400 sem eco; `\n` em `LongText` → 200; `ShortText` > limite → 400.

---

### I5 — Antiancoragem e vazamento da nota para as outras superfícies

**Trechos:** `M6_SPEC.md:6` (*"nota objetiva é informativa; nunca move, rejeita, ordena Kanban nem filtra candidatos"*), `:28` (recrutador lê respostas e nota em `.../assessments`). Referência: M5 regra 11 (antiancoragem) e `M5_DESIGN_REVIEW.md` I4/I5.

**Impacto:**
1. **Conflito com M5:** o M5 só mostra avaliações de outros depois que o recrutador envia a própria na etapa. A nota objetiva visível desde o início ancora o avaliador exatamente do mesmo jeito. A spec não aplica a regra.
2. Os "nunca ordena/filtra" estão como princípio, sem **onde** a nota pode aparecer. Risco de o implementador adicionar `assessmentStatus`/`objectiveScore` a `RecruiterApplicationsController.List/Get` e ao `Card` do Kanban (o Kanban só tem campos `Core`; `sort`/`minScore` já devolvem 400 após o ADV-007).
3. `Submitted` à vista na lista permite filtrar "quem fez" indiretamente; aceitável como status, não como nota.

**Correção sugerida:**
- Nota (`ObjectiveScore`/`ObjectiveMax`) e respostas **só** na rota própria `GET .../applications/{id}/assessments[/{assignmentId}]`; nunca em `List`, `Get` detalhe, Kanban, `Evaluation` ou `ApplicationNote`. Nenhum parâmetro `sort`/`filter`/`minScore` que referencie assessments em qualquer rota (400).
- Antiancoragem: o `Recruiter` vê a nota objetiva e as respostas depois de enviar a **própria** avaliação para a etapa `Assessment` da candidatura (mesma regra do M5); `OrganizationAdmin` vê tudo. Alternativa mais simples a decidir: a nota nunca aparece ao `Recruiter` antes da avaliação.
- Status da atribuição em `List` é permitido apenas se for texto neutro (`Pending|InProgress|Submitted|Expired|Cancelled`), sem número.

**Teste de regressão:** varrer `List`, `Get`, Kanban (`pipeline`), `evaluations`, `notes` em busca de `objectiveScore`/canário; `?sort=score|objectiveScore`, `?minScore` → 400; `Recruiter` sem avaliação própria → nota/ respostas omitidas (ou 409/oculta conforme decisão); mover/rejeitar/ordenar não muda com notas altas/baixas (teste do critério `M6_SPEC.md:40`).

---

### I6 — Rate limits, tetos de quantidade e custo de consulta

**Trechos:** `M6_SPEC.md:14` (≤ 30 perguntas, ≤ 10 opções), `:34` (limites por política).

**Lacunas:** não há teto de **questionários por organização**, **versões por questionário**, **atribuições por candidatura/organização** nem de **rascunhos por atribuição**. Clonar Draft multiplica linhas (30 perguntas × 10 opções por clone). Sem política para: listagem do candidato (`GET /api/candidates/me/assessments`), listagem de questionários/versões, leitura de respostas; paginação e `pageSize` máximo; custo de detalhe (versão com 30 perguntas × 10 opções sem N+1); timeouts de comando como no Kanban. `submit` precisa limitar também **por atribuição** (não só por usuário) para barrar tentativa em massa. O teto por IP encadeado deve seguir o padrão do M5 (metadata por endpoint, 429 `application/problem+json` com `Retry-After`, `no-store`, variações de caminho `/`, caixa, `;x=1`, `%2F`).

**Correção sugerida:** tetos (valores a confirmar): 100 questionários não arquivados e 20 versões por questionário por org; 5 atribuições por candidatura; 200 atribuições `Pending/InProgress` por org; listagens paginadas (`pageSize ≤ 50`, profundidade ≤ 1000); detalhe de versão em **2 consultas** (perguntas + opções com `Include` limitado/`AsSplitQuery`); `SetCommandTimeout(5 s)`; políticas de rate limit para **todas** as rotas listadas (gestão, leitura, candidato, atribuição, publicar/aposentar mais restritivo).

**Teste de regressão:** exceder cada teto → 409 `limit_reached`; contagem de consultas constante no detalhe (teste com contador de comandos); 429 em todas as políticas com as sondagens de caminho; paginação > limite → 400.

---

### I7 — Auditoria, logs, erros, retenção, exportação e exclusão (LGPD)

**Trechos:** `M6_SPEC.md:3` (expurgo no M8), `:33` (*"Auditoria só com ids e códigos"*). Referências: `SECURITY.md` M2 (exportação com *allow-list DTO*, solicitação de exclusão apenas registrada), M4 (retenção `RetainUntil`), `DOMAIN_RULES.md` M5 regra 14.

**Lacunas:**
- Sem lista de ações auditáveis (`questionnaire.created`, `version.published`, `version.retired`, `assessment.assigned|started|submitted|cancelled|expired`, `assessment.answers.read`?) e de **o que não entra** (enunciado, opção, texto, nota, gabarito).
- **Leitura de respostas por recrutador** é acesso a dado pessoal: o M4 audita o download de currículo (`application.resume.downloaded`); o equivalente aqui é auditar `assessment.answers.read` (ator, atribuição, sem conteúdo), com rate limit.
- Respostas **não** estão na exportação de dados do titular (M2, allowlist) nem têm regra de retenção: devem entrar na exportação do candidato e seguir o `RetainUntil` da candidatura (M4 regra 9). Hoje a spec diz só "M8".
- Erros de validação não devem ecoar enunciado/texto/opções; `ProblemDetails` com nome de campo genérico (por índice de pergunta no máximo).
- FKs para usuários (`CreatedBy`, `AssignedByUserId`) `Restrict` — documentar para o M8 como em `Job.CreatedByUserId`.

**Correção sugerida:** lista fechada de ações de auditoria (ids/códigos); auditar leitura de respostas; incluir `assessments` (respostas do próprio candidato, sem gabarito/nota) no export M2; atrelar `AssessmentAnswer`/`Result` a `Application.RetainUntil` para o expurgo do M8 (marcar na spec e no `DOMAIN_RULES.md`); nenhum conteúdo em logs.

**Teste de regressão:** canários em enunciado/opção/resposta ausentes em `AuditEvents`, logs capturados e `ProblemDetails`; leitura de respostas gera `AuditEvent` sem conteúdo; export do candidato contém as respostas dele e não contém `isCorrect`/nota; teste que falha se um `DELETE` físico de resposta ocorrer fora do job de expiração/cancelamento de rascunho.

---

## OPTIONAL

- **O1 — Heurística de atributos sensíveis nos enunciados.** O M3 aplica `SensitiveAttributeRules` a descrição/requisitos; o M5 não aplica a notas (decisão documentada). Questionários **perguntam** ao candidato, o que pode coletar dado sensível (saúde, religião, orientação) via `ShortText`/`LongText`. Recomenda-se aplicar a mesma heurística (heurística, não garantia) a `Prompt` e opções na **publicação** (400 sem eco) e documentar a limitação. Teste: `Prompt` com termo da lista → 400.
- **O2 — `ApplicationEvent` para atribuição/submissão.** `DOMAIN_RULES.md` M4 regra 12/M5 regra 8 pedem eventos seguros no histórico. Decidir se `AssessmentAssigned`/`AssessmentSubmitted` entram na linha do tempo do candidato (somente tipo + data, sem versão/título/nota) ou se ficam só em `AuditEvent`. Qualquer escolha precisa respeitar a projeção do candidato (M5 regra 10, etapa visível). Teste: timeline do candidato sem versão/nota/gabarito.
- **O3 — Minimização de telemetria e antifraude.** A spec não prevê (e não deve prever sem decisão) coleta de IP/user-agent/foco de aba por resposta. Registrar como decisão: **sem proctoring** e sem armazenar IP nas respostas (o `AuditEvent` já guarda IP; não duplicar). Teste: linhas de resposta sem colunas de dispositivo/IP.
- **O4 — Semântica de arquivamento, título e unicidade.** `Questionnaire.ArchivedAt` não tem rota/efeito definido (arquivar bloqueia nova atribuição e novas versões? mantém leitura de atribuições existentes?). Título único por organização (case-insensitive) evita confusão; título só na versão congelada que o candidato vê, para que renomear o contêiner não altere um teste em andamento. Teste: arquivar impede atribuir; renomear não muda o título visto numa atribuição existente.

---

## Lacunas de modelo (FKs, índices, estados)

| Entidade | Lacuna | Recomendação |
|---|---|---|
| `AssessmentAssignment` | Sem `JobId` e `StageId`; as rotas do M5 resolvem `(app.Id, app.JobId)`; sem `OrganizationId` explícito além do `ITenantEntity` | Copiar `JobId` e `OrganizationId` da candidatura no servidor; guardar `StageId` (FK `Restrict`) da etapa `Assessment` de origem e incluí-lo na regra `IsReferencedAsync`/`stage_in_use` do M5 se o histórico for exigido |
| `AssessmentAssignment` | Estados: falta `InProgress`; `Pending` com e sem `StartedAt` são confundidos (B3); `ExpiresAt` ausente; `CancelledReason`/`CancelledAt` ausentes | Adicionar `InProgress`, `ExpiresAt`, `CancelledAt`, `ExpiredAt`; transições em método de domínio com guarda de estado terminal |
| `AssessmentAssignment` | Índice único "ativo" não definido (B4) | Único parcial `(ApplicationId, VersionId) WHERE Status IN ('Pending','InProgress','Submitted')` |
| `AssessmentAssignment` | Idempotência do `submit` sem colunas | `SubmitIdempotencyKey` (≤ 64), `SubmitBodyHash`, `SubmitResponse` (ou recomputar sem nota); índice único `(Id, SubmitIdempotencyKey)` |
| `AssessmentAssignment` | `AssignedByUserId` com FK para usuário sem `OnDelete` definido | `Restrict`, M8 anonimiza (igual `Job.CreatedByUserId`) |
| `AssessmentAnswer` | `SelectedOptionIds?` como array perde integridade referencial; permite opção de outra pergunta | Tabela filha `AssessmentAnswerOption (AnswerId, OptionId, QuestionId)` com FK composta `(OptionId, QuestionId)` → `QuestionOption`; ou coluna `jsonb` validada no domínio **e** `CHECK`; preferir tabela filha |
| `AssessmentAnswer` | `OrganizationId`, `UpdatedAt`, estado rascunho vs enviado | Coluna `IsDraft` ou tabela separada para rascunho (apagável, B2); `OrganizationId` copiado do `Application` |
| `AssessmentAnswer` | Único `(AssignmentId, QuestionId)` ok; falta FK `QuestionId` pertencer à `VersionId` da atribuição | Validar no domínio; `CHECK` não é possível — usar FK composta `(QuestionId, VersionId)` com `Question(Id, VersionId)` único |
| `AssessmentResult` | Separado ou coluna? `ObjectiveMax` sem regra quando nenhuma pergunta pontua; tipo numérico | Único `(AssignmentId)`; `decimal` ou `int`; `null` quando não há perguntas pontuáveis; imutável (ChangeTracker); sem recálculo |
| `Question` | Unicidade e contiguidade de `Order`; limites ≤ 30 sem constraint | Único `(VersionId, Order)`; contagem validada sob lock da versão `Draft`; `Kind` convertido para texto (como `StageKind`) |
| `QuestionOption` | Sem `Order`; ≤ 10 sem constraint; `IsCorrect` consistente por tipo (B4) | Único `(QuestionId, Order)`; validação na publicação |
| `QuestionnaireVersion` | `Number` contíguo só por convenção; só uma `Draft` por questionário sem índice | Único `(QuestionnaireId, Number)` e único parcial `(QuestionnaireId) WHERE Status='Draft'`; criação sob `Questionnaire FOR UPDATE`; `PublishedAt`/`RetiredAt`; transições `Draft→Published→Retired`; rota para **descartar Draft** |
| `QuestionnaireVersion` | Imutabilidade só no texto da spec | Guarda no `DbContext` (como `ApplicationEvent`): `Question`, `QuestionOption`, `QuestionnaireVersion` (exceto transição de status), `AssessmentAnswer` e `AssessmentResult` enviados rejeitam `UPDATE`/`DELETE` |
| Todas | `OnDelete` e FKs não declarados | `Restrict` em todas as relações (padrão M5); tenant `OrganizationId` com FK para `Organization` e índice |
| `Questionnaire` | `CreatedBy` FK usuário, `Title` único por org (O4) | `Restrict`; índice único `lower("Title")` por org entre não arquivados |

## Conflitos com M4 e M5

1. **`RevealTo` (M5 regra 9) × spec M6 (B2):** a spec cita a "mesma regra" mas só `Withdrawn` oculta; `Rejected` precisa ocultar. Atualizar a spec e o `DOMAIN_RULES.md`.
2. **Antiancoragem (M5 regra 11/I4) × nota visível (I5):** a nota objetiva é dado de avaliação e precisa seguir a regra, senão o M6 desfaz a decisão vinculante do M5.
3. **Conflito de interesse (M5 regra 12) × leitura de gabarito (I2):** o M5 só trata notas/avaliações; o M6 precisa estender para rotas de questionário.
4. **Allowlist de `IgnoreQueryFilters` (M3/M4/`SECURITY.md:15,98`) × caminho do candidato (B1):** a spec cria um 4º ponto de bypass sem declará-lo.
5. **Ordem global de locks (`SECURITY.md:128`) × M6 (I3):** a ordem da spec omite `Questionnaire`/`Version`; `PipelineService` e `WithdrawAsync` precisam do cancelamento na mesma transação, sem inverter a ordem (`Application` antes de `Assignment`). `WithdrawAsync` hoje não toma `Job FOR SHARE`; avaliar se cancelar atribuições exige o mesmo prefixo de lock do M5.
6. **Idempotência (M4 regra 3) × `submit` (I4):** mesmo padrão (422 para corpo diferente, 24 h), não "409 sem chave igual".
7. **Etapa `Assessment` (M5):** `StageKind.Assessment` pode existir em etapas `Custom` renomeadas e em mais de uma etapa (só `Application`, `Offer`, `Hired` são únicas). A regra "etapa atual `Kind = Assessment`" vale para qualquer uma delas; documentar e testar (uma etapa `Assessment` custom também permite atribuir).
8. **Retenção (M4 regra 9 / M5 regra 14) e exportação (M2):** respostas, rascunhos e nota precisam constar do `RetainUntil` e da exportação, não só "M8" (I7).
9. **Exposição do estado `Hired`/`Reopen`:** a spec não trata `Hired` nem `Reopen`; definir (I3).
10. **`ApplicationEvent` (M4 regra 12):** decisão aberta sobre eventos de assessment (O2).

## Tabela resumo de testes adversariais mínimos

`Adversarial/M6` deve cobrir, no mínimo: IDOR por rota (organização, vaga, candidatura, candidato, versão, questão, opção); matriz de RBAC (Recruiter vs Admin em publicar/aposentar); candidatura própria e membro-candidato (B1, I2); `RevealTo` por estado (B2); cronômetro com relógio fake (B3); oráculo de gabarito e reatribuição (B4); corridas `submit×cancel|expire|withdraw|reject|assign|retire|publish` (I3); idempotência e limites de corpo (I4); ausência de nota em Kanban/lista/detalhe e de efeito automático (I5); rate limits com sondagens de caminho e tetos de quantidade (I6); canários em auditoria/logs/erros/export (I7); enum com `+` e texto/bidi nas entradas (já exigido em `M6_SPEC.md:41`).
