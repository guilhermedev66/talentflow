# Regras de domínio

Documento de regras de negócio que o código sozinho não deixa óbvias. Cada milestone acrescenta uma seção.

## M2 — Privacidade e visibilidade de perfis de candidato (regras para o M4)

Estas regras ainda NÃO são aplicadas pelo código (no M2 só o dono acessa o perfil); o M4 deve implementá-las e testá-las.

1. **Perfil é global e pertence ao candidato.** `CandidateProfile` e filhos não são `ITenantEntity` e não pertencem a nenhuma organização. É distinto da conta `ApplicationUser`.
2. **Visibilidade** (`ProfileVisibility`): `Private` (padrão) ou `VisibleToApplied`.
   - `Private`: nenhum recrutador vê o perfil, mesmo havendo candidatura; a candidatura em si mostra apenas os dados enviados no ato (definir no M4 o conjunto mínimo, p.ex. nome e e-mail de contato).
   - `VisibleToApplied`: um recrutador pode ver o perfil somente se existir candidatura **do próprio candidato a uma vaga da organização do recrutador** e o recrutador for membro ativo dessa organização. O vínculo é a candidatura, nunca a organização por si.
3. **Nunca por listagem ou busca.** Não existe endpoint de listagem, busca ou navegação de candidatos. Acesso é sempre a partir de uma candidatura específica, com resposta `404` (não `403`) quando o recrutador não tem direito.
4. **Retirada de candidatura/mudança de visibilidade** passa a valer imediatamente para novos acessos; recrutadores não mantêm cópia do perfil além do que a candidatura registrou.
5. **Currículos para recrutadores:** só após existir verificação antimalware com quarentena (ou CDR). Hoje não há antivírus (ver docs/SECURITY.md); até lá, currículos não são expostos a terceiros. Download sempre por endpoint autenticado e autorizado, com os mesmos cabeçalhos do M2 (`attachment`, nome fixo, `nosniff`, CSP sandbox, `no-store`).
6. **Campos sensíveis não coletados:** data de nascimento, gênero, raça, foto, estado civil, deficiência e religião. Não adicionar sem decisão explícita de produto/jurídico. Texto livre (resumo, descrições) e currículos podem conter dados sensíveis digitados pelo candidato; recrutadores não devem usá-los para triagem automática.
7. **Texto livre é texto puro**; a apresentação deve escapar. Links profissionais nunca são buscados pelo servidor.
8. **Direitos do titular:** exportação (síncrona, exige senha) e pedido de exclusão (pendente, carência de 14 dias, cancelável, idempotente). A execução da exclusão/anonimização, retenção e tratamento de usuários que são OrganizationAdmin ou criadores de organizações (FKs `Restrict`) é responsabilidade do M8. O M4 deve prever o que acontece com candidaturas de um perfil excluído (anonimizar vs. remover) antes do M8.
9. **Retenção:** sem política definida no M2; registros de auditoria guardam apenas ids. Prazos de retenção de perfil, currículos, candidaturas e logs serão decididos no M8.

## M3 — Vagas (Jobs)

1. **Máquina de estados** (única fonte: `JobStateMachine` no Domain): `Draft → Published | Archived`; `Published → Paused | Closed`; `Paused → Published | Closed`; `Closed → Archived`; `Archived` é terminal. Qualquer outra transição é recusada (409). Toda transição grava `JobStatusHistory` (de, para, ator, data, motivo) na mesma transação; o histórico nunca é apagado.
2. **Não existe exclusão de vaga.** O fim de vida é `Archived` (a partir de `Draft` ou `Closed`). O M4 pode assumir que uma vaga referenciada por candidatura continua existindo.
3. **Quem faz o quê:** Recruiter e OrganizationAdmin criam, editam, publicam, pausam, retomam e encerram; **arquivar só OrganizationAdmin** (Recruiter recebe 404). Todas as ações exigem membership ativa em organização ativa.
4. **Publicar (ou retomar de `Paused`) exige:** título, descrição e localização preenchidos, **≥1 requisito**, e `ClosesAt` (se informado) no futuro. Organização ativa.
5. **Edição:** em `Draft`/`Paused` todos os campos; em `Published` só `Description` e `ClosesAt`; em `Closed`/`Archived` nada. Requisitos (criar/editar/remover) só em `Draft` ou `Paused`; máximo 30 por vaga. Toda mutação usa `If-Match`/xmin.
6. **Visibilidade pública:** somente vaga `Published`, **não expirada** (`ClosesAt` nulo ou futuro) e de organização **ativa**. A expiração é avaliada na leitura (sem job em background). `Draft`, `Paused`, `Closed` e `Archived` nunca aparecem em busca nem por id (404 uniforme).
7. **Salário** só é público se `ShowSalary` for verdadeiro; filtros públicos de salário consideram apenas essas vagas e não há ordenação por salário. Moeda por allowlist ISO-4217.
8. **Requisitos e descrição** não podem usar critérios de atributos sensíveis (idade, sexo/gênero, raça/cor/etnia, estado civil, religião, foto/aparência, deficiência, gravidez, orientação sexual, nacionalidade/origem). A checagem é heurística; a revisão humana continua necessária e não há decisão automatizada.
9. **Limites:** 200 vagas não arquivadas por organização; título 120, descrição 10 000, localização 120, requisito 300.
10. **Favoritos:** candidato (role Candidate), máximo 200; só vaga atualmente pública pode ser favoritada (404 caso contrário); favoritar/desfavoritar é idempotente; vaga que deixa de ser pública aparece como indisponível, sem dados.
11. **O que o M4 deve respeitar:** candidaturas só em vaga **aberta** (`Published` e não expirada), verificada dentro da transação da candidatura; nunca depender de exclusão de vaga; manter a vaga resolvida pelo tenant (ou pela consulta pública auditada) e responder 404 para vaga não aberta.

## M4 — Candidaturas

1. **Uma candidatura por vaga e candidato, para sempre** (índice único `(JobId, CandidateUserId)`). Depois de desistir **não** é permitido reaplicar no M4.
2. **Quem pode candidatar-se:** usuário autenticado com role Candidate, com perfil (nome preenchido) e **currículo atual** que não esteja `Infected` (`Pending` é aceito; o recrutador só baixa `Clean`). A vaga precisa estar **aberta** (`Published`, não expirada, organização ativa), verificado dentro da transação com `FOR SHARE`. Quem tem **qualquer membership ativa** na organização da vaga não pode candidatar-se a ela.
3. **Idempotency-Key** (opcional, até 64 caracteres): escopo (usuário, vaga, chave), 24 h, com hash do corpo; mesma chave e corpo → mesma candidatura; corpo diferente → 422. Limite de 30 candidaturas por candidato em 24 h.
4. **Desistência:** só o dono, só candidatura `Active`, com `If-Match`; ordem 404 → 428/412 → estado; repetir em candidatura já desistida devolve 200 sem novo evento. Não existe exclusão de candidatura pelo candidato.
5. **Snapshot:** gerado no servidor, imutável, em três partes: **Core** (sempre visível ao recrutador da organização dona), **Details** e **Contato**. Details só entram se `shareProfileDetails=true` **e** o perfil estava `VisibleToApplied` no ato; contato só com `shareContactInfo=true`. O consentimento e a versão do texto (`m4-consent-v1`) ficam registrados.
6. **Visibilidade (regra aplicada na leitura):** o recrutador vê Details e contato somente enquanto a candidatura está `Active`, houve consentimento e (para Details) o perfil continua `VisibleToApplied`. Candidatura `Withdrawn` ou perfil que passou a `Private` oculta Details e contato; Core e status permanecem. O histórico armazenado não é reescrito e o perfil global não é lido ao vivo para preencher conteúdo.
7. **A única via de um recrutador ver dados de um candidato é a candidatura da própria organização.** Sem busca ou listagem de perfis. Candidato nunca é identificado por id global para o recrutador (usa-se `applicationId`).
8. **Currículo para recrutador:** só `Clean` (ou `Skipped` apenas em Development/Testing), dentro de `RetainUntil`, com SHA-256 reconferido contra o snapshot e o hash escaneado; `Infected`/`Pending`/`Error` nunca. Fora de Development/Testing o app não inicia sem ClamAV configurado.
9. **Retenção:** `RetainUntil` é nulo (retido) enquanto a vaga está aberta e passa a ser fechamento/arquivamento da vaga + `Retention:ApplicationMonths` (padrão 12) só nessa transição. O binário referenciado por uma candidatura nunca é apagado fisicamente; o DELETE do candidato só marca `DeletedAt`. Expurgo e anonimização no M8.
10. **Histórico:** `ApplicationEvent` é imutável (Applied, Withdrawn); o título da vaga e o nome da organização são gravados na candidatura e exibidos no histórico do candidato mesmo que a vaga seja arquivada depois.
11. **Sem ranking, score nem decisão automatizada;** revisão humana obrigatória; carta de apresentação e demais textos são texto puro (o frontend escapa).
12. **O que o M5 deve respeitar:** movimentações de etapa entram como **novos `ApplicationEvent`** (nunca reescrevem os existentes); o recrutador nunca vê Details/contato de candidatura `Withdrawn` ou de perfil `Private`; continuar resolvendo candidatura por `(app.Id == id && app.JobId == job.Id)` dentro do tenant.

## M5 — Pipeline de recrutamento

1. **Estados da candidatura:** `Active`, `Withdrawn`, `Rejected`, `Hired`. `Withdrawn` e `Hired` são terminais; `Rejected` pode ser reaberto. Só `Active` pode ser movido, rejeitado, contratado ou desistido pelo candidato.
2. **Mover:** só `Active`. Para a etapa seguinte não exige motivo; pular etapas exige `ReasonCode=FastTrack`; voltar só **uma** etapa e com `Correction`; mesma etapa é idempotente (200, nada gravado). O `move` genérico nunca leva a uma etapa `Hired`.
3. **Contratar:** ação dedicada `hire`, só `OrganizationAdmin`, só de `Active` na etapa `Offer`; leva à etapa `Hired` e a candidatura vira `Hired` (terminal).
4. **Rejeitar:** de qualquer etapa, com `ReasonCode` obrigatório da lista fechada (`RequirementsNotMet`, `PositionFilled`, `CandidateDeclined`, `OtherJobRelated`), sem motivos ligados a atributos sensíveis. **Reabrir:** só `OrganizationAdmin`, só `Rejected`, motivo `Reconsidered` ou `ErrorCorrection`, volta à etapa em que estava, no máximo **2 vezes** e nunca com a vaga `Archived`.
5. **Vaga:** movimentos só com a vaga `Published`, `Paused` ou `Closed`; vaga `Archived` bloqueia tudo (409). A etapa de destino deve ser da mesma vaga e organização.
6. **Desistência (correção do M4):** só vale para `Active`. Repetir em `Withdrawn` é 200 idempotente; `Rejected` e `Hired` dão 409.
7. **Etapas:** toda vaga nasce com 7 etapas (Application, Resume Screening, Assessment, HR Interview, Technical Interview, Offer, Hired); vagas antigas receberam o mesmo modelo na migration. Invariantes: 3 a 12 etapas; `Application`, `Offer` e `Hired` únicas e não removíveis; a primeira é `Application` e a última `Hired`; `Offer` antes de `Hired`; ordem contígua; nomes únicos por vaga sem diferenciar caixa. Configuração só em `Draft` ou `Paused`. Etapa referenciada por `CurrentStageId` OU por qualquer movimento não pode ser removida (`stage_in_use`); reordenar só com **zero** candidaturas; inserir ou remover etapa vazia preserva a ordem relativa das demais.
8. **Histórico:** cada transição grava um `ApplicationMovement` (interno e rico: motivo, nota, autor, etapas) e um `ApplicationEvent` (seguro, sem nota nem motivo) na mesma transação; ambos imutáveis. O M4 já gravava `Applied` e `Withdrawn`; o M5 acrescenta `StageChanged`, `Rejected`, `Hired` e `Reopened`.
9. **Visibilidade para a organização (`RevealTo`):** `Active` e `Hired` mostram Details e contato (com consentimento e perfil `VisibleToApplied`); `Rejected` e `Withdrawn` ocultam ambos. Vale para lista, detalhe e Kanban.
10. **Visibilidade para o candidato:** status externo `Active`, `Withdrawn`, `Hired` ou `Closed` (rejeição aparece como `Closed`, sem motivo); etapa atual só se visível ao candidato (senão a última visível, ou nenhuma); linha do tempo só com destinos visíveis. Nunca vê motivo, nota, avaliação, autor ou nome de recrutador.
11. **Avaliações:** uma por (candidatura, etapa, avaliador); só o autor edita; sem exclusão; criar/editar só com candidatura `Active` e vaga não `Archived`. **Antiancoragem:** um recrutador só vê avaliações de outros numa etapa depois de enviar a sua para essa etapa; o `OrganizationAdmin` vê tudo; contagens de recomendações seguem a mesma regra. Não existe escore agregado e nada é ordenado ou decidido por avaliação.
12. **Notas:** `Author` só o autor lê (nem o Admin); `Team` visível à organização; `Author`→`Team` permitido, `Team`→`Author` não; permitidas em `Rejected` e `Hired`, bloqueadas em `Withdrawn`. Quem também é candidato da mesma vaga não avalia nem anota (409).
13. **Sem automação:** nenhuma movimentação, reprovação ou ordenação é feita por regra automática; o Kanban ordena só por data da candidatura ou data de entrada na etapa; revisão humana obrigatória.
14. **Retenção (M8):** notas, avaliações e `ApplicationMovement.Note` são dados a anonimizar/expurgar no M8, junto com os snapshots; o M5 não os apaga.

