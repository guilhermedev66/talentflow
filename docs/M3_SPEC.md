# M3 — Job Management: spec de design (rascunho para revisão de segurança)

Escopo: vagas por organização (CRUD, requisitos, estados, publicação), busca pública e filtros, favoritos do candidato. Etapas do pipeline, candidaturas e questionários NÃO entram aqui (M4, M5, M6).

## Modelo
- `Job` (Id, OrganizationId [ITenantEntity], Title, Description, Location, WorkMode enum {OnSite, Hybrid, Remote}, EmploymentType enum, SeniorityLevel enum, SalaryMin?/SalaryMax?/Currency? + `ShowSalary` bool, Status, CreatedByUserId, CreatedAt, UpdatedAt, PublishedAt?, ClosedAt?, ClosesAt? (prazo opcional), RowVersion/xmin).
- `JobRequirement` (Id, JobId, Kind {Skill, Experience, Education, Language, Other}, Text, IsRequired, MinYears?). Máx 30 por vaga. Requisitos devem ser profissionais e ligados à função; sem campos de atributos sensíveis (idade, gênero, raça, estado civil, foto, deficiência, religião); validar por regra explícita e documentar.
- `JobFavorite` (CandidateUserId, JobId, CreatedAt; único). Máx 200 por candidato.
- `JobStatusHistory` (JobId, From, To, ByUserId, At, Reason?) — preserva histórico.

## Máquina de estados (única fonte: Domain)
Draft → Published | Archived · Published → Paused | Closed · Paused → Published | Closed · Closed → Archived · Archived: terminal.
- Publicar exige: título, descrição, localização/modo, ≥1 requisito, e (se `ClosesAt`) data futura; organização ativa.
- Somente `Published` e não expirada (`ClosesAt` nulo ou futuro) é visível em busca pública e aceita candidaturas (M4). Expiração é avaliada na leitura, não por job em background.
- Transições inválidas → 409 Problem Details; editar vaga Published só campos não estruturais (documentar), com histórico.

## Autorização (lições do M1)
- Rotas de gestão: `/api/organizations/{orgId}/jobs...` com as policies existentes (OrganizationMember/OrganizationAdmin; org ativa; routeOrgId == tenant); 404 para recurso de outra org. Quem pode: Recruiter e OrganizationAdmin criam/editam/publicam/pausam/encerram; **arquivar e excluir apenas OrganizationAdmin**. Nunca confiar em `OrganizationId`/`CreatedByUserId` do body.
- Busca pública (`GET /api/jobs`, `GET /api/jobs/{id}`): **anônima de propósito** (allow-list explícita, documentada em docs/SECURITY.md), retorna DTO público (sem CreatedByUserId, sem rascunhos, sem organização inativa, salário só se `ShowSalary`), 404 uniforme para vaga não publicada/inexistente (sem diferenciar). Paginação com teto (pageSize ≤ 50), ordenação por allowlist, texto livre via parâmetros (sem SQL concatenado; `ILIKE` com escape de `%`/`_` ou `tsvector`), limite de tamanho do termo, `Cache-Control: public, max-age` curto SOMENTE na listagem pública; rate limit por IP (política por metadata, nunca path literal).
- Favoritos: apenas role Candidate autenticado; ownership pelo `sub`; favoritar vaga não pública → 404.

## Concorrência/integridade
- Mudança de estado e edição com `If-Match`/xmin (428 sem header, 412 desatualizado); transição dentro de transação com lock da linha da vaga; histórico gravado na mesma transação.
- FKs desde o início (Job→Organization Restrict, Requirement→Job Cascade, Favorite→Job Cascade).

## Auditoria e logs
AuditEvent para criar/publicar/pausar/encerrar/arquivar. Sem PII; texto da vaga não vai para logs.

## Critérios de aceitação (PostgreSQL real)
- Matriz de transições completa (válidas e inválidas); publicar sem requisitos → 400/409; histórico preservado; concorrência: duas transições simultâneas → uma vence, a outra 409/412.
- Cross-tenant: admin da org A recebe 404 em qualquer rota da vaga da org B; header X-Organization-Id alheio; routeOrg != tenant.
- Recruiter não arquiva; Candidate sem Membership não acessa rotas de gestão; org desativada → 404.
- Busca pública: só Published e não expirada, sem campos internos, filtros (texto, localização, modo, tipo, senioridade, faixa salarial só de vagas com ShowSalary), paginação com teto, ordenação allowlist, termos com `%`, `_`, aspas e 10 KB não quebram nem vazam; rate limit 429 problem+json sem bypass por barra final/caixa.
- Rascunho/pausada/encerrada/arquivada nunca aparecem na busca nem por id.
- Favoritos: IDOR, limite 200, idempotência, 404 para vaga não pública.
- Sem atributos sensíveis aceitos em requisitos (teste de validação).
- Migration nova sobre o schema do M2; Domain sem pacotes; testes de arquitetura passando.

## Papéis
Claude Backend Fallback implementa; Antigravity escreve testes adversariais e revisa; revisão de desenho por agente independente ANTES de implementar; Codex só se o limite permitir.

## Decisões pós-revisão de segurança (docs/security/M3_DESIGN_REVIEW.md) — VINCULANTES
Onde houver conflito com o texto acima, esta seção vence. Para I1–I7 e O1–O3, "Correção sugerida" e "Teste de regressão" do relatório são vinculantes, com os valores abaixo.
- **B1**: NÃO existe `DELETE` de vaga no M3 (a rota deve responder 404/405). Todo fim de vida é `Archived` (de Draft ou Closed), preservando `JobStatusHistory`. Recruiter ativo da mesma org tentando arquivar recebe **404** (igual ao M1; não-membro/outra org/org inativa também 404), sem alterar estado nem gravar histórico. FKs: Job→Organization Restrict; Job.CreatedByUserId→AspNetUsers Restrict; JobRequirement→Job Cascade; JobFavorite→Job Cascade; JobFavorite.CandidateUserId→AspNetUsers Restrict (exclusão de conta é decisão do M8); JobStatusHistory→Job Restrict; JobStatusHistory.ByUserId→AspNetUsers Restrict. AuditEvent também para edição relevante e arquivamento.
- **B2**: `Job`, `JobRequirement` e `JobStatusHistory` implementam `ITenantEntity` (OrganizationId coerente, validado em `ValidateTenantWrites`). Leituras públicas e de favoritos passam EXCLUSIVAMENTE por UMA classe `PublicJobQueries` (Infrastructure), que é a única nova entrada na allowlist de `IgnoreQueryFilters` do `LayerDependencyTests` (documentar em docs/SECURITY.md), aplicando sempre `AsNoTracking()` + join com Organizations onde `IsActive && Status==Published && (ClosesAt==null || ClosesAt>now)`. Filhos sempre resolvidos por `(child.Id == id && child.JobId == job.Id)` após resolver a vaga pelo tenant.
- **I1**: pageSize ≤ 50 (padrão 20), `page*pageSize ≤ 1000` (senão 400); termo de busca ≤ 100 chars, escape de `%`,`_`,`\`; `CommandTimeout` curto na busca; ordenação por allowlist (`publishedAt`, `title`); DTO público por allowlist explícita (sem CreatedByUserId, Status interno, ids de usuário); `Cache-Control: public, max-age=30` só nas respostas anônimas 200 de listagem/detalhe; `no-store` em TODA rota de gestão e favoritos.
- **I2**: filtros/ordenação por salário consideram SOMENTE vagas com `ShowSalary=true` (não há ordenação por salário); moeda e valores só aparecem se `ShowSalary`; validar Min ≤ Max, ≥ 0, teto razoável, moeda ISO-4217 por allowlist.
- **I3**: rotas `PUT/DELETE /api/candidates/me/favorites/{jobId}` (idempotentes, 204) e `GET /api/candidates/me/favorites`; a listagem devolve somente vagas atualmente públicas (as demais viram `{jobId, available:false}` sem título nem dados); limite de 200 serializado sob lock (linha do usuário), favoritar vaga não pública → 404; role Candidate, ownership pelo `sub`.
- **I4**: toda transição e edição em transação com `SELECT ... FOR UPDATE` da vaga, rechecando dentro dela organização ativa e Membership ativa do ator; histórico na mesma transação. Em `Published` só se edita Description e ClosesAt (estender); campos estruturais e requisitos (add/remove/edit) só em Draft ou Paused; invariante ≥1 requisito para Published/Paused→Published. Todas as mutações exigem `If-Match` (428/412).
- **I5**: DTOs explícitos (sem OrganizationId, CreatedByUserId, Status, datas de sistema); enums validados com `Enum.IsDefined`; texto puro sem caracteres de controle/bidi; limites: título 120, descrição 10 000, localização 120, requisito 300, requisitos ≤ 30. Requisitos/descrição são checados contra uma lista documentada de termos de atributos sensíveis (idade, sexo/gênero, raça/cor, estado civil, religião, foto, deficiência, gravidez, orientação, nacionalidade/origem — PT e EN) e rejeitados com 400 sem eco; documentada como heurística, a revisão humana continua necessária; nenhuma decisão automatizada.
- **I6**: rate limits por metadata (nunca path literal), com teto por IP encadeado: busca pública 60/min IP, detalhe 120/min IP, escrita de gestão 120/min usuário, favoritos 60/min usuário; teto de 200 vagas não arquivadas por organização (409 Problem Details).
- **I7**: todas as rotas de gestão usam policies declarativas (`[Authorize(Policy=...)]`) via requirement/handler existentes, nunca checagem imperativa dispersa; PlatformAdmin sem acesso especial; auditoria e logs sem PII nem texto da vaga.
- **O1**: o DTO público expõe `organization { name, slug }` (sem OrganizationId); filtro por `organizationSlug`; org inativa/inexistente = lista vazia/404. **O2**: limitações de rate limit em memória e scraping de dados públicos documentadas em docs/SECURITY.md. **O3**: histórico de status e listagem de gestão paginados (≤ 50).
