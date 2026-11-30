# M3 — Revisão de segurança do desenho

**Escopo:** revisão independente somente leitura da especificação `docs/M3_SPEC.md` em conjunto com o estado atual de M1/M2 (`docs/SECURITY.md`, `docs/API_CONTRACTS.md`, `docs/MEMORY.md`, `src/TalentFlow.Api/Program.cs`, `src/TalentFlow.Api/Authorization/OrganizationAuthorization.cs`, `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs`, `src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs`, `src/TalentFlow.Api/Controllers/OrganizationsController.cs` e `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs`). Não houve análise de código do M3 (ainda não implementado). Findings marcados com `(RISCO)` apontam lacunas ou ambiguidades de desenho que dependem de decisões vinculantes antes da implementação, sem afirmar vulnerabilidade já existente. Os testes indicados são propostas de regressão para o milestone.

> **Observações positivas de desenho:** a spec já incorpora aprendizados importantes de M1 e M2 — máquina de estados centralizada no Domain (`docs/M3_SPEC.md:11-12`), `Job` como `ITenantEntity` (`docs/M3_SPEC.md:6`), 404 uniforme para vagas não públicas/inexistentes (`docs/M3_SPEC.md:19`), filtro salarial restrito a vagas com `ShowSalary` (`docs/M3_SPEC.md:33`), `If-Match`/`xmin` com lock de linha na transição (`docs/M3_SPEC.md:23`), rate limiting por metadata do endpoint (`docs/M3_SPEC.md:19`), e preocupação explícita com ausência de atributos sensíveis em requisitos (`docs/M3_SPEC.md:7`).

## Resumo por severidade

- **BLOCKER:** 2 — (B1) contradição interna sobre exclusão de vaga (`excluir`) vs estado terminal `Archived`, preservação de histórico (`JobStatusHistory`), FKs ausentes e status HTTP indefinido para `Recruiter`; (B2) conflito arquitetural e risco de vazamento cross-tenant entre `Job [ITenantEntity]`, busca pública/favoritos sem tenant e a allowlist de `IgnoreQueryFilters` em `LayerDependencyTests`, além de entidades filhas sem escopo explícito de tenant.
- **IMPORTANT:** 7 — (I1) busca pública anônima (DoS por paginação profunda e `ILIKE`/`tsvector`, cache público vs dados privados/expirados, ausência de `Cache-Control: no-store` nas rotas privadas de gestão e ausência de allowlist explícita no DTO público); (I2) vazamento de salário oculto (`ShowSalary = false`) via ordenação (oráculo), moeda exposta e validação salarial; (I3) favoritos (vazamento de vagas que deixaram de ser públicas na listagem, corrida no limite de 200, idempotência e rota/ownership); (I4) máquina de estados, edição de vaga publicada e TOCTOU com desativação de organização, remoção de membership e mutação de requisitos; (I5) mass assignment amplo, ausência de limites de tamanho/enum/texto plano (XSS armazenado futuro no M10) e regra ambígua para requisitos discriminatórios; (I6) cobertura incompleta de rate limiting (gestão, detalhe público e favoritos) e ausência de teto de vagas por organização (spam/DoS); (I7) risco de omissão de autorização imperativa em múltiplas rotas de gestão, postura de `PlatformAdmin` e higiene de auditoria/logs/erros.
- **OPTIONAL:** 3 — (O1) exposição de `OrganizationId` vs slug no DTO público e comportamento de filtro por organização inativa/inexistente; (O2) postura operacional de rate limit em memória, `ForwardedHeaders` e scraping de dados públicos; (O3) paginação e limites em listagem interna de vagas e histórico de estados.

---

## BLOCKER

### B1 — Contradição interna sobre exclusão de vaga (`excluir`) vs estado terminal `Archived`, preservação de `JobStatusHistory`, FKs ausentes e status HTTP indefinido para `Recruiter`

**Trecho da spec (`docs/M3_SPEC.md:9,12,18,23-24,27,30-32`):**
> Linha 9: `` `JobStatusHistory` (JobId, From, To, ByUserId, At, Reason?) — preserva histórico. ``
> Linha 12: `Draft → Published | Archived · Published → Paused | Closed · Paused → Published | Closed · Closed → Archived · Archived: terminal.`
> Linha 18: `Quem pode: Recruiter e OrganizationAdmin criam/editam/publicam/pausam/encerram; **arquivar e excluir apenas OrganizationAdmin**.`
> Linha 24: `FKs desde o início (Job→Organization Restrict, Requirement→Job Cascade, Favorite→Job Cascade).`
> Linha 27: `AuditEvent para criar/publicar/pausar/encerrar/arquivar.`

**Impacto:**
1. **Semântica contraditória de exclusão (`DELETE`):** a linha 18 autoriza `OrganizationAdmin` a **"excluir"** vagas, mas a máquina de estados (linha 12) define `Archived` como estado terminal sem mencionar remoção física; a linha 23 omite `If-Match`/lock para exclusão; a linha 27 omite `excluir` de `AuditEvent`; e os critérios de aceitação (linhas 30–37) não especificam nenhuma regra de exclusão.
2. **Destruição de histórico e quebra futura de integridade (M4):** se um implementador criar `DELETE /api/organizations/{orgId}/jobs/{id}` com remoção física em qualquer estado (`Published`, `Closed` etc.), ou apagará `JobStatusHistory` em cascata (violando "preserva histórico" e apagando trilha de auditoria), ou quebrará por FK `Restrict` — além de conflitar com candidaturas (`Application → Job`) no M4.
3. **FKs obrigatórias omitidas na linha 24:** a spec não define as chaves estrangeiras `JobStatusHistory → Job` (deve ser `Restrict` se histórico for preservado), `Job.CreatedByUserId → AspNetUsers` (`Restrict`), `JobStatusHistory.ByUserId → AspNetUsers` (`Restrict`) e `JobFavorite.CandidateUserId → AspNetUsers` (`Cascade` ou `Restrict`, alinhado ao plano de exclusão de conta do M8 em `docs/SECURITY.md:54`).
4. **Status HTTP indefinido para `Recruiter` em rota exclusiva de `OrganizationAdmin`:** em M1 (`docs/API_CONTRACTS.md:23`, `OrganizationsController.cs:74`), `Recruiter` recebe `404` em rotas `OrganizationAdmin` (porque a falha de `AuthorizeAsync` retorna `NotFound()`), e uma divergência sobre esse status já gerou regressão documentada (`docs/MEMORY.md:14`). Sem fixar se `Recruiter` da mesma org recebe `403` ou `404` ao tentar arquivar/excluir (enquanto não-membros e outras orgs recebem sempre `404`), implementação e testes podem divergir.

**Correção sugerida:**
- Fixar decisão vinculante em `docs/M3_SPEC.md` antes da implementação:
  1. **Eliminar exclusão física (`DELETE`) em M3** (toda remoção de ciclo de vida passa por `Draft → Archived` ou `Closed → Archived`), **OU** restringir `DELETE /api/organizations/{orgId}/jobs/{id}` exclusivamente a vagas em estado `Draft` nunca publicadas, exigindo `OrganizationAdmin`, `If-Match`/`xmin`, lock da linha e registro em `AuditEvent` (`job.deleted`), retornando `409` para qualquer outro estado (`Published`, `Paused`, `Closed`, `Archived`).
  2. Especificar todas as FKs na migration: `Job.OrganizationId → Organizations` (`Restrict`), `Job.CreatedByUserId → AspNetUsers` (`Restrict`), `JobRequirement.JobId → Jobs` (`Cascade`), `JobFavorite.JobId → Jobs` (`Cascade`), `JobFavorite.CandidateUserId → AspNetUsers` (`Cascade` ou `Restrict` documentado para M8), `JobStatusHistory.JobId → Jobs` (`Restrict`, ou `Cascade` somente se `DELETE` for proibido fora de `Draft` sem histórico) e `JobStatusHistory.ByUserId → AspNetUsers` (`Restrict`).
  3. Fixar explicitamente o contrato HTTP de RBAC: não-membro / outra org / org inativa → `404` uniforme; `Recruiter` ativo da mesma org tentando arquivar (ou excluir) → escolher explicitamente `403` (mais semântico pois o `Recruiter` já lê a vaga) ou `404` (consistente com M1 `OrganizationsController`), e documentar em `docs/API_CONTRACTS.md`.

**Teste de regressão:**
- `Recruiter` tenta arquivar (e excluir, se existir endpoint) vaga da própria org → retorna exatamente o status contratado (`403` ou `404`), sem alterar estado nem gravar `JobStatusHistory`.
- Usuário de outra org tenta arquivar/excluir vaga → `404` uniforme.
- Se `DELETE` for proibido em M3: confirmar inexistência da rota (`404`/`405`). Se `DELETE` for permitido apenas em `Draft`: `DELETE` em `Published`/`Paused`/`Closed`/`Archived` → `409`, `DELETE` em `Draft` sem `If-Match` → `428`, com `If-Match` válido como `OrganizationAdmin` → `204` + `AuditEvent`.

---

### B2 — Conflito arquitetural e risco de vazamento cross-tenant entre `Job [ITenantEntity]`, busca pública/favoritos sem tenant e a allowlist de `IgnoreQueryFilters` (`LayerDependencyTests`)

**Trecho da spec (`docs/M3_SPEC.md:6-9,19-20,37`) e contexto (`src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:170-178,197-222`, `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs:60-92`):**
> `docs/M3_SPEC.md:6`: `` `Job` (Id, OrganizationId [ITenantEntity], ...) ``
> `docs/M3_SPEC.md:19-20`: `Busca pública (GET /api/jobs, GET /api/jobs/{id}): anônima de propósito ... Favoritos: apenas role Candidate autenticado; ownership pelo sub; favoritar vaga não pública → 404.`
> `docs/M3_SPEC.md:37`: `testes de arquitetura passando.`
> `ApplicationDbContext.cs:177-178`: `modelBuilder.Entity<TEntity>().HasQueryFilter(entity => TenantOrganizationId != null && entity.OrganizationId == TenantOrganizationId);`
> `LayerDependencyTests.cs:69`: `["IgnoreQueryFilters"] = ["src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs"]`

**Impacto:**
1. **Bloqueio direto na arquitetura atual:** com `Job : ITenantEntity`, todas as consultas em `db.Jobs` com `TenantOrganizationId == null` (exatamente o caso de `GET /api/jobs`, `GET /api/jobs/{id}` e das rotas de favoritos de `Candidate`) retornam **0 registros** pelo filtro fail-closed. Por outro lado, `LayerDependencyTests.cs:69` bloqueia qualquer uso de `IgnoreQueryFilters()` fora de `MembershipQueries.cs`.
2. **Risco alto de contorno inseguro durante a implementação:** sem uma regra de desenho explícita, há dois atalhos perigosos:
   - Remover `ITenantEntity` de `Job` → perde-se o filtro global fail-closed **e** a barreira `ValidateTenantWrites()` (`ApplicationDbContext.cs:197-222`) nas rotas de gestão, abrindo espaço para BOLA/IDOR cross-tenant.
   - Espalhar `IgnoreQueryFilters()` em controllers/serviços diferentes (busca, detalhe, criar favorito, listar favoritos) → aumenta drasticamente a chance de um ponto esquecer `Status == Published`, `ClosesAt == null || ClosesAt > now` ou `Organization.IsActive == true`, expondo vagas privadas ou de organizações desativadas.
3. **Entidades filhas (`JobRequirement`, `JobStatusHistory`) sem marcação explícita de tenant:** a spec marca apenas `Job` como `[ITenantEntity]` (`docs/M3_SPEC.md:6-9`). Se `JobRequirement` ou `JobStatusHistory` forem consultadas diretamente por `requirementId` sem filtrar simultaneamente pela `Job` do tenant (ou sem implementar `ITenantEntity` com `OrganizationId`), um endpoint como `PUT/DELETE /api/organizations/{orgId}/jobs/{jobId}/requirements/{reqId}` fica suscetível a IDOR cross-tenant/cross-job.

**Correção sugerida:**
- Manter `Job` implementando `ITenantEntity` (preservando filtro global fail-closed e `ValidateTenantWrites()`).
- Criar **uma única classe dedicada e auditada de leitura pública** na camada Infrastructure — ex.: `PublicJobQueries` (seguindo exatamente o padrão de `MembershipQueries.cs`) — e incluí-la na allowlist de `IgnoreQueryFilters` em `LayerDependencyTests.cs` (e documentá-la em `docs/SECURITY.md`).
- Toda consulta pública (`GET /api/jobs`, `GET /api/jobs/{id}`, verificação de elegibilidade ao favoritar e hidratação da listagem de favoritos) **deve** passar exclusivamente por `PublicJobQueries`, que encapsula em um único predicado obrigatório `AsNoTracking()` + join com `Organizations` onde `o.IsActive && j.Status == JobStatus.Published && (j.ClosesAt == null || j.ClosesAt > now)`.
- Para `JobRequirement` e `JobStatusHistory`: implementar `ITenantEntity` (com `OrganizationId` coerente com `Job.OrganizationId` e validado em escrita) **ou** exigir em regra vinculante que toda consulta/mutação resolva primeiro `Job` pelo filtro de tenant e filtre filhos sempre por `(r.Id == reqId && r.JobId == job.Id)`.

**Teste de regressão:**
- Teste de arquitetura (`LayerDependencyTests`) confirma que `IgnoreQueryFilters` só existe em `MembershipQueries.cs` e `PublicJobQueries.cs`.
- Teste unitário/integração confirma que `db.Jobs` sem `TenantOrganizationId` (fora de `PublicJobQueries`) retorna vazio e falha ao tentar gravar (`ValidateTenantWrites`).
- Teste cross-tenant em requisitos: Admin da Org A tenta `PUT`/`DELETE /api/organizations/{orgA}/jobs/{jobA}/requirements/{reqDeOrgB}` (e com `jobB`) → `404` uniforme, sem alterar o requisito da Org B.

---

## IMPORTANT

### I1 — Busca pública anônima: DoS por paginação profunda e `ILIKE`/`tsvector`, risco de vazamento via `Cache-Control`, ausência de `no-store` nas rotas privadas de gestão e DTO público sem allowlist explícita (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:14,19,33-34`) e contexto (`src/TalentFlow.Api/Program.cs:118,176-177`):**
> `docs/M3_SPEC.md:19`: `Busca pública (GET /api/jobs, GET /api/jobs/{id}): anônima de propósito (allow-list explícita, documentada em docs/SECURITY.md), retorna DTO público (sem CreatedByUserId, sem rascunhos, sem organização inativa, salário só se ShowSalary), 404 uniforme para vaga não publicada/inexistente (sem diferenciar). Paginação com teto (pageSize ≤ 50), ordenação por allowlist, texto livre via parâmetros (sem SQL concatenado; ILIKE com escape de %/_ ou tsvector), limite de tamanho do termo, Cache-Control: public, max-age curto SOMENTE na listagem pública...`
> `Program.cs:176-177`: `if (context.Request.Path.StartsWithSegments("/api/auth") || context.Request.Path.StartsWithSegments("/api/candidates")) context.Response.Headers.CacheControl = "no-store";`

**Impacto:**
1. **DoS por paginação profunda e overflow:** a spec limita `pageSize ≤ 50`, mas não limita `page` (offset). Um cliente anônimo enviando `?page=100000000&pageSize=50` causa overflow em `(page - 1) * pageSize` (`500`) ou `OFFSET` gigantesco no PostgreSQL (CPU/IO DoS). Valores inválidos (`page < 1`, `pageSize < 1`) também precisam de tratamento explícito (`400`).
2. **Injeção lógica / erro 500 / DoS em busca de texto:**
   - A spec não define o teto numérico de tamanho do termo `q` (a linha 33 cita teste com 10 KB, mas não define o limite máximo aceito).
   - Em PostgreSQL `ILIKE`, o caractere de escape padrão é `\`: escapar `%` e `_` sem escapar primeiro `\` (`\` → `\\`) permite contornar o escape com `\%` (que vira `\\%`, reativando o wildcard `%`). Além disso, `ILIKE '%termo%'` sem índice `pg_trgm` força sequential scan sobre `Description` em rota anônima.
   - Se for usado `tsvector`, usar `to_tsquery` em vez de `plainto_tsquery`/`websearch_to_tsquery` permite erro de sintaxe (`42601` → `500`) com aspas, `&`, `|`, `!`, `(`.
   - Byte nulo (`\0`) em `q` ou outros filtros de texto causa erro de encoding no PostgreSQL (`22021` → `500`) se não for rejeitado na validação.
3. **Cache público e ausência de `no-store` em rotas privadas:**
   - `Program.cs:176-177` aplica `Cache-Control: no-store` apenas a `/api/auth` e `/api/candidates` — **todas as rotas de `/api/organizations/**` (incluindo rascunhos, salários ocultos, `CreatedByUserId` e histórico) ficam hoje sem `Cache-Control: no-store`**, permitindo cache em navegador ou proxy corporativo.
   - Na listagem pública `GET /api/jobs`, `Cache-Control: public, max-age` sem limite explícito ("curto" indefinido) pode manter vagas pausadas/encerradas/de org desativada em caches compartilhados por tempo excessivo; além disso, **nunca** pode ser emitido em respostas de erro (`400`/`429`/`500`) e o endpoint **nunca** pode variar o corpo conforme o header `Authorization` (ex.: proibir incluir `isFavorited` ou dados de membro na busca pública — caso contrário ocorre *web cache deception* / vazamento entre usuários!).
   - `GET /api/jobs/{id}` deve emitir explicitamente `Cache-Control: no-store` (ou `no-cache`) para que pausa/encerramento/expiração/desativação de org tenham efeito imediato na leitura direta.
4. **DTO público definido por denylist em vez de allowlist:** a linha 19 lista apenas o que excluir ("sem `CreatedByUserId`..."), omitindo a lista fechada de campos permitidos — o que pode vazar `RowVersion`/`xmin`, `ETag`, `UpdatedAt`, `ClosedAt`, `JobStatusHistory` (com `ByUserId` e `Reason` interno) ou metadados internos da `Organization`.
5. **Allow-list de `[AllowAnonymous]` apenas documental:** sem isolamento em controller dedicado e teste automatizado verificando a allow-list de endpoints `[AllowAnonymous]`, futuras ações adicionadas ao mesmo controller podem herdar acesso anônimo acidentalmente.

**Correção sugerida:**
- Fixar paginação estrita: `page` ∈ `[1, 200]` (ou cursor opaco), `pageSize` ∈ `[1, 50]` (default 20); fora da faixa → `400 ValidationProblemDetails` (sem eco do valor).
- Fixar busca de texto: `q` máx. `100` caracteres (rejeitar `> 100` ou controles/`\0`/bidi com `400`); se usar `ILIKE`, escapar `\` → `\\`, `%` → `\%`, `_` → `\_` explicitamente com `ESCAPE '\'` e prever índice adequado (`pg_trgm` ou `tsvector`); se usar full-text, usar exclusivamente `plainto_tsquery` ou `websearch_to_tsquery` (nunca `to_tsquery`) com índice GIN.
- Fixar cache:
  - Estender `Program.cs:176` para aplicar `Cache-Control: no-store` em `/api/organizations` (todas as rotas de gestão).
  - Em `GET /api/jobs`: emitir `Cache-Control: public, max-age=30` **somente** em `200 OK`, ignorando completamente qualquer credencial `Authorization` enviada (corpo 100% independente do chamador).
  - Em `GET /api/jobs/{id}`: emitir `Cache-Control: no-store`.
- Fixar allowlist explícita do DTO público: `{ id, organizationName, organizationSlug, title, description, location, workMode, employmentType, seniorityLevel, salaryMin, salaryMax, currency, publishedAt, closesAt, requirements: [{ kind, text, isRequired, minYears }] }` (sem `CreatedByUserId`, sem `Status` interno além de implicitamente publicado, sem `UpdatedAt`/`ClosedAt`, sem `RowVersion`/`ETag`, sem `JobStatusHistory`, sem `isFavorited`).
- Isolar `GET /api/jobs` e `GET /api/jobs/{id}` em controller público read-only dedicado com `[AllowAnonymous]` por action, atualizar a allow-list em `docs/SECURITY.md` e adicionar teste automatizado (via `EndpointDataSource`/reflection) garantindo que nenhum outro endpoint do assembly tenha `[AllowAnonymous]`.

**Teste de regressão:**
- `GET /api/jobs?page=0`, `page=201`, `page=2147483647`, `pageSize=0`, `pageSize=51`, `sort=invalid`, `q=<10KB>`, `q=foo\0bar`, `q=a'\"&|!():\\%%_` → `400` (para limites/controles/sort inválido) ou `200` seguro sem `500`, sem match wildcard indevido (`%`/`_`/`\%` tratados literalmente) e sem detalhes de SQL/DB.
- `GET /api/jobs` com header `Authorization` de um `OrganizationAdmin` da Org A contendo vagas `Draft`/`Paused` e vagas favoritadas → retorna resposta idêntica à anônima (zero `Draft`/`Paused`, zero campo privado), com `Cache-Control: public, max-age=30` somente em `200` (e sem `public` em `400`/`429`).
- `GET /api/organizations/{orgId}/jobs` e `GET /api/jobs/{id}` retornam `Cache-Control: no-store`.
- Inspeção JSON do corpo de `GET /api/jobs` e `GET /api/jobs/{id}` verifica allowlist exata de chaves (nenhum `createdByUserId`, `rowVersion`, `xmin`, `etag`, `closedAt`, `history`).
- Teste automatizado lista todos os endpoints com `IAllowAnonymous` e valida correspondência exata com a allow-list esperada.

---

### I2 — Vazamento de salário oculto (`ShowSalary = false`) via ordenação (oráculo), exposição de moeda e ausência de validação salarial (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:6,19,33`):**
> Linha 6: `SalaryMin?/SalaryMax?/Currency? + ShowSalary bool`
> Linha 19: `salário só se ShowSalary`
> Linha 33: `filtros (texto, localização, modo, tipo, senioridade, faixa salarial só de vagas com ShowSalary), paginação com teto, ordenação allowlist`

**Impacto:**
1. **Oráculo de salário oculto via ordenação:** a spec protege corretamente o *filtro* de faixa salarial (`ShowSalary == true`), mas não restringe a *ordenação*. Se a allowlist de ordenação incluir `salary_asc` ou `salary_desc` e ordenar vagas com `ShowSalary == false` pelos valores reais de `SalaryMin`/`SalaryMax`, um atacante posiciona a vaga oculta entre duas vagas com salário público e descobre a faixa salarial privada por busca binária.
2. **Vazamento parcial via `Currency`:** se o DTO público zerar apenas `SalaryMin`/`SalaryMax` mas retornar `Currency` quando `ShowSalary == false`, revela metadado de configuração salarial.
3. **Inconsistência e abuso de valores numéricos/moeda:** a spec não exige `SalaryMin >= 0`, `SalaryMax >= SalaryMin`, teto/precisão numérica (risco de overflow em `decimal`), allowlist ISO-4217 para `Currency` (ex.: `BRL`, `USD`, `EUR`), obrigatoriedade de `Currency` quando há valor salarial, coerência de `ShowSalary = true` sem nenhum valor informado, nem comportamento do filtro salarial entre moedas diferentes (comparar `10000 BRL` com `10000 USD`).

**Correção sugerida:**
- Na ordenação pública (`sort` allowlist explícita, ex.: `published_desc`, `published_asc`, `salary_desc`, `salary_asc`): projetar/ordenar salário efetivo como `ShowSalary ? SalaryMax/SalaryMin : null` com `NULLS LAST` (ou ordenar apenas por `published_desc`/`published_asc` no M3 e documentar). Nunca usar valores de salário de vagas com `ShowSalary == false` em `WHERE` **nem** em `ORDER BY`.
- No DTO público: quando `ShowSalary == false`, retornar `salaryMin = null`, `salaryMax = null`, `currency = null`.
- Validação de escrita e filtro:
  - `SalaryMin` e `SalaryMax` em `[0, 10_000_000]` (precisão `decimal(12,2)`), `SalaryMax >= SalaryMin` quando ambos presentes;
  - `Currency` obrigatório quando `SalaryMin` ou `SalaryMax` estiver preenchido, restrito a allowlist ISO-4217 maiúscula (ex.: `BRL`, `USD`, `EUR`, `GBP`) — caso contrário `400`;
  - Quando `ShowSalary == true`, exigir ao menos `SalaryMin` ou `SalaryMax` preenchido (ou documentar que exibe nulo);
  - No filtro público por faixa salarial (`minSalary`/`maxSalary`), rejeitar negativos/invertidos (`minSalary > maxSalary`) ou fora de faixa com `400`, e exigir ou suportar filtro por `currency` (ou filtrar somente na moeda solicitada).

**Teste de regressão:**
- Criar vaga A (`ShowSalary = true`, 5000 BRL), vaga B (`ShowSalary = false`, 7500 BRL) e vaga C (`ShowSalary = true`, 10000 BRL):
  - `GET /api/jobs?minSalary=7000&maxSalary=8000` → NÃO retorna B.
  - `GET /api/jobs?sort=salary_asc` e `sort=salary_desc` → B aparece sempre no fim (`NULLS LAST`), nunca entre A e C, e com `salaryMin`, `salaryMax` e `currency` nulos.
- Criar vaga com `SalaryMin = -1`, `SalaryMin > SalaryMax`, `Currency = "XXX"` ou `Currency` ausente com salário preenchido → `400`.

---

### I3 — Favoritos: vazamento de vagas que deixaram de ser públicas na listagem, corrida no limite de 200, idempotência e indefinição de rota/perfil (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:8,20,24,35`):**
> Linha 8: `` `JobFavorite` (CandidateUserId, JobId, CreatedAt; único). Máx 200 por candidato. ``
> Linha 20: `Favoritos: apenas role Candidate autenticado; ownership pelo sub; favoritar vaga não pública → 404.`
> Linha 35: `Favoritos: IDOR, limite 200, idempotência, 404 para vaga não pública.`

**Impacto:**
1. **Vazamento pós-favorito (mudança de estado/expiração/desativação de org):** um candidato favorita a vaga X enquanto `Published`. Depois, a organização pausa, encerra, arquiva X, X expira (`ClosesAt <= now`) ou a organização é desativada (`IsActive == false`). A spec não define o que `GET /favorites` retorna nesse cenário:
   - Se retornar os dados da vaga sem revalidar a visibilidade pública na leitura, **vaza conteúdo/atualizações de vaga privada ou organização desativada** (violando a linha 14/34).
   - Por outro lado, se ocultar silenciosamente o favorito da listagem enquanto o registro continua contando para o limite de 200, o candidato fica **permanentemente sem conseguir listar nem liberar essas cotas** (DoS funcional de cota).
2. **Corrida no limite de 200 favoritos:** sob `READ COMMITTED` no PostgreSQL, checar `CountAsync < 200` e inserir sem lock de linha permite que requisições concorrentes do mesmo candidato ultrapassem o teto de 200.
3. **Idempotência no limite e em vaga não pública:** se o candidato já tem 200 favoritos e envia uma repetição idempotente para uma vaga já favoritada, uma checagem ingênua `count >= 200` antes de verificar existência retornaria `409` em vez de sucesso idempotente; e se a vaga já favoritada tiver saído do ar, re-favoritá-la deve retornar `404` (não reconfirmar existência).
4. **Rota, `Cache-Control: no-store`, `CandidateProfile` e membro de org como candidato:**
   - A spec não fixa a rota dos favoritos. Colocá-la fora de `/api/candidates/me/favorites` perderia automaticamente o `Cache-Control: no-store` de `Program.cs:176` e o padrão `/me` sem `userId` na URL.
   - Não está definido se favoritar exige `CandidateProfile` já criado (como nas rotas M2) ou apenas usuário autenticado com role `Candidate`.
   - Como todo usuário registrado em M1 possui a role global `Candidate` (`docs/SECURITY.md:13`), um `Recruiter`/`OrganizationAdmin` da Org A também é `Candidate`; precisa ficar explícito que favoritar consulta **somente** `PublicJobQueries` — nunca permitindo favoritar rascunho/pausada da própria org.

**Correção sugerida:**
- Fixar rotas sob `/api/candidates/me/favorites` (herdando `Cache-Control: no-store` e ownership exclusivo via `sub`):
  - `GET /api/candidates/me/favorites` (paginado, `pageSize ≤ 50`),
  - `PUT /api/candidates/me/favorites/{jobId:guid}` (idempotente: `201` criado ou `200`/`204` já existente),
  - `DELETE /api/candidates/me/favorites/{jobId:guid}` (`204` removido ou idempotente / `404` se não favoritado — fixar e documentar; nunca diferenciar vaga inexistente de vaga de outro usuário).
- Autorização: `[Authorize(Roles = "Candidate")]` (`PlatformAdmin` → `403`). Documentar explicitamente se `CandidateProfile` é opcional (pois `JobFavorite` referencia `CandidateUserId`) ou obrigatório.
- Visibilidade na listagem (`GET /api/candidates/me/favorites`):
  - Reavaliar visibilidade pública via `PublicJobQueries` na leitura: vagas ainda públicas retornam `{ jobId, createdAt, isAvailable: true, job: <PublicJobDto> }`; vagas que passaram a `Paused`/`Closed`/`Archived`/expirada/org inativa retornam **somente** `{ jobId, createdAt, isAvailable: false, job: null }` — sem expor título/descrição atualizados nem o motivo da indisponibilidade — permitindo que o candidato remova o item com `DELETE /api/candidates/me/favorites/{jobId}` para liberar sua cota de 200.
- Concorrência no limite de 200: dentro da transação de `PUT /favorites/{jobId}`, bloquear a linha do usuário (`SELECT * FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE`), validar via `PublicJobQueries` que a vaga é pública (`404` caso contrário), checar se já é favorita (retornar sucesso idempotente mesmo com 200 itens), contar e rejeitar com `409` se `count >= 200`, apoiado por índice único `(CandidateUserId, JobId)`.

**Teste de regressão:**
- Candidato A favorita vaga X (pública) → `201`; org pausa/encerra/desativa X → `GET /api/candidates/me/favorites` retorna `isAvailable: false, job: null` (zero dados da vaga/motivo), e `DELETE /api/candidates/me/favorites/{X}` funciona liberando a cota.
- `OrganizationAdmin` da Org A (que tem role global `Candidate`) tenta favoritar vaga `Draft` ou `Paused` da própria Org A → `404`.
- `PlatformAdmin` chama `GET`/`PUT`/`DELETE /api/candidates/me/favorites` → `403`.
- Duas chamadas simultâneas `PUT /favorites/{job200}` e `PUT /favorites/{job201}` com 199 favoritos → exatamente uma vence e a outra retorna `409`, total permanece 200.
- Reenvio de `PUT /favorites/{jobJaFavoritada}` com 200 favoritos → sucesso idempotente (`200`/`204`), não `409`.
- Candidato B tenta `DELETE /api/candidates/me/favorites/{jobFavoritadaPorA}` → não remove favorito de A.

---

### I4 — Máquina de estados, edição de vaga publicada e TOCTOU com desativação de organização, remoção de membership e requisitos (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:11-15,22-23,30`):**
> Linha 12-13: `Draft → Published | Archived · Published → Paused | Closed · Paused → Published | Closed · Closed → Archived · Archived: terminal. Publicar exige: título, descrição, localização/modo, ≥1 requisito, e (se ClosesAt) data futura; organização ativa.`
> Linha 15: `Transições inválidas → 409 Problem Details; editar vaga Published só campos não estruturais (documentar), com histórico.`
> Linha 23: `Mudança de estado e edição com If-Match/xmin (428 sem header, 412 desatualizado); transição dentro de transação com lock da linha da vaga; histórico gravado na mesma transação.`

**Impacto:**
1. **TOCTOU entre mutações de vaga e desativação da organização / remoção de membership:** a linha 23 prevê lock apenas na linha da vaga. Se a organização for desativada ou o `Recruiter`/`OrganizationAdmin` perder o papel concorrentemente durante uma edição ou transição, a mutação pode concluir sem revalidar `Organization.IsActive` e `Membership` dentro da transação (diferente do padrão seguro de M1 em `OrganizationsController.cs:92-94,118-120`).
2. **TOCTOU entre `POST /publish` e CRUD de requisitos (e corrida no limite de 30 requisitos):** se `POST`/`PUT`/`DELETE /requirements` não bloquear a mesma linha de `Job` (`SELECT ... FOR UPDATE`), duas corridas críticas ocorrem:
   - `DELETE /requirements/{ultimoId}` simultâneo com `POST /publish` pode publicar uma vaga com **0 requisitos**;
   - dois `POST /requirements` simultâneos no 30º item estouram o limite de 30 requisitos sob `READ COMMITTED`.
3. **Edição de vaga `Published` (e de `Paused`/`Closed`/`Archived`) subespecificada:**
   - A linha 15 não define quais campos são "não estruturais" — deixar isso aberto pode permitir alterar `Title`, `WorkMode`, `EmploymentType`, `SeniorityLevel`, salário ou `ClosesAt` (inclusive retroagir `ClosesAt` para o passado) sem regra clara, ou remover o último requisito de uma vaga já publicada.
   - Não há regra proibindo edição de vaga `Closed` ou `Archived` (nem bloqueando CRUD de requisitos em `Closed`/`Archived`).
   - A linha 15 exige gravar "histórico" na edição de vaga `Published`, mas `JobStatusHistory (JobId, From, To, ByUserId, At, Reason?)` modela transições de estado — não está definido se uma edição gera uma linha `(Published → Published)` com motivo/tipo ou apenas `AuditEvent`.
4. **Re-publicação (`Paused → Published`) e vagas `Published` já expiradas:**
   - Se `Paused → Published` não revalidar integralmente as pré-condições de publicação (`≥1 requisito`, `ClosesAt` nulo ou futuro, organização ativa), uma vaga pausada com prazo já vencido ou requisitos removidos volta a `Published` em estado inconsistente.
   - Falta definir se uma vaga `Published` com `ClosesAt <= now` (expirada na leitura) ainda pode transitar para `Paused`/`Closed` ou ter `ClosesAt` estendido.
5. **Contorno de `If-Match`/`xmin` e dupla transição concorrente:**
   - Se `If-Match: *` for aceito (ou se `If-Match` malformado lançar `FormatException` → `500`), quebra-se a concorrência otimista.
   - Em duas transições simultâneas com o **mesmo `If-Match` válido** (ex.: `Published → Paused` e `Published → Closed`), se a segunda requisição ler o `Job` *antes* do `FOR UPDATE`, o ChangeTracker do EF Core pode manter o `xmin`/estado obsoleto caso não recarregue após adquirir o lock (ou confie apenas na checagem antes do lock).

**Correção sugerida:**
- **Locks e revalidação na transação:**
  - Em toda edição de vaga, transição de estado e CRUD de requisitos: iniciar transação, bloquear a linha de `Job` (`SELECT * FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE`), revalidar dentro da transação que `Organization.IsActive == true` e que a `Membership` do ator segue ativa com o papel exigido (`OrganizationAdmin` para arquivar).
  - Em `JobRequirement`: bloquear a linha de `Job` (`FOR UPDATE`) ao adicionar/alterar/remover requisitos; proibir CRUD de requisitos em `Closed` e `Archived` (`409`); em `Published`, proibir remoção que deixe `< 1` requisito (`409`) e exigir `If-Match` (ou documentar política explícita para mutação de requisitos em vaga `Published`).
- **Matriz fechada de edição por estado:**
  - `Draft` e `Paused`: edição completa de campos e requisitos (respeitando `If-Match`).
  - `Published`: definir explicitamente a allowlist de campos não estruturais editáveis (ex.: `Description`, `Location`, `ClosesAt` — exigindo que `ClosesAt`, se alterado, continue nulo ou futuro — e `ShowSalary`/ajustes definidos), bloqueando alteração de campos estruturais (`WorkMode`, `EmploymentType`, `SeniorityLevel`, ou conforme decisão fechada) com `409`; registrar a edição via `AuditEvent` (`job.updated`) e/ou entrada explícita em `JobStatusHistory` (`Published → Published`) conforme contrato fechado.
  - `Closed` e `Archived`: totalmente imutáveis (`409` em edição e em requisitos; em `Closed`, apenas transição `Closed → Archived` é permitida).
- **Re-publicação e expiração:** aplicar todas as pré-condições de publicação tanto em `Draft → Published` quanto em `Paused → Published`; definir explicitamente que vaga `Published` expirada (`ClosesAt <= now`) pode transitar para `Closed` (e definir se `Paused` é permitido).
- **`ETag`/`If-Match`:** emitir `ETag: "<xmin>"` em `GET /api/organizations/{orgId}/jobs/{id}` e em todas as respostas de criação/edição/transição de gestão (nunca em rotas públicas); exigir `If-Match` numérico válido (`428` se ausente, `412` se malformado, `If-Match: *`, ou divergente do `xmin` atual lido **após** o lock `FOR UPDATE`).

**Teste de regressão:**
- Duas transições simultâneas com o mesmo `If-Match` (`Published → Paused` e `Published → Closed`) → exatamente uma `200` e a outra `412` (ou `409`), com apenas 1 registro novo coerente em `JobStatusHistory`.
- `DELETE /requirements/{ultimoId}` concorrente com `POST /publish` → nunca resulta em vaga `Published` com 0 requisitos.
- Dois `POST /requirements` simultâneos no limite de 30 → no máximo 30 requisitos persistidos (um `201`, um `409`).
- `If-Match: *` ou `If-Match: "abc"` em edição/transição → `412` (nunca `200` nem `500`); sem `If-Match` → `428`.
- `Paused → Published` com `ClosesAt` no passado → `409`/`400`.
- Editar ou alterar requisitos em vaga `Closed` ou `Archived` → `409`; editar campo estrutural em vaga `Published` → `409`.

---

### I5 — Mass assignment amplo, ausência de limites de tamanho/enum/texto plano (XSS armazenado futuro no M10) e regra ambígua para requisitos discriminatórios (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:6-7,18,36`):**
> Linha 7: `` `JobRequirement` (Id, JobId, Kind {Skill, Experience, Education, Language, Other}, Text, IsRequired, MinYears?). Máx 30 por vaga. Requisitos devem ser profissionais e ligados à função; sem campos de atributos sensíveis (idade, gênero, raça, estado civil, foto, deficiência, religião); validar por regra explícita e documentar. ``
> Linha 18: `Nunca confiar em OrganizationId/CreatedByUserId do body.`
> Linha 36: `Sem atributos sensíveis aceitos em requisitos (teste de validação).`

**Impacto:**
1. **Mass assignment além de `OrganizationId`/`CreatedByUserId`:** a spec não proíbe explicitamente no body campos controlados pelo servidor como `Id`, `Status`, `PublishedAt`, `ClosedAt`, `CreatedAt`, `UpdatedAt`, `RowVersion`, `JobId` ou `CandidateUserId`. Se DTOs de entrada reutilizarem entidades ou aceitarem `Status`, um `Recruiter` pode criar uma vaga já como `Published` (pulando pré-condições e auditoria) ou `Archived` (pulando RBAC de `OrganizationAdmin`).
2. **Armazenamento sem limites, enums abertos e XSS armazenado futuro (M10):**
   - A spec não define limites de tamanho para `Title`, `Description`, `Location`, `JobRequirement.Text`, `JobStatusHistory.Reason` nem faixa de `MinYears`. Textos de vários MB em `Description` aumentam o custo de busca pública e banda anônima.
   - Os valores válidos de `EmploymentType` e `SeniorityLevel` não estão listados na spec; aceitar inteiros arbitrários em enums C# (`999`) corrompe dados e filtros.
   - Campos de texto livre de vagas são consumidos por **visitantes anônimos** e candidatos no futuro frontend Angular (M10). Sem política explícita de texto plano + rejeição de caracteres de controle e bidi/RTLO (`U+202E`, usado para falsificar visualmente textos/salários) + proibição de eco em erros `400`, há risco de *stored XSS* futuro e spoofing visual.
3. **Regra ambígua e falso senso de segurança na validação de requisitos discriminatórios:**
   - Exigir "validar por regra explícita" sobre `JobRequirement.Text` (texto livre) sem definir o mecanismo exato gera dois riscos opostos:
     - **Falsos positivos** bloqueando requisitos legítimos (ex.: *"Experiência em acessibilidade para pessoas com deficiência"*, *"Edição de foto e vídeo"*);
     - **Falsa garantia de conformidade**, já que listas simples de palavras são facilmente contornadas por sinônimos, abreviações ou colocando o critério discriminatório em `Job.Description`.

**Correção sugerida:**
- Usar DTOs de entrada dedicados (records explícitos) que contenham **apenas** campos editáveis pelo cliente; ignorar ou rejeitar `Id`, `OrganizationId`, `CreatedByUserId`, `Status`, `PublishedAt`, `ClosedAt`, `CreatedAt`, `UpdatedAt`, `RowVersion`, `JobId`, `CandidateUserId`.
- Fixar limites e enums explicitamente na spec e no `ApplicationDbContext`:
  - `Title` obrigatório ≤ 200; `Description` obrigatório ≤ 10.000 (multilinha); `Location` ≤ 150; `JobRequirement.Text` obrigatório ≤ 300; `JobStatusHistory.Reason` opcional ≤ 500; `MinYears` opcional ∈ `[0, 50]`.
  - Definir listas fechadas para `EmploymentType` (ex.: `FullTime`, `PartTime`, `Contract`, `Internship`, `Temporary`) e `SeniorityLevel` (ex.: `Intern`, `Junior`, `Mid`, `Senior`, `Lead`, `Staff`, `Principal`, `Executive`), validando por nome estrito (`Enum.TryParse` + `Enum.IsDefined`, rejeitando inteiros fora do enum).
- Reutilizar a disciplina `TextRules` do M2 (`docs/API_CONTRACTS.md:45`): texto plano puro, rejeitar caracteres de controle (exceto `\n \r \t` em `Description`) e caracteres bidi/RTLO, nunca ecoar valores submetidos em `ValidationProblemDetails`, e documentar em `docs/SECURITY.md` e `docs/API_CONTRACTS.md` que o frontend (M10) **deve escapar toda saída** e nunca renderizar como HTML bruto (`[innerHTML]` proibido).
- Para requisitos discriminatórios / atributos sensíveis:
  - Manter minimização estrutural no schema (sem colunas nem `Kind` para atributos sensíveis).
  - Definir regra determinística explícita e testável sobre `JobRequirement.Text` (ex.: lista normalizada de padrões discriminatórios explícitos como exigência de idade/gênero/raça/estado civil/foto obrigatória/religião/exclusão por deficiência, evitando bloquear termos técnicos legítimos isolados) **e** documentar honestamente em `docs/SECURITY.md` que essa validação é uma barreira básica determinística, não substituindo moderação/conformidade trabalhista sobre texto livre.

**Teste de regressão:**
- Enviar `organizationId`, `createdByUserId`, `status: "Published"`, `publishedAt`, `closedAt`, `rowVersion` no `POST /api/organizations/{orgId}/jobs` → vaga é criada sempre em `Draft`, com `OrganizationId` da rota e `CreatedByUserId` do token.
- Enviar `<script>alert(1)</script>` em `Title`/`Description`/`Requirement.Text` → armazenado como texto plano sem execução nem alteração inesperada (e erros de validação em campos inválidos nunca ecoam o payload); enviar RTLO (`\u202E`) ou NUL (`\0`) ou texto acima do limite ou enum numérico `999` → `400` sem eco.
- Enviar requisito com atributo sensível/discriminatório coberto pela regra explícita → `400` (e teste positivo garantindo que requisitos profissionais legítimos passam).

---

### I6 — Cobertura incompleta de Rate Limiting (gestão, detalhe público e favoritos) e ausência de teto de vagas por organização (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:19,33`) e contexto (`src/TalentFlow.Api/Program.cs:122-158,216-237`):**
> `docs/M3_SPEC.md:19`: `rate limit por IP (política por metadata, nunca path literal).`
> `docs/M3_SPEC.md:33`: `rate limit 429 problem+json sem bypass por barra final/caixa.`

**Impacto:**
1. **Endpoints sem rate limit especificado:** a spec menciona rate limiting apenas na busca pública (`GET /api/jobs`), omitindo:
   - `GET /api/jobs/{id}` (enumeração/scraping por ID),
   - rotas de escrita e leitura de gestão `/api/organizations/{orgId}/jobs/**` (criação de vagas, edição, requisitos, transições — onde um recrutador comprometido pode gerar spam massivo de vagas, `JobStatusHistory` e `AuditEvent`),
   - rotas de favoritos `/api/candidates/me/favorites/**` (oráculo de sondagem rápida de `jobId` via `PUT` e flood de gravações).
2. **Spam e DoS no mural público via criação ilimitada de vagas:** qualquer usuário pode se cadastrar publicamente, criar até 3 organizações (M1) e, sem teto de vagas por organização (diferente de M2 que limita currículos/coleções e M3 que limita 30 requisitos e 200 favoritos), criar dezenas de milhares de vagas públicas × 30 requisitos, poluindo o índice público de busca e degradando `GET /api/jobs`.

**Correção sugerida:**
- Definir políticas explícitas de rate limiting selecionadas exclusivamente por `[EnableRateLimiting("<policy>")]` (metadata do endpoint, nunca por path), usando `AddPolicy` (IP) nas rotas anônimas e `AddUserOrIpPolicy` (por usuário + teto encadeado por IP no `GlobalLimiter`, padrão M2 em `Program.cs:148-155,221-237`) nas rotas autenticadas:
  - `jobs-public-search` (`GET /api/jobs`, `GET /api/jobs/{id}`): ex. `60/min` por IP (ou `60/min` busca e `120/min` detalhe);
  - `jobs-manage-write` (`POST`/`PUT`/`PATCH`/`DELETE` e transições em `/api/organizations/{orgId}/jobs/**`): ex. `60/min` por usuário + `180/min` por IP;
  - `jobs-manage-read` (`GET` em `/api/organizations/{orgId}/jobs/**`): ex. `120/min` por usuário + `360/min` por IP;
  - `candidate-favorites-write` (`PUT`/`DELETE /api/candidates/me/favorites/{jobId}`): ex. `60/min` por usuário + `180/min` por IP.
- Adicionar teto razoável de vagas por organização (ex.: máx. 200 vagas não-arquivadas ou 500 vagas totais por organização, validado sob `SELECT ... FOR UPDATE` na linha da `Organization` durante `POST /jobs`, retornando `409`), documentando em `docs/API_CONTRACTS.md`.

**Teste de regressão:**
- Exceder `jobs-public-search` misturando `/api/jobs`, `/api/jobs/` e `/API/JOBS` → `429 application/problem+json` com header `Retry-After` (sem bypass por barra final ou caixa).
- Exceder `jobs-manage-write` e `candidate-favorites-write` (inclusive variando usuários no mesmo IP até o teto encadeado) → `429 application/problem+json` com `Retry-After`.
- Tentar criar vaga acima do teto por organização (inclusive em corrida concorrente) → `409`.

---

### I7 — Risco de omissão de autorização imperativa em rotas de gestão, postura de `PlatformAdmin` e higiene de auditoria/logs/erros (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:18,27,31-32`) e contexto (`src/TalentFlow.Api/Program.cs:186-206`, `src/TalentFlow.Api/Authorization/OrganizationAuthorization.cs`):**
> `docs/M3_SPEC.md:18`: `Rotas de gestão: /api/organizations/{orgId}/jobs... com as policies existentes (OrganizationMember/OrganizationAdmin; org ativa; routeOrgId == tenant); 404 para recurso de outra org.`
> `docs/M3_SPEC.md:27`: `AuditEvent para criar/publicar/pausar/encerrar/arquivar. Sem PII; texto da vaga não vai para logs.`
> `Program.cs:188-189`: `if (context.User.Identity?.IsAuthenticated == true && context.Request.Path.StartsWithSegments("/api/organizations") && context.Request.Headers.TryGetValue("X-Organization-Id", out var rawOrg))`

**Impacto:**
1. **Risco de falha por omissão em ~12+ actions de gestão:** o middleware de tenant (`Program.cs:188`) só bloqueia se o header `X-Organization-Id` estiver presente; quando o header é omitido, a proteção depende de **cada action** lembrar de chamar `IAuthorizationService.AuthorizeAsync(User, orgId, ...)` e retornar `NotFound()` em caso de falha. Com muitas rotas novas em M3 (CRUD de vagas, CRUD de requisitos, publicar, pausar, encerrar, arquivar, histórico), esquecer a checagem em uma única action — ou retornar `403` em vez de `404` para usuário de outra org — resulta em BOLA ou enumeração cross-tenant.
2. **Papel `PlatformAdmin` não mencionado na spec:** embora M1 e M2 documentem que `PlatformAdmin` não tem bypass implícito de tenant nem acesso a rotas `Candidate`, a ausência dessa regra explícita na spec M3 pode levar a suposição errada de acesso administrativo em vagas de organizações ou em favoritos.
3. **Cobertura de auditoria e vazamento em logs/Problem Details:**
   - A linha 27 não inclui `AuditEvent` para edição de vaga `Published` (operação sensível que altera vaga pública visível a candidatos) nem para remoção/exclusão (se mantida).
   - Embora a linha 27 proíba texto da vaga em logs, também é necessário proibir logar `JobRequirement.Text`, `JobStatusHistory.Reason` e especialmente o parâmetro de busca anônimo `q` (usuários frequentemente digitam nomes próprios/e-mails ou payloads de *log injection* em barras de busca).
   - Erros de banco (`DbUpdateException`, `PostgresException` de `tsquery`/constraints) não podem vazar mensagem interna em `ProblemDetails.Detail`.

**Correção sugerida:**
- Centralizar a validação de tenant/autorização das rotas `/api/organizations/{orgId}/jobs/**` em um filtro/atributo reutilizável (ou método obrigatório verificado em todas as actions) que exija `X-Organization-Id == orgId`, org ativa e `OrganizationMember` (ou `OrganizationAdmin` para arquivar), retornando sempre `404` para não-membros/outra org/org desativada.
- Declarar explicitamente na spec: `PlatformAdmin` não possui bypass implícito em `/api/organizations/{orgId}/jobs/**` (`404` se não for membro ativo da org) e recebe `403` em `/api/candidates/me/favorites/**`.
- Incluir `AuditEvent` para `job.updated` (ao menos em vaga `Published`, idealmente em qualquer edição relevante) mantendo estritamente `ActorUserId`, `OrganizationId`, `Action`, `TargetType`, `TargetId`, `Ip` — nunca `Title`, `Description`, `Requirement.Text`, `Reason`, salários ou `q`.
- Garantir tratamento explícito de erros sem repassar `ex.Message` para `ProblemDetails` ou logs de alto volume.

**Teste de regressão:**
- Chamar **todas** as rotas de `/api/organizations/{orgId}/jobs/**` (1) sem `X-Organization-Id`, (2) com `X-Organization-Id` diferente de `orgId`, (3) com `X-Organization-Id` de org alheia, (4) como `Candidate` sem membership, (5) como `PlatformAdmin` sem membership e (6) com org desativada → `404` uniforme em todos os casos.
- Verificar que `AuditEvent` é criado para `create`, `publish`, `pause`, `close`, `archive` e `update` em vaga publicada, contendo apenas IDs/ação/IP e zero texto da vaga ou `Reason`.

---

## OPTIONAL

### O1 — Exposição de `OrganizationId` no DTO público e comportamento do filtro por organização (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:19,33`):**
> `retorna DTO público (sem CreatedByUserId, sem rascunhos, sem organização inativa, salário só se ShowSalary)`

**Impacto:**
- Expor `OrganizationId` (GUID interno de tenant) no DTO público ou aceitar filtro por `organizationId` não quebra o isolamento por si só (pois M1 exige membership ativa e retorna `404`), mas aumenta a superfície de reconhecimento de GUIDs de tenants. Além disso, se a busca pública suportar filtro por `organizationSlug` ou `organizationId`, retornar `404` quando a org estiver inativa permitiria enumerar organizações desativadas.

**Correção sugerida:**
- Preferir expor `organizationName` e `organizationSlug` no DTO público (omitindo `organizationId` se não for estritamente necessário no cliente M3/M4).
- Caso a busca pública suporte filtro por `organizationSlug` (ou `organizationId`), retornar lista vazia `200 { items: [], totalCount: 0 }` tanto para organização inexistente quanto para organização inativa (nunca `404`).

**Teste de regressão:**
- Se houver filtro por organização na busca pública: filtrar por slug/id de organização desativada vs inexistente retorna respostas `200` idênticas com lista vazia.

---

### O2 — Limitações de rate limit em memória, `ForwardedHeaders` e scraping em endpoints públicos (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:19`) e contexto (`docs/SECURITY.md:21,56`, `src/TalentFlow.Api/Program.cs:218`):**
> `docs/M3_SPEC.md:19`: `Busca pública (GET /api/jobs, GET /api/jobs/{id}): anônima de propósito ... rate limit por IP`
> `Program.cs:218`: `httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"`

**Impacto:**
- Por serem endpoints anônimos por design, a busca e o detalhe de vagas são naturalmente alvo de scraping automatizado. Como o rate limiter atual é em memória de instância única e lê `RemoteIpAddress` diretamente (sem `ForwardedHeaders` configurado para proxy reverso confiável), em ambiente atrás de reverse proxy/load balancer todos os visitantes compartilhariam o mesmo IP do proxy — ou múltiplos IPs distribuídos contornariam o limite.

**Correção sugerida:**
- Registrar explicitamente em `docs/SECURITY.md` (seção M3) os limites residuais aceitos até M8/produção: rate limit em memória para instância única, pré-requisito de configurar `ForwardedHeaders` com `KnownProxies`/`KnownNetworks` restritos antes de deploy atrás de proxy reverso, e que scraping de vagas intencionalmente públicas é mitigado (throttling + teto de paginação), não eliminado.

**Teste de regressão:**
- Verificar que enviar header forjado `X-Forwarded-For` no estado atual não contorna o rate limit por IP (`RemoteIpAddress` permanece respeitado até configuração explícita de proxies confiáveis).

---

### O3 — Paginação e limites na listagem interna de vagas e no histórico de estados (`JobStatusHistory`) (RISCO)

**Trecho da spec (`docs/M3_SPEC.md:9,18-19`):**
> Linha 9: `` `JobStatusHistory` (JobId, From, To, ByUserId, At, Reason?) — preserva histórico. ``
> Linha 19: `Paginação com teto (pageSize ≤ 50)` (mencionada apenas para busca pública).

**Impacto:**
- A listagem interna (`GET /api/organizations/{orgId}/jobs`) e a consulta de histórico (`GET /api/organizations/{orgId}/jobs/{id}/history`) sem paginação ou teto de itens podem retornar payloads grandes em organizações com muitas vagas ou dezenas de transições `Published ↔ Paused`. Além disso, expor e-mail ou nome pessoal no histórico sem necessidade aumenta exposição de dados internos.

**Correção sugerida:**
- Aplicar a mesma paginação com teto (`pageSize ≤ 50`, `page` limitado) em `GET /api/organizations/{orgId}/jobs` (e paginação ou teto razoável no histórico de estados).
- No DTO de `JobStatusHistory`, retornar apenas `{ id, from, to, byUserId, at, reason }` (sem PII de conta como e-mail).

**Teste de regressão:**
- `GET /api/organizations/{orgId}/jobs?pageSize=51` → `400`; `GET /api/organizations/{orgId}/jobs/{id}/history` retorna lista ordenada cronologicamente sem campos de PII (`email`, etc.).
