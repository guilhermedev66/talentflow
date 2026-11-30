# M5 — Recruitment Pipeline: spec de design (rascunho para revisão de segurança)

Escopo: etapas configuráveis por vaga, movimentação de candidaturas com máquina de estados e histórico imutável, reprovação/contratação, avaliações internas e anotações, visão Kanban para recrutadores, visão resumida para o candidato. Notificações/agendamento = M7; questionários = M6; métricas = M8.

## Modelo
- `JobStage` (Id, JobId, OrganizationId [ITenantEntity], Name ≤ 60, Order, Kind {Application, ResumeScreening, Assessment, Interview, Offer, Hired, Custom}, VisibleToCandidate bool). Toda vaga nasce com o template de 7 etapas do domínio (Application, Resume Screening, Assessment, HR Interview, Technical Interview, Offer, Hired). Invariantes: ≥ 2 e ≤ 12 etapas; a primeira é `Application` e a última é `Hired` (ambas não removíveis/renomeáveis quanto ao Kind); Order contíguo; nomes únicos por vaga (case-insensitive).
- Configuração de etapas (adicionar/renomear/reordenar/remover Custom/intermediárias) só com a vaga em `Draft` ou `Paused`, só OrganizationAdmin e Recruiter da org, `If-Match` da vaga, lock `FOR UPDATE` da vaga, e **nenhuma etapa com candidaturas pode ser removida** (409). Reordenar não pode inverter a posição relativa de etapas ocupadas de forma a invalidar movimentos já feitos (documentar regra; validar).
- `Application` (M4) ganha `CurrentStageId` (inicial = etapa Application da vaga, definido NO SERVIDOR) e `Status` ampliado: Active | Withdrawn | Rejected | Hired. Estados terminais: Withdrawn, Rejected (reabrível, ver abaixo), Hired.
- `ApplicationMovement` (imutável; ITenantEntity): ApplicationId, FromStageId?, ToStageId?, FromStatus, ToStatus, ByUserId, At, ReasonCode (enum fechado), Note? (≤ 500, interna). Mesma guarda de imutabilidade do `ApplicationEvent`.
- `Evaluation` (ITenantEntity): ApplicationId, StageId, EvaluatorUserId, Recommendation {StrongNo, No, Yes, StrongYes}, CriteriaScores? (lista de {Criterion ≤ 60, Score 1–5}, ≤ 10), Comment? (≤ 2000, texto puro), CreatedAt/UpdatedAt, xmin. Único por (ApplicationId, StageId, EvaluatorUserId); edição com If-Match. NUNCA visível ao candidato.
- `ApplicationNote` (ITenantEntity): ApplicationId, AuthorUserId, Text ≤ 2000, Visibility {Author, Team}. `Author`: só o autor lê; `Team`: membros da org com acesso à vaga. Nunca visível ao candidato.

## Máquina de estados (Domain; única fonte)
- Active → mover para etapa posterior (qualquer posterior, mas pular etapas exige `ReasonCode`) ou anterior **adjacente** (correção, exige `ReasonCode`); mover para a mesma etapa = 200 idempotente sem novo movimento.
- Active → Rejected (de qualquer etapa; `ReasonCode` obrigatório de lista fechada e profissional: p.ex. `RequirementsNotMet`, `PositionFilled`, `CandidateDeclined`, `OtherJobRelated`; sem motivos ligados a atributos sensíveis; `Note` opcional interna). Rejected → Active (reabrir): somente OrganizationAdmin, `ReasonCode` obrigatório, volta à etapa em que estava.
- Active na etapa Offer → Hired (e para a etapa `Hired`): somente OrganizationAdmin e só a partir de Offer; Hired é terminal (sem reabrir no M5).
- Withdrawn é terminal e imutável pelo recrutador (409 ao tentar mover/rejeitar/avaliar).
- Movimentos só com a vaga em Published, Paused ou Closed; vaga Archived => 409. Etapa de destino deve pertencer à MESMA vaga e organização da candidatura (validar `(stage.Id, stage.JobId == application.JobId)`; IDs de outra vaga/org => 404 uniforme).
- Nenhuma movimentação, reprovação ou ordenação automática por score; ordenação do Kanban só por data de candidatura/data de entrada na etapa. Nenhum ranking calculado a partir das avaliações; a UI/API pode mostrar CONTAGENS de recomendações por candidatura, nunca um escore agregado usado para ordenar ou decidir.

## Autorização (lições M1–M4)
- Todas as rotas em `/api/organizations/{orgId}/jobs/{jobId}/...` com policies declarativas existentes (OrganizationMember/OrganizationAdmin; org ativa; routeOrg == tenant; vaga resolvida pelo tenant; filhos por `(child.Id == id && child.ApplicationId == app.Id && app.JobId == job.Id)`); 404 uniforme cross-tenant/cross-job; Recruiter chamando rota de Admin => 404.
- Quem pode: Recruiter e OrganizationAdmin movem, rejeitam, avaliam e anotam; OrganizationAdmin: configura Hired, reabre rejeição. Nenhum PlatformAdmin especial. Autoavaliação: o próprio candidato nunca acessa rotas de recrutador.
- Privacidade (M4) vale em TODAS as respostas: Details/contato só via a função central `RevealTo(visibility)`; Kanban mostra apenas Core (nome, cidade, data), nunca CandidateUserId, e-mail ou telefone sem consentimento.
- Leitura do candidato (via `CandidateApplicationQueries`): nome da etapa atual somente se `VisibleToCandidate`, status e datas; histórico apenas com nomes de etapas visíveis e datas; rejeição aparece como "Encerrada/Não selecionado" sem ReasonCode detalhado, sem Note, sem avaliações, sem nome de quem moveu.

## Concorrência/integridade
- Mover/rejeitar/contratar/reabrir: transação com `SELECT ... FOR UPDATE` da candidatura (ordem de locks: Job FOR SHARE → Application FOR UPDATE; NUNCA travar `AspNetUsers`), `If-Match` obrigatório (428/412), histórico gravado na mesma transação, revalidação da Membership do ator e da org ativa DENTRO da transação.
- Configuração de etapas vs movimentos concorrentes: configuração trava a vaga `FOR UPDATE`; movimentos adquirem a vaga `FOR SHARE`; sem deadlock com M3/M4 (documentar a ordem global: advisory(user) → Job → Application → ResumeFile).
- Avaliação duplicada concorrente do mesmo avaliador/etapa => uma criada, outra 409/atualização conforme If-Match, sem 500.
- FKs: JobStage→Job Cascade? NÃO (histórico): Restrict; Movement→Application/Stage Restrict; Evaluation/Note→Application Restrict; ByUserId/EvaluatorUserId/AuthorUserId→AspNetUsers Restrict; OrganizationId→Organizations Restrict. Índices únicos (JobId, lower(Name)), (JobId, Order), (ApplicationId, StageId, EvaluatorUserId).

## Kanban / listagens
`GET .../pipeline`: etapas com contagem e cartões paginados por etapa (≤ 50 por página; `page*pageSize ≤ 1000`; filtros por allowlist: status, intervalo de datas; contagem limitada); `no-store`; nenhum CandidateUserId. Detalhe da candidatura para o recrutador inclui estágio, histórico (sem expor ByUserId além de membros da mesma org como `displayName` do ator) e suas avaliações/notas conforme visibilidade.

## Auditoria, logs, limites
AuditEvent para configuração de etapas, movimento, rejeição, contratação, reabertura, criação/edição de avaliação e anotação — somente ids e códigos, sem Note/Comment/Text. Rate limits (por metadata/nome, teto por IP encadeado, NUNCA path literal): movimentos 120/min usuário + 360/min IP, avaliação/anotação 60/min + 180/min IP, configuração de etapas 30/min, leituras 120/min + 360/min IP. `no-store` em tudo.

## Critérios de aceitação (PostgreSQL real)
- Matriz completa de transições (válidas/ inválidas) incluindo pulo sem reason, voltar mais de uma etapa, mover Withdrawn/Hired, Hired fora de Offer, Recruiter tentando Hired/reabrir (404), vaga Archived.
- Etapa de outra vaga/org, ids manipulados, applicationId de outra vaga com jobId trocado => 404 uniforme; admin da org A nunca toca a org B.
- Concorrência: dois movimentos simultâneos da mesma candidatura com o mesmo If-Match => um vence, outro 412/409; movimento x configuração de etapas; movimento x vaga arquivada; movimento x candidato desistindo; duas avaliações simultâneas; zero 500/40P01 em N iterações.
- Histórico imutável e completo; candidato nunca vê avaliações, notas, ReasonCode detalhado, nome de recrutadores; Details/contato respeitam M4.
- Template de 7 etapas na criação da vaga; invariantes de etapas (≥2, ≤12, nomes únicos, Order contíguo, etapas ocupadas não removíveis); configuração só em Draft/Paused.
- Nenhum ranking/ordenação por avaliação; sem decisão automatizada; ReasonCode só da lista fechada.
- Rate limits sem bypass (barra final, caixa, `;`, `%2F`), `no-store`, PII/conteúdo de nota/avaliação ausentes de logs/auditoria/erros.
- Allowlist de IgnoreQueryFilters inalterada (ou só classes explicitamente justificadas); testes de arquitetura passando; migration nova sobre o schema do M4, com backfill de CurrentStageId das candidaturas existentes.

## Papéis
Revisão de desenho independente ANTES de implementar; Claude Backend Fallback implementa; Antigravity escreve testes adversariais, revisa o código e reverifica o diff final; Codex só se o limite permitir.
