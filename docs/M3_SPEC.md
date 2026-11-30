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
