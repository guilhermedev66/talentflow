# M4 — Revisão independente de desenho de segurança

**Escopo:** revisão somente leitura de `docs/M4_SPEC.md`, confrontada com `docs/DOMAIN_RULES.md`, `docs/SECURITY.md`, `docs/API_CONTRACTS.md`, `docs/MEMORY.md`, `PublicJobQueries`, `ApplicationDbContext`, a allowlist de `IgnoreQueryFilters` em `LayerDependencyTests` e as lições dos reviews M1–M3. Nenhum `dotnet` foi executado. A implementação M4 não foi auditada; os itens abaixo são lacunas ou conflitos de desenho, não afirmações sobre código futuro.

## Resumo

- **BLOCKER:** 3 — perfil `Private` contradiz o snapshot completo; retenção/exclusão dos snapshots e binários não foi definida apesar de o M2 exigir decisão antes do M8; candidatura exige currículo mas a política está expressamente em aberto.
- **IMPORTANT:** 12 — isolamento candidate/org, escopo de snapshot e identificadores, idempotência, corridas e locks, autocandidatura, antivírus e download, leitura global/allowlist, rate limit, paginação/DoS e PII/auditoria.
- **OPTIONAL:** 3 — histórico de eventos e acesso ao ator, snapshot histórico da vaga, salvaguardas operacionais contra discriminação.
- **RISCO:** 2 — superfície de SSRF/DoS do adaptador ClamAV enquanto endpoint/rede não forem definidos; consistência entre objeto escaneado e bytes servidos sem storage imutável especificado.

Os findings `BLOCKER` precisam de decisão de produto/privacidade antes de fechar o desenho. Os demais incluem controles e testes que devem ser incorporados à especificação antes ou durante a implementação.

---

## BLOCKER

### B1 — O snapshot integral contradiz a regra de perfil `Private`

**Trechos e conflito:**
- `docs/DOMAIN_RULES.md`, M2, regra 2: “`Private`: nenhum recrutador vê o perfil, mesmo havendo candidatura; a candidatura em si mostra apenas os dados enviados no ato (definir no M4 o conjunto mínimo...)”.
- `docs/M4_SPEC.md`, Modelo: `ProfileSnapshot` copia nome, headline, resumo, cidade/UF/país, formação, experiências, certificações, competências, idiomas e links.
- `docs/M4_SPEC.md`, regras 4 e 7: o detalhe do recrutador inclui o snapshot e a candidatura é a única via para ver dados do candidato.

**Impacto:** a regra atual permite implementar uma candidatura com `Visibility=Private` cuja resposta ao recrutador contém quase todo o perfil. Isso torna o valor `Private` ineficaz exatamente no caso que a regra M2 diz que deve permanecer privado. Além disso, a regra 4 de `DOMAIN_RULES.md` diz que mudança de visibilidade vale imediatamente para novos acessos, mas snapshot imutável e detalhe de recrutador não definem quais dados devem ser ocultados após a mudança.

**Correção sugerida:** decidir e documentar duas representações distintas: (a) dados mínimos da candidatura que o candidato envia deliberadamente, sempre necessários à aplicação; (b) campos do perfil que só entram no snapshot detalhado quando `VisibleToApplied`. Registrar a visibilidade/consentimento vigente no instante da candidatura. Definir o que uma mudança posterior para `Private` ou uma desistência oculta do detalhe futuro, sem reescrever silenciosamente o histórico imutável. O endpoint pode preservar status e dados mínimos necessários sem expor o snapshot completo. A resposta não deve buscar o perfil global “ao vivo” como fallback.

**Teste de regressão:** criar dois perfis equivalentes, um `Private` e outro `VisibleToApplied`, candidatar ambos a vagas da mesma organização e comparar respostas de Recruiter. O primeiro deve revelar somente o conjunto mínimo documentado; o segundo somente os campos consentidos. Depois alternar a visibilidade e desistir; novas leituras devem aplicar a regra documentada, sem expor os campos protegidos.

### B2 — Snapshot imutável e retenção de currículo não têm prazo nem fluxo de exclusão compatível com M2

**Trechos e conflito:**
- `docs/DOMAIN_RULES.md`, M2, regra 8: “O M4 deve prever o que acontece com candidaturas de um perfil excluído (anonimizar vs. remover) antes do M8.”
- `docs/M4_SPEC.md`, Modelo: o currículo “NÃO pode ser apagado fisicamente enquanto existir candidatura Active/Withdrawn dentro do prazo de retenção”; o binário “permanece até o expurgo (M8)”.
- `docs/M4_SPEC.md`, Modelo: `ProfileSnapshot` é “imutável”; `Application→AspNetUsers Restrict` mantém o vínculo à conta.
- `docs/SECURITY.md`, M2: `DELETE /resumes/{id}` hoje marca `DeletedAt` e remove o binário depois do commit; o prazo de retenção geral foi postergado ao M8.

**Impacto:** “prazo de retenção” não tem duração nem evento inicial definidos, e o M4 deixa para M8 a operação que deve apagar/anonimizar cópias criadas já no M4. A exclusão de um currículo pelo candidato em M2 removeria fisicamente bytes ainda referenciados por uma candidatura, contrariando M4. Manter snapshots e currículos indefinidamente até M8 também não permite explicar ao titular quando dados copiados deixam de ser tratados. O FK `Restrict` torna a exclusão da conta dependente do tratamento de candidaturas.

**Correção sugerida:** antes de implementar, definir base e prazo de retenção por estado (Active, Withdrawn e vaga arquivada), quando começa o prazo, destino em pedido de exclusão e como executar anonimização/expurgo em snapshots, eventos, hashes e arquivos. Definir efeito da exclusão M2 do currículo depois de uma candidatura: ocultar do perfil do candidato e reter o objeto privado para a candidatura até a expiração, ou remover também o anexo da candidatura. Especificar como o FK da conta deixa de identificar o titular quando o pedido for executado. Não chamar um snapshot de “imutável” sem prever uma operação de anonimização/expurgo controlada e auditável.

**Teste de regressão:** após candidatura, solicitar exclusão do perfil/conta e apagar o currículo pela API M2. Verificar, conforme a política escolhida, que a listagem do perfil não retorna o currículo, que o acesso de recrutador segue o período e as permissões definidas, e que ao fim do prazo os bytes e cópias pessoais são removidos/anonimizados sem deixar referências identificáveis. Incluir candidatura Withdrawn e vaga Archived.

### B3 — Elegibilidade da candidatura não decide se currículo é obrigatório

**Trecho:** `docs/M4_SPEC.md`, regra 1: “perfil existente com nome e ≥ 1 currículo atual (**ou política explícita: currículo opcional — decidir e documentar**)”.

**Impacto:** são dois contratos diferentes para candidatos sem currículo, afetam a adoção, o caminho de malware scan e a própria presença de `ResumeSnapshot`. Com `ScanStatus=Pending` ou `Skipped`, também não está claro se a candidatura pode ser criada sem anexo ou se a disponibilidade do scanner impede a candidatura. Uma implementação não pode produzir comportamento coerente sem uma decisão.

**Correção sugerida:** escolher currículo obrigatório ou opcional e dizer se “currículo atual” significa apenas `IsCurrent && !DeletedAt`, ou também exige `ScanStatus=Clean`. Se opcional, documentar `ResumeSnapshot=null`. Se obrigatório, definir resposta para ausência, `Pending`, `Infected` e `Skipped`, sem tratar `Skipped` como seguro.

**Teste de regressão:** exercitar candidatura com nenhum currículo, um currículo `Pending`, `Clean`, `Infected` e `Skipped`; validar o resultado exato escolhido e provar que `Pending`/`Infected`/`Skipped` nunca produzem download de recrutador.

---

## IMPORTANT

### I1 — As fronteiras BOLA/IDOR precisam de filtros explícitos por dono e por toda a hierarquia da vaga

**Trechos:**
- `docs/M4_SPEC.md`, regra 3: detalhe do candidato por id dá `404` para id alheio.
- `docs/M4_SPEC.md`, regra 4: leitor recrutador exige policy `OrganizationMember`, org ativa, `routeOrg == tenant`, vaga do tenant e filho `(app.Id == id && app.JobId == job.Id)`.
- `docs/M4_SPEC.md`, Modelo: `Application` contém simultaneamente `JobId`, `OrganizationId` e `CandidateUserId`, todos relevantes ao limite de acesso.

**Lacuna e impacto:** a spec cita a condição de filho, mas não fixa a condição de ownership que cada consulta deve aplicar, nem o formato dos endpoints de detalhe e lista. Uma consulta de candidato por `Application.Id` sem `CandidateUserId == sub`, ou de recrutador somente por `Application.Id` sem o vínculo `JobId` e `OrganizationId`, vira BOLA. Usar `organizationId`/`candidateUserId` do body, query string ou claim de cliente permitiria atravessar tenants. `ApplicationEvent` não declara `OrganizationId`, portanto ler evento sem primeiro resolver a aplicação autorizada pode vazar histórico.

**Correção sugerida:** fixar as predicates obrigatórias por operação. Candidato: `CandidateUserId` extraído do token em toda leitura, inclusive eventuais buscas por id; desconhecido e alheio sempre 404. Recrutador: resolver organização com a policy declarativa, resolver a vaga dentro dela e filtrar a aplicação por `(ApplicationId, JobId, OrganizationId)`; nunca usar id de rota como autorização isolada. Eventos devem ser consultados exclusivamente por aplicação já autorizada. Requests não aceitam ids do titular, da organização, status ou snapshot como fonte de autoridade.

**Teste de regressão:** criar candidatos A/B, organizações X/Y e aplicações cruzadas. Tentar detalhe, lista, desistência, eventos e currículo com ids válidos de outro candidato, outra vaga da mesma organização e outra organização; todos os recursos alheios devem dar 404 sem payload. Adulterar `candidateUserId`, `organizationId`, `jobId` e `status` no body e provar que não alteram o dono ou tenant gravado.

### I2 — Contrato de resposta não fecha a minimização de PII e a identidade global

**Trechos:**
- `docs/M4_SPEC.md`, Modelo: snapshot inclui campos extensos de perfil e currículo; telefone “SEM telefone por padrão (opt-in `ShareContactInfo` no POST)”.
- `docs/M4_SPEC.md`, regra 4: “Candidato nunca é identificado por id global de usuário na resposta de recrutador ... e-mail só se `ShareContactInfo`”.
- `docs/M4_SPEC.md`, regra 5: download exige auditoria de quem baixou.

**Lacuna e impacto:** o requisito negativo sobre `CandidateUserId` é útil, mas não há DTO fechado nem lista exata do que vai em lista versus detalhe. A regra de contato trata telefone e e-mail em trechos distintos; `ShareContactInfo` não aparece no modelo `Application` como consentimento registrado. `ApplicationEvent.ByUserId` pode expor o id global se for serializado junto ao histórico. O snapshot também não deve herdar automaticamente e-mail de login ou dados do perfil não cobertos pelo consentimento. Mesmo hashes de currículo podem ser dados correlacionáveis.

**Correção sugerida:** especificar DTOs allowlist separados para candidato e recrutador, incluindo campos de lista, detalhe, eventos e erro. Guardar no snapshot apenas contatos explicitamente consentidos naquele POST e registrar a decisão/instante de consentimento sem registrar os valores em auditoria. Omitir `CandidateUserId`, `CandidateProfileId`, `ByUserId`, e-mail de login, storage key e hash dos DTOs de recrutador; decidir se `applicationId` é a única referência externa. Em download, auditar ator, organização e aplicação sem corpo, nome original, contato nem bytes.

**Teste de regressão:** verificar propriedades JSON de lista/detalhe/evento/download metadata para ausência de ids globais, e-mail/telefone sem opt-in, storage key e nomes originais. Com opt-in, confirmar somente os campos de contato escolhidos. Garantir que valores pessoais não aparecem em AuditEvent, logs ou erros.

### I3 — Escopo e semântica do `Idempotency-Key` não protegem contra replay ou colisão lógica

**Trechos:**
- `docs/M4_SPEC.md`, Política de duplicidade: header opcional, “por usuário”; repetir a chave “devolve a mesma candidatura”; corrida entre dois POSTs resulta em uma criada e outra `200/409`.
- `docs/M4_SPEC.md`, Concorrência/integridade: índice único parcial de `IdempotencyKey` por usuário e índice único `(JobId, CandidateUserId)`.

**Lacuna e impacto:** “por usuário” não define se uma chave é única por endpoint, vaga ou global à conta. Não há regra para a mesma chave com outro `JobId`, `CoverLetter` ou `ShareContactInfo`, nem para reuso da chave por outro candidato. Um lookup que filtra apenas pela chave pode devolver uma candidatura alheia (IDOR); um índice global pode colidir entre usuários; um índice `(CandidateUserId, IdempotencyKey)` pode impedir legitimamente a mesma chave em operações independentes sem documentar isso. Também falta normalização, duração da chave e precedência de replay em relação a vaga que fechou depois do POST original.

**Correção sugerida:** definir escopo `(CandidateUserId, operação)` e, explicitamente, se `JobId` integra o escopo. Armazenar fingerprint canônico dos campos significativos e responder 409 quando a mesma chave do mesmo dono chega com fingerprint diferente. Replays exatos retornam somente o recurso do mesmo `CandidateUserId` e o status/body persistido, sem criar evento, contabilizar nova candidatura ou revalidar a disponibilidade atual da vaga de forma que perca a resposta após timeout. Índice parcial de banco e transação devem reforçar o contrato; unicidade `(JobId, CandidateUserId)` continua sendo a defesa contra duas chaves diferentes. Capturar somente violação de unicidade conhecida (SQLSTATE/constraint) como 409; não converter todo `DbUpdateException` em sucesso, lição do review M3 O3.

**Teste de regressão:** replay da mesma chave, em outro POST pelo mesmo candidato, retorna o mesmo id sem segundo evento; mesma chave com outra vaga/body retorna 409; chave igual de dois candidatos diferentes não cruza dados; duas chaves diferentes para a mesma vaga/candidato criam no máximo uma aplicação; replay após fechamento da vaga recupera somente a aplicação própria. Forçar uma falha de banco que não seja unique violation e confirmar que não vira 200/409 enganoso.

### I4 — `FOR SHARE` precisa ser uma consulta transacional real e compatível com o lock `FOR UPDATE` do M3

**Trechos:**
- `docs/M4_SPEC.md`, regra 1: estado da vaga é “verificado DENTRO da transação com lock compartilhado da vaga (`FOR SHARE`) via `PublicJobQueries`”.
- `PublicJobQueries` atual faz `IgnoreQueryFilters().AsNoTracking()` e aplica `Published`, expiração e org ativa em `PublicJobs`; `IsPublicAsync` e `GetAsync` são leituras normais, sem lock/transação.
- `docs/API_CONTRACTS.md`, M3, concorrência: mutações de vaga adquirem `SELECT … FOR UPDATE`, revalidam estado/membership e atualizam histórico na mesma transação.

**Lacuna e impacto:** a consulta pública existente não oferece `FOR SHARE` nem recebe transação. Se a implementação simplesmente chamar `IsPublicAsync`, haverá TOCTOU: a vaga pode fechar/ser arquivada entre leitura e insert. Um lock no Job é necessário para serializar com M3, mas a organização pode também ser desativada enquanto a aplicação verifica `Organization.IsActive`. Lock order não está definido entre organização, vaga, limite diário do candidato, perfil/currículo e aplicação. Locks em ordens incompatíveis podem deadlock; tratar deadlock como erro genérico ou retry sem idempotência duplica eventos.

**Correção sugerida:** declarar um método de leitura transacional e server-only que obtenha os locks PostgreSQL explicitamente, faça revalidação no banco já sob lock e use um `now` único. Definir a ordem de locks de aplicação e sincronizá-la com mutações M3/M1: em particular, serializar contra `Job FOR UPDATE` e contra remoção de membership/desativação da org, sem inverter a ordem entre operações. Application insertion, Snapshot, Event e AuditEvent devem commit/reverter juntos. Tratar deadlock/serialization failures de forma limitada e idempotente; nunca retornar 500 com estado parcial.

**Teste de regressão:** com barreira determinística, bloquear uma aplicação em `FOR SHARE` e iniciar close/archive concorrente; apenas a ordenação serializada deve ocorrer: candidatura criada antes de fechamento ou tentativa posterior 404, nunca uma candidatura aceita contra estado já fechado. Inverter ordem em várias sessões e validar ausência de deadlock/efeito parcial. Repetir também org inativa e remoção de membership.

### I5 — Corrida desistência × repetição de candidatura e precedência do `If-Match` não estão definidas

**Trechos:**
- `docs/M4_SPEC.md`, regra 2: desistência só do dono, estado `Active`, com `If-Match`; repetição já `Withdrawn` retorna 200 sem novo evento.
- `docs/M4_SPEC.md`, Política: uma candidatura por `(JobId, CandidateUserId)` “para sempre”; reaplicar após desistir é proibido; teste pedido para corrida desistir × candidatar de novo.

**Lacuna e impacto:** o índice único impede uma segunda linha, mas não define qual resposta tem precedência quando POST repete enquanto DELETE/PATCH de desistência está commitando, nem se o POST com a chave original é retry idempotente ou nova aplicação proibida. Também não diz se repetição da desistência com ETag antigo ainda é 200 idempotente ou 412 stale; duas requisições podem inserir dois `ApplicationEvent(Withdrawn)` se a decisão não for serializada. Isso cria histórico inconsistente e respostas de estado divergentes.

**Correção sugerida:** especificar uma transação que trava a linha de candidatura para desistir, compara `If-Match`, transiciona somente `Active→Withdrawn` e insere um único evento. Definir a ordem de checagem para repetição já desistida e ETag antigo. Um novo POST sem chave correspondente à criação original sempre retorna o conflito documentado depois de desistida e nunca ressuscita/insere outra candidatura; replay da chave original segue I3. A corrida deve linearizar para uma resposta coerente e um evento no máximo.

**Teste de regressão:** disputar desistência com POST sem chave e com replay da chave original; contar linhas de aplicação e eventos. Confirmar uma candidatura para sempre, no máximo um evento `Withdrawn`, dono recebe as respostas especificadas, candidato alheio recebe 404, ETag ausente 428 e stale 412 conforme a política escolhida.

### I6 — Autocandidatura depende de papel organizacional e deve ser checada sob o mesmo lock

**Trecho:** `docs/M4_SPEC.md`, regra 1: “O próprio recrutador/OrganizationAdmin da org dona NÃO pode candidatar-se à vaga da própria org (409/404 documentado).”

**Lacuna e impacto:** em M1, `Recruiter` e `OrganizationAdmin` são papéis por `Membership`; a role global efetiva pode continuar `Candidate`. Checar somente a claim global `Candidate` permite autocandidatura. Checar membership fora da transação deixa uma janela em que remoção/downgrade do membro se cruza com criação da aplicação. A spec também deixa 409 versus 404 sem decisão, revelando ou não a existência da relação de staff.

**Correção sugerida:** definir o comportamento e consultar Membership ativa `(CandidateUserId, OrganizationId, Role in Recruiter/Admin)` no banco sob uma estratégia de lock compatível com remoção de membership. Nunca confiar em role, `organizationId` ou `CandidateUserId` enviados no body. Escolher resposta uniforme sem enumerar membership e aplicar igualmente a todas as vagas da mesma organização.

**Teste de regressão:** candidato com membership Recruiter/Admin tenta vaga da própria organização e recebe a resposta escolhida, sem criar Application/Event/Audit de aplicação; mesma pessoa pode candidatar-se a outra organização. Disputar a candidatura com remoção do membership e verificar que a ordem serializada produz um único resultado autorizado.

### I7 — Antivírus é gate de exposição, mas o contrato de estados e quarentena não cobre todo o ciclo

**Trechos:**
- `docs/SECURITY.md`, M2: “No antivirus or content disarm”; é pré-requisito antes de M4 permitir download de currículos por recrutadores.
- `docs/M4_SPEC.md`, Antivírus: ClamAV `INSTREAM`, upload `Pending`, scan em background, `Infected` isolado/removido; Production obrigatório/fail-closed; Development/Testing podem marcar `Skipped` explicitamente.
- `docs/M4_SPEC.md`, regra 5: download libera somente `Clean`.

**Lacuna e impacto:** há uma boa regra de fail-closed, mas não há estados de erro/retry, leasing para worker, transição atômica nem comportamento de aplicação que referencia arquivo `Pending`, `Infected` ou `Skipped`. Se uma falha de socket, timeout ou resposta inesperada for interpretada como clean, bytes hostis chegam ao recrutador. `Skipped` configurado fora de produção não pode ser confundido com scan limpo nem habilitar acesso de recrutador em ambientes compartilhados.

**Correção sugerida:** formalizar transições `Pending→Clean|Infected`, política de erro (permanece Pending e não é baixável), retry limitado/backoff, quarentena isolada sem servir arquivo e autorização de leitura do status. Startup Production falha se scanner/configuração faltar. `Skipped` só em configuração explícita de ambiente não produtivo e sempre inelegível para download de recrutador. Limitar bytes e duração do stream conforme o limite real do upload M2 e configuração `StreamMaxLength` do ClamAV.

**Teste de regressão:** stub/controlador de protocolo retorna `OK`, `FOUND`, timeout, disconnect, erro e resposta malformada. Só `OK` marca exatamente o hash examinado como `Clean`; todos os demais ficam indisponíveis. Testar arquivo Pending/Infected/Skipped e confirmar resposta 409/404 sem nenhum byte, e startup Production sem scanner deve falhar.

### I8 — Endpoint de currículo de recrutador precisa vincular aplicação, vaga, tenant, consentimento e retenção

**Trechos:**
- `docs/M4_SPEC.md`, regra 5: download via `/organizations/{orgId}/jobs/{jobId}/applications/{id}/resume`, `attachment`, `nosniff`, CSP sandbox, `no-store`, rate limit e AuditEvent.
- `docs/M4_SPEC.md`, Modelo: snapshot fixa `ResumeFileId + Sha256 + ContentType + SizeBytes`.
- `docs/DOMAIN_RULES.md`, M2 regra 5: até existir verificação antimalware com quarentena/CDR, nenhum currículo pode ser exposto a terceiros.

**Lacuna e impacto:** o endpoint aninhado é um bom começo, mas a autorização precisa provar que a aplicação pertence ao `jobId` e `orgId`, que o Recruiter tem membership ativa na org, que a org está ativa, e que o arquivo é exatamente o referenciado pelo snapshot. Uma rota independente por `ResumeFileId` ou consulta sem junção pai reintroduz IDOR. O `ResumeFileId` do candidato pode ficar `DeletedAt` e o binário M2 removido após candidatura; o M4 diz para reter, mas não define acesso a esse recurso após exclusão nem reconciliação de armazenamento.

**Correção sugerida:** resolver o pai por `(Application.Id, Application.JobId, Application.OrganizationId)`, depois obter o arquivo por `Application.ResumeSnapshot.ResumeFileId`; validar hash/tamanho/tipo contra o snapshot e `ScanStatus=Clean` imediatamente antes de abrir o mesmo objeto. Acesso deve falhar uniformemente em id cruzado, snapshot sem currículo, arquivo infectado/pending/deletado/ausente ou org inativa. Fixar headers de download em todas as respostas, nome server-generated e auditoria sem PII/bytes. Vincular esse endpoint ao prazo de retenção decidido em B2.

**Teste de regressão:** variar application id, job id, org id, membership, file id e status do scan; chamadas cross-user/cross-org e arquivo substituído devem retornar 404/409 sem bytes. Confirmar headers `attachment`, `nosniff`, CSP sandbox e `no-store`, e somente um evento de auditoria com ator/org/application ao sucesso.

### I9 — Leitura global de candidaturas exige uma nova exceção auditada aos query filters

**Trechos e estado atual:**
- `ApplicationDbContext` aplica a todo `ITenantEntity` o filtro fail-closed `TenantOrganizationId != null && OrganizationId == TenantOrganizationId` e rejeita gravações/alterações quando o tenant não corresponde.
- `PublicJobQueries` é o caminho existente de leitura pública que usa `IgnoreQueryFilters()` para `Job` e `JobRequirement`; `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs` permite bypass somente em `MembershipQueries.cs` e `PublicJobQueries.cs`.
- `docs/M4_SPEC.md`, regra 3 pede leitura do candidato através de organizações múltiplas; seção de aceitação prevê `CandidateApplicationQueries` na allowlist.

**Lacuna e impacto:** com tenant nulo, uma query normal de `Application` do candidato não retorna candidaturas de nenhum tenant. Resolver isso com bypass amplo no controller ou adicionando `IgnoreQueryFilters` diretamente ao `PublicJobQueries` quebraria a separação auditada; estender a allowlist sem garantir `CandidateUserId == sub` abre leitura global. No caminho inverso, a escrita de `Application` precisa receber o `OrganizationId` da vaga, mas `ValidateTenantWrites` rejeita nova entidade tenant-scoped quando o tenant atual é nulo ou diferente. A spec não explica a transição server-side do tenant para essa gravação.

**Correção sugerida:** implementar um único `CandidateApplicationQueries` auditado que aplica owner predicate obrigatório antes de projetar qualquer resultado e adicionar só essa classe à allowlist arquitetural. Candidato/ID nunca deve vir do cliente. Definir o serviço transacional de escrita: depois de carregar/lockar vaga elegível, o servidor estabelece o tenant derivado da vaga apenas no escopo do request/DbContext e valida `OrganizationId == Job.OrganizationId`; não relaxar `ValidateTenantWrites` globalmente. Adicionar FK composto ou outra invariável de banco para impedir que `Application.OrganizationId` diverja do Job relacionado.

**Teste de regressão:** o teste de arquitetura falha para `IgnoreQueryFilters` em qualquer classe nova fora da allowlist. Com tenant nulo, candidato A lista apenas suas próprias candidaturas em várias orgs; B não vê nenhuma delas por id. Tentar gravar `OrganizationId` incorreto falha mesmo por caminho interno, e query de Recruiter continua sujeita ao tenant normal.

### I10 — Rate limit combina cotas por endpoint e por titular sem definir os tetos encadeados

**Trecho:** `docs/M4_SPEC.md`, Rate limiting: “Apply 30/h usuário; withdraw 30/h; leitura candidato 120/min; leitura recrutador 120/min; download ... 60/h por usuário”; antes, “limite ... 30/dia com 429” e “teto por IP encadeado”.

**Lacuna e impacto:** não há teto por IP numérico, políticas nomeadas/metadados, definição de que chamadas contam para o limite diário, nem relação entre 30/h e 30/dia. Um rate limit baseado em path literal pode ser contornado por casing, barra final ou encoding, lição M2/M3 registrada em `MEMORY.md`. Se os endpoints candidate usados para rate limiting tiverem tenant alternativo ou requests anônimos, particionar por valor controlado pelo cliente permite quota bypass ou DoS contra outro usuário. Combinar limites encadeados pode consumir ambos os buckets mesmo quando o limite pessoal rejeita, como o review M3 O6 observou.

**Correção sugerida:** listar nome de policy para cada endpoint (apply, withdraw, candidate list/detail, recruiter list/detail e resume download), partition key autenticada por `sub` com fallback IP apenas onde adequado e teto per-IP definido. Selecionar por metadata de endpoint, nunca path; manter limites por IP adicionais para proteger contas distribuídas e requests sem autenticação. Definir se replays, duplicados, validações e falhas contam para 30/dia. Evitar double charge do bucket global em pedido recusado pelo bucket pessoal, ou documentar deliberadamente a semântica.

**Teste de regressão:** exceder individualmente limites por usuário e IP; variar barra final, casing, percent-encoding e alias de rota sem obter bypass. Ao esgotar a cota de um usuário, comprovar o comportamento do bucket IP para outro usuário e respostas 429 `application/problem+json` com `Retry-After`, sem corpo/PII.

### I11 — Paginação de recrutador e custo das contagens/filtros não têm limites explícitos

**Trechos:**
- `docs/M4_SPEC.md`, regra 3: lista do candidato “paginada ≤ 50”.
- `docs/M4_SPEC.md`, regra 4: a lista do recrutador é paginada, com filtros status/data, mas sem tamanho máximo, limite de offset, intervalo de datas ou sort allowlist.
- `docs/API_CONTRACTS.md`, M3 público limita `pageSize ≤50` e `page × pageSize ≤1000`; o M3 code review já registrou custo de `COUNT(*)` e buscas sem índice (O2/O3).

**Impacto:** page size/offset ou intervalo de data arbitrário pode causar consultas grandes em candidaturas e snapshots, contagem repetida de milhões de registros, saturar PostgreSQL e expor PII de grandes lotes numa única resposta. Ordenação por JSON/snapshot pode degradar ainda mais a consulta e criar ranking implícito.

**Correção sugerida:** aplicar em ambas as listas `pageSize ≤50` e teto de página/offset (por exemplo `page × pageSize ≤1000`, igual M3) ou cursor/keyset; limitar filtros de data, validar enum de status e ordenar só por colunas indexadas/allowlist estável com desempate por id. Definir custo máximo para total count (ou retornar `hasMore`) e criar índices compatíveis `(CandidateUserId, AppliedAt, Id)` e `(OrganizationId, JobId, AppliedAt, Id)` incluindo estado conforme query real.

**Teste de regressão:** rejeitar valores negativos/extremos e range de data maior que o teto; confirmar tamanho de página e ausência de duplicados/missing rows ao paginar com timestamps iguais. Carga adversarial focada deve demonstrar plano/index e latência bounded para contagem e filtros, sem retornar snapshot integral na lista.

### I12 — Logs e auditoria podem copiar conteúdo pessoal de candidatura ou identificar o candidato

**Trechos:**
- `docs/M4_SPEC.md`, modelo: snapshot, `CoverLetter`, `WithdrawReason`, `ResumeSnapshot` e `ApplicationEvent.ByUserId`.
- `docs/M4_SPEC.md`, regras 4–5: detalhe inclui snapshot; download exige audit event.
- `docs/SECURITY.md`, M1/M2: auditoria deve conter IDs/ação/IP, sem e-mail, conteúdo, nomes originais, senha ou tokens; IP é dado pessoal e retenção ainda depende de M8.

**Lacuna e impacto:** M4 não define conteúdo de `AuditEvent` para aplicação, desistência, leitura de snapshot ou download. O risco é registrar `CoverLetter`, snapshot JSON, contato, nome original/hash do currículo ou texto de motivo nos campos de log/evento, que passam a ser uma segunda cópia com retenção/acesso diferente. `ByUserId` é identificador global pseudônimo, ainda dado pessoal; e-mail/IP também são PII.

**Correção sugerida:** definir allowlist de campos de auditoria (ator, ação, application id, organization id, IP se necessário) e política de acesso/retenção; nunca registrar request/response bodies, Snapshot, cover letter, contatos, filename, bytes, refresh/access token ou texto livre. Separar logs operacionais de eventos de domínio; configurar sanitização de exceções e não incluir entidade inteira em structured logging.

**Teste de regressão:** enviar marcador único em cover letter, motivo, nome de arquivo e contato; verificar logs capturados, `AuditEvent` e Problem Details para ausência dos marcadores, nomes e bytes. Verificar que evento de download só identifica o ator e a candidatura segundo a retenção aprovada.

---

## OPTIONAL

### O1 — `ApplicationEvent` precisa de uma regra de leitura e imutabilidade própria

**Trecho:** Modelo define evento “histórico imutável” com `ApplicationId`, tipo, data e `ByUserId`, mas não diz quem pode ler nem como a imutabilidade é garantida.

**Impacto:** uma rota futura de histórico consultada só por `ApplicationId` pode furar tenant/ownership; updates/deletes em cascata podem apagar trilha. Se `ByUserId` for serializado, também revela identidade global ao recrutador.

**Correção sugerida:** eventos append-only, sem endpoint independente que contorne a autorização do pai; carregar somente após resolver Application para o mesmo dono ou `(org, job)`. Definir retenção e se o ator aparece por papel/label, não GUID global. Manter `Restrict`/FK explícitos e inserir evento na mesma transação da mudança.

**Teste de regressão:** consultar evento por aplicação alheia retorna 404; tentativa de alterar/remover evento é negada; retirada idempotente gera exatamente um evento e DTO de recrutador não contém `ByUserId`.

### O2 — Histórico do candidato pode mostrar título atual, não o título da candidatura

**Trecho:** `docs/M4_SPEC.md`, regra 3: a candidatura deve mostrar título/organização mesmo depois de arquivamento; o modelo guarda `JobId`/`OrganizationId`, mas não `JobTitleSnapshot` nem `OrganizationNameSnapshot`.

**Impacto:** M3 permite editar campos em `Paused`; uma vaga pode ter candidaturas e depois ter seu título editado antes de voltar a Published/ser encerrada. A tela histórica pode atribuir à candidatura outro título que não existia quando o candidato aplicou. Organização hoje parece estável, mas também não há snapshot explicitamente garantido.

**Correção sugerida:** decidir se a história é “metadados atuais” ou “como exibidos ao aplicar”. Para a segunda semântica, armazenar título e nome público da organização no instante da aplicação; são dados de contexto separados do snapshot do candidato. Definir se edição de título após primeira candidatura fica bloqueada.

**Teste de regressão:** criar aplicação, mudar título em estado permitido, arquivar vaga e confirmar que a leitura do candidato mostra exatamente a semântica escolhida.

### O3 — Proibição de ranking não define revisão humana de conteúdo livre potencialmente discriminatório

**Trechos:** `docs/M4_SPEC.md`, regra 8: “NENHUM ranking/score automático e nenhuma decisão automatizada”; `docs/DOMAIN_RULES.md`, M2 regra 6: texto livre e currículos podem conter atributos sensíveis e recrutadores não devem usá-los para triagem automática.

**Lacuna e impacto:** a regra proíbe automação na API, mas os snapshots incluem CV, experiência, formação e competências; nenhum mecanismo técnico pode impedir um consumidor humano ou exportação em lote de montar ranking externo. A spec não diz se os eventos de M5 exigirão motivo humano ou se a interface deve omitir/alertar sobre dados não necessários.

**Correção sugerida:** manter filtros e ordenações exclusivamente status/data, sem score, recomendação, embedding ou inferência. Documentar revisão humana para toda decisão de seleção, aviso de não usar atributos sensíveis e acesso mínimo por vaga. Tratar qualquer integração de IA/ranking como mudança de escopo com revisão jurídica e de segurança.

**Teste de regressão:** contract test garante ausência de score/rank/recommendation/decision fields e ordenação não permite ordenar por snapshot. Testes de arquitetura/documentação falham se endpoint adiciona critério automático sem aprovação do milestone.

---

## RISCO (dependente da implementação)

### R1 — ClamAV `INSTREAM` pode virar SSRF ou vetor de exaustão se o destino e o protocolo forem influenciáveis

**Trecho:** `docs/M4_SPEC.md`, Antivírus: “adaptador ClamAV via INSTREAM/TCP (serviço opcional no docker-compose, perfil `scan`)”.

**Hipótese:** não está especificado de onde vem host/porta, como o daemon é isolado nem como o protocolo lê blocos/respostas. Se URL/host vier de request, arquivo ou configuração controlável por tenant, o scanner vira SSRF para rede interna. Streams sem limite, muitos sockets, timeout infinito ou sem backpressure permitem DoS da API e do ClamAV. A spec não prova que isso ocorrerá.

**Correção sugerida:** host/porta fixos por configuração privilegiada, allowlist de rede e egress restrito; nunca buscar endereço, URL ou arquivo indicado pelo candidato. Enviar somente bytes já validados do storage interno, em chunks INSTREAM limitados, com limite total <= upload M2, deadline, concorrência bounded, cancellation e resposta protocolar estrita. Não logar payload/resposta com nome do arquivo.

**Teste de regressão:** configuração de scanner aceita apenas endpoint aprovado; valores de request nunca mudam destino. Testar limite de bytes, timeout, disconnect, fila cheia, cancelamento e resposta malformada; scanner não deve contactar destinos arbitrários nem permitir que o request retenha workers indefinidamente.

### R2 — `Clean` pode referir-se a bytes diferentes dos bytes servidos (TOCTOU)

**Trechos:** `docs/M4_SPEC.md`, scanner altera `ScanStatus` depois do scan; download só valida `ScanStatus == Clean`; snapshot armazena `Sha256`, tamanho e tipo.

**Hipótese:** sem storage imutável/endereçado por conteúdo e sem comparação do hash ao baixar, uma troca ou escrita concorrente entre scan e download pode manter o row como `Clean` e servir outro conteúdo. `Clean` isolado não prova que o binário aberto depois é o mesmo. O desenho não afirma que `StorageKey` é imutável após M2.

**Correção sugerida:** tratar hash/tamanho como identidade do objeto; transicionar `Pending→Clean` com compare-and-set sobre `ResumeFileId + Sha256` que o scanner realmente leu. Servir o mesmo objeto imutável/versionado e verificar hash contra `ResumeSnapshot.Sha256` antes de enviar. Exclusão, quarentena e scan devem concorrer por transições atômicas, sem ressuscitar arquivo eliminado nem marcar uma versão nova como limpa.

**Teste de regressão:** alterar/substituir bytes entre scan e download, durante a transição para Clean, e entre validação de estado e abertura do stream; todas as variantes devem falhar sem devolver conteúdo. O scan de uma versão não deve liberar outra versão do mesmo id/storage key.

---

## Decisões recomendadas antes de implementação

1. Resolver B1–B3: campos de snapshot segundo visibilidade/consentimento, política de exclusão/retention e currículo obrigatório/opcional.
2. Fixar DTOs, ownership predicates, escopo/fingerprint/replay do `Idempotency-Key`, retorno uniforme e a relação candidatura/evento/currículo.
3. Especificar lock order e método transacional para Job/Organization/limite diário/perfil/currículo e submissão atômica com evento/auditoria.
4. Definir lifecycle do scanner e de arquivos retidos; nenhum caminho pode servir `Pending`, `Infected` ou `Skipped`.
5. Atualizar allowlist arquitetural apenas com `CandidateApplicationQueries`, adicionar filtros/paginação/índices e políticas rate limit por metadata antes de abrir as rotas.

