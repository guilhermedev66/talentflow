# M6 — Assessments (questionários versionados): spec de design (rascunho para revisão de segurança)

Escopo: questionários criados pela organização, versionados e imutáveis depois de publicados; atribuição a uma candidatura na etapa `Assessment`; respostas do candidato (uma única submissão); leitura das respostas pelo recrutador; correção objetiva opcional apenas como informação. Agendamento/notificação = M7; métricas = M8; expurgo/anonimização das respostas = M8.

## Princípios vinculantes (herdados de M1–M5)
- Nenhuma decisão automática: a nota objetiva é **informativa**; nunca move, rejeita, ordena Kanban nem filtra candidatos. Sem ranking a partir de respostas ou notas.
- Tenant/IDOR: tudo em `/api/organizations/{orgId}/...` com policies declarativas; filhos por `(child.Id == id && child.ParentId == parent.Id)`; 404 uniforme; candidato sem rota de recrutador; recrutador sem rota de candidato sobre candidatura alheia.
- Privacidade: respostas são dados do candidato enviados deliberadamente à org (como o snapshot), mas ficam ocultas ao recrutador quando a candidatura está `Withdrawn` (mesma regra de `RevealTo`). A candidatura própria de quem virou membro é 404 em toda rota de recrutador (`IsOwnedBy`).
- Gabarito, pesos e notas internas **nunca** vão ao candidato.

## Modelo
- `Questionnaire` (ITenantEntity): Id, OrganizationId, Title ≤ 120, CreatedBy, CreatedAt, ArchivedAt?. Contêiner estável de versões.
- `QuestionnaireVersion` (ITenantEntity): Id, QuestionnaireId, Number (1..n, contíguo), Status {Draft, Published, Retired}, TimeLimitMinutes? (5–240), PublishedAt?, xmin. Só uma versão `Draft` por questionário. Após `Published`, **conteúdo imutável** (guarda de domínio + ChangeTracker, como `ApplicationEvent`); mudar = nova versão Draft copiada. `Retired` não pode ser atribuída a novas candidaturas, mas continua legível por atribuições existentes.
- `Question` (ITenantEntity): Id, VersionId, Order contíguo, Kind {SingleChoice, MultiChoice, ShortText, LongText}, Prompt ≤ 1000 (texto puro), Required bool, Points? (0–100; só em escolha), até 10 `QuestionOption` (Id, Text ≤ 200, IsCorrect). Limites: ≤ 30 perguntas por versão. `IsCorrect` e `Points` nunca em DTO de candidato.
- `AssessmentAssignment` (ITenantEntity): Id, ApplicationId, VersionId, AssignedByUserId, AssignedAt, DueAt (agora + 1..30 dias, definido no servidor), Status {Pending, Submitted, Expired, Cancelled}, StartedAt?, SubmittedAt?, xmin. Único ativo por (ApplicationId, VersionId). A versão é **congelada** na atribuição.
- `AssessmentAnswer` (ITenantEntity): AssignmentId, QuestionId, SelectedOptionIds?, Text? (≤ 4000, texto puro). Único por (AssignmentId, QuestionId). Imutável após `Submitted`.
- `AssessmentResult` (calculado na submissão, ITenantEntity): AssignmentId, ObjectiveScore?, ObjectiveMax?; nunca recalculado por dado do cliente.

## Fluxo e estados
- Recrutador/Admin atribui (só com candidatura `Active` e etapa atual `Kind = Assessment`, vaga Published/Paused/Closed, versão `Published`). Cancelar: Recruiter/Admin, só `Pending`. Sem reatribuição para a mesma versão enquanto houver ativa.
- Candidato: `GET` da avaliação pendente (perguntas sem gabarito/pontos); `POST start` registra `StartedAt` no servidor (inicia o cronômetro); `PUT` rascunho de respostas opcional; `POST submit` único com `Idempotency-Key`. Servidor valida prazo (`DueAt`) e `TimeLimitMinutes` (tolerância 30 s), opções pertencentes à pergunta, tipos, obrigatórias e tamanhos. Fora do prazo → 409 `assessment_expired`; envio duplicado com mesma chave → replay; sem chave igual → 409.
- Expiração: `Pending` além de `DueAt` vira `Expired` (job de background idempotente + checagem lazy na leitura). Desistência/rejeição da candidatura → atribuição `Cancelled` na mesma transação do movimento.
- Locks: advisory(candidato) → Job FOR SHARE → Application FOR UPDATE → Assignment FOR UPDATE; nunca `AspNetUsers`. Submissão vs cancelamento vs desistência vs mover: serializadas, nenhum 500/40P01.

## Autorização
- Questionários e versões: Recruiter e OrganizationAdmin leem; criar/editar Draft/publicar/aposentar: OrganizationAdmin e Recruiter (publicar e aposentar só Admin). `If-Match` em mutações (428/412).
- Candidato: apenas `/api/candidates/me/assessments...` do próprio `CandidateUserId`; outro usuário → 404.
- Recrutador lê respostas e a nota objetiva em `.../applications/{id}/assessments`; `Withdrawn` → respostas e texto ocultos; candidatura própria → 404.
- Nenhum PlatformAdmin especial.

## Segurança de conteúdo
- Todo texto puro: sem HTML; caracteres de controle/bidi rejeitados (reaproveitar `TextRules`); eco sempre como JSON, nunca em cabeçalho. Opções/IDs validados contra a versão congelada (IDs de outra pergunta/versão/org → 400 genérico ou 404, sem oráculo).
- Auditoria só com ids e códigos (nunca Prompt/Text/respostas). `Cache-Control: no-store` em tudo.
- Rate limits (por metadata, teto por IP encadeado): gestão de questionário 30/min + 90/min IP; leitura 120/min + 360/min IP; start/rascunho/submit do candidato 30/min + 90/min IP; atribuição 60/min + 180/min IP.

## Critérios de aceitação (PostgreSQL real)
- Imutabilidade de versão publicada (API e ChangeTracker); versões contíguas; única Draft.
- IDOR cross-tenant/cross-job/cross-candidate em todas as rotas; candidato nunca vê gabarito/pontos/notas; recrutador nunca vê respostas de `Withdrawn`; candidatura própria → 404.
- Prazo/cronômetro no servidor (relógio fake); submissão única; replay; corridas submit×cancel, submit×expiração, submit×desistência, atribuição dupla concorrente.
- Nenhum efeito automático da nota (mover/rejeitar/ordenar) — teste explícito.
- Validação adversarial de entrada (opções alheias, enum com `+`, texto/bidi, limites).

---

## Decisões vinculantes pós-revisão (docs/security/M6_DESIGN_REVIEW.md; em conflito com o texto acima, ESTA seção vence)

**Aceitos integralmente: B1–B4, I1–I7, O1–O4 e as seções "Lacunas de modelo" e "Conflitos com M4 e M5" da revisão.** Resumo operacional:

1. **Candidato sem tenant (B1):** uma única classe nova `CandidateAssessmentQueries` (4ª entrada da allowlist de `IgnoreQueryFilters`, teste em `LayerDependencyTests`); consultas sempre por `Assignment → Application.CandidateUserId == sub`, projeção em records; `OrganizationId` das escritas vem da candidatura travada, nunca do corpo; rotas do candidato ignoram `X-Organization-Id`; a expiração em background é método dessa mesma classe (UPDATE set-based condicionado ao estado).
2. **Privacidade (B2):** `Active` e `Hired` mostram respostas e nota ao recrutador; `Rejected` e `Withdrawn` ocultam respostas, texto e nota (resta só o fato e o status neutro). Rascunho nunca visível ao recrutador e apagado ao virar `Expired`/`Cancelled`. `AssessmentNoticeVersion` gravada no `start` (aceite do aviso); sem aceite não há resposta.
3. **Estados (B3):** `Pending → InProgress → Submitted`; `Pending|InProgress → Expired|Cancelled`. Antes do `start` o candidato só vê metadados (título, nº de perguntas, limite, `DueAt`, aviso); perguntas só em `InProgress`; depois de `Submitted` vê apenas as próprias respostas. `ExpiresAt = min(DueAt, StartedAt + TimeLimit)` gravado no `start` (idempotente); tolerância de 30 s só no limite de tempo, nunca no `DueAt`. Ordem de respostas: 404 → 428/412 → 409 → 400. Candidatura precisa estar `Active` **e na etapa `Assessment`** para `start`/`PUT`/`submit` (409 caso contrário); mover para fora não cancela, só bloqueia. `Reopen` não ressuscita atribuição `Cancelled` (recrutador reatribui conforme B4).
4. **Pontuação (B4):** o candidato NUNCA recebe nota/pontos/acertos (resposta do `submit` = `{status, submittedAt}`). SingleChoice = Points se correta; MultiChoice tudo-ou-nada; texto não pontua (nunca IA/heurística); calculado uma vez no servidor dentro do `submit`, imutável. Validação na publicação (`version_invalid`): ≥ 1 pergunta, 2–10 opções, SingleChoice com 1 correta, MultiChoice ≥ 1, soma ≤ 1000. Único parcial `(ApplicationId, VersionId) WHERE Status IN (Pending,InProgress,Submitted)`; reatribuir a mesma versão só se a anterior foi `Cancelled`/`Expired` sem `StartedAt`; máx. 5 atribuições por candidatura.
5. **RBAC (I2):** criar/editar Draft, clonar, descartar Draft, atribuir e cancelar = Recruiter e OrganizationAdmin; **publicar e aposentar = só OrganizationAdmin** (Recruiter → 404). Membro que tenha atribuição própria da versão recebe 404 em toda rota que devolva gabarito/pontos dela e em atribuir/cancelar sobre a própria candidatura. Questionários têm escopo de organização.
6. **Locks (I3):** ordem global `advisory(user) → Job → Application → Questionnaire → Version → Assignment`. `Reject`/`Withdraw`/`Hire` chamam `CancelOpenAssignmentsAsync` dentro da transação do movimento (UPDATE condicionado a Pending/InProgress). `Expired` nunca sobrescreve `Submitted`.
7. **Antiancoragem (I5):** nota e respostas só em `GET .../applications/{id}/assessments[/{assignmentId}]`, nunca em List/Get/Kanban/Evaluation/Note; nenhum `sort`/`filter`/`minScore` sobre assessments (400). O `Recruiter` só vê nota e respostas depois de enviar a PRÓPRIA avaliação da etapa `Assessment` daquela candidatura (regra M5); `OrganizationAdmin` vê tudo. Status neutro da atribuição pode aparecer na lista.
8. **Demais:** idempotência do `submit` como no M4 (colunas `SubmitIdempotencyKey/BodyHash`); corpo ≤ 256 KB; respostas de opção em tabela filha com FK composta; imutabilidade (Question/Option/Version publicada/Answer/Result enviados) no DbContext; `Restrict` em todas as FKs; tetos (100 questionários, 20 versões, 200 atribuições abertas por org); rate limits em todas as rotas; auditoria só com ids/códigos, incluindo `assessment.answers.read`; heurística de termos sensíveis aplicada a Prompt/opções na publicação; **sem proctoring e sem IP/user-agent nas respostas**; respostas atreladas a `Application.RetainUntil` e incluídas no export do M2; expurgo no M8; timeline do candidato sem versão/nota (O2: só `AuditEvent`, sem `ApplicationEvent`).
9. **Conflitos M4/M5:** `Assessment` pode ser etapa `Custom`? Não: atribuir exige etapa atual com `Kind = Assessment`.
