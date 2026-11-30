# M3 — Revisão de código de segurança

**Escopo:** revisão independente somente leitura do working tree do M3 (`src/TalentFlow.Domain/Jobs/Job.cs`, `src/TalentFlow.Domain/Jobs/JobRules.cs`, `src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs`, `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs`, `src/TalentFlow.Infrastructure/Migrations/20261130152938_AddJobsM3.cs`, `src/TalentFlow.Api/Controllers/JobsController.cs`, `src/TalentFlow.Api/Controllers/PublicJobsController.cs`, `src/TalentFlow.Api/Controllers/FavoritesController.cs`, `src/TalentFlow.Api/Controllers/JobApiSupport.cs`, `src/TalentFlow.Api/Authorization/OrganizationRoutePolicies.cs`, `src/TalentFlow.Api/Program.cs`, `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs`, `docs/SECURITY.md` e `docs/API_CONTRACTS.md`) contra `docs/M3_SPEC.md` (incluindo *Decisões pós-revisão*) e `docs/security/M3_DESIGN_REVIEW.md`. Nenhum arquivo em `src/` ou `tests/` foi alterado; `dotnet build/test` não foi executado.

> **Estado das correções de QA já presentes no working tree:** os dois achados abertos pela suíte adversarial (`M3-ADV-001` e `M3-ADV-002`) já constam corrigidos no código inspecionado — `PublicJobsController.cs:48-51` agora rejeita `salaryMin > MaxSalary`, `salaryMax > MaxSalary` e `salaryMin > salaryMax` com `400`, e `Program.cs:192-198` + `PublicJobsController.cs:25,98` garantem `Cache-Control: no-store` em qualquer resposta não-200 ou autenticada sob `/api/jobs`.

## Resumo por severidade

- **BLOCKER:** 0
- **IMPORTANT:** 3 — (I1) sobrescrita de `Vary: Origin` do CORS em `PublicJobsController.ApplyPublicCache` (risco de envenenamento de cache compartilhado); (I2) middleware de 404 para rotas não casadas em `/api/jobs` executando antes de `UseRateLimiter()` e `UseAuthentication()` (superfície anônima sem rate limit e interceptação de subrotas futuras); (I3) `Job.Touch(now)` não garante avanço de `xmin` (`RowVersion`) quando mutações de requisitos ocorrem no mesmo tick de relógio (preservando `ETag`/`If-Match` antigo).
- **OPTIONAL:** 6 — (O1) `SensitiveAttributeRules`: `FormD` vs `FormKD`, caracteres invisíveis `UnicodeCategory.Format` e `Job.Title` fora da checagem; (O2) custo de `COUNT(*)` + `ILIKE '%...%'` duplo sem índice textual e `CommandTimeout` ausente em `GetAsync`/`FavoritesAsync`; (O3) `FavoritesController.Add` captura qualquer `DbUpdateException` como `204`; (O4) microjanela TOCTOU entre `ActorAllowedAsync` e `CommitAsync` e ausência de FK de `OrganizationId` em tabelas filhas; (O5) divergências pontuais em `docs/SECURITY.md` e `docs/API_CONTRACTS.md`; (O6) consumo duplo de permissões no `GlobalLimiter` encadeado quando um usuário estoura seu limite pessoal.

---

## Pontos verificados sem achado bloqueante

1. **Porta única de leitura pública (`PublicJobQueries`):** `LayerDependencyTests.cs:69-73` restringe `IgnoreQueryFilters` apenas a `MembershipQueries.cs` e `PublicJobQueries.cs`. Todos os 4 métodos de `PublicJobQueries.cs` (`SearchAsync`, `GetAsync`, `IsPublicAsync`, `FavoritesAsync`) passam pelo predicado central `PublicJobs(now)` (`PublicJobQueries.cs:95-99`: `AsNoTracking()` + join `Organizations` com `org.IsActive && job.Status == JobStatus.Published && (job.ClosesAt == null || job.ClosesAt > now)`). `GetAsync` (`PublicJobQueries.cs:74-77`) só consulta `JobRequirements` após a vaga passar por `PublicJobs(now)`.
2. **Escape de `ILIKE`, ordenação e paginação:** `PublicJobQueries.EscapeLike` (`PublicJobQueries.cs:108`) escapa `\` antes de `%` e `_` e usa `EF.Functions.ILike(..., pattern, "\\")` 100% parametrizado; `sort` está restrito a `("publishedAt" or "title")` e `dir` a `("asc" or "desc")` (`PublicJobsController.cs:52-55`); `pageSize ≤ 50`, `(long)page * pageSize ≤ 1000`, `q/location ≤ 100`, `organizationSlug ≤ 80` e rejeição de caracteres de controle incluindo `\0` (`PublicJobsController.cs:40-45,103-108`).
3. **Policies declarativas, 404 uniforme e `ValidateTenantWrites`:** `JobsController.cs:18,166` protege todas as rotas declarativamente com `OrganizationRouteMember` (e `OrganizationRouteAdmin` em `Archive`); `OrganizationNotFoundResultHandler` (`OrganizationRoutePolicies.cs:41-65`) mapeia qualquer recusa (não-membro, outra org, header ausente/divergente, org inativa, `Recruiter` tentando arquivar) para o mesmo `404 application/problem+json` antes de model binding e `RequireIfMatch` (`401` preservado para anônimos). `Job`, `JobRequirement` e `JobStatusHistory` implementam `ITenantEntity` (`Job.cs:4,98,126`) sob filtro global fail-closed e `ValidateTenantWrites` (`ApplicationDbContext.cs:226-278`). Mutações de requisitos filtram por `(r.Id == reqId && r.JobId == id && r.OrganizationId == orgId)` (`JobsController.cs:233,260`). Não existe `DELETE` de vaga.
4. **Máquina de estados, locks e teto de 200 vagas:** `JobStateMachine` (`JobRules.cs:23-36`) centraliza todas as transições no Domain (`Archived` terminal). `Create` bloqueia `Organizations ... WHERE IsActive = TRUE FOR UPDATE` antes de contar vagas não arquivadas (`JobsController.cs:93-97`), serializando o teto de 200 sob concorrência. Edição, transições e requisitos bloqueiam a linha de `Jobs` com `SELECT *, xmin ... FOR UPDATE` (`JobsController.cs:278-279`), rechecam org ativa e membership ativa dentro da transação (`JobsController.cs:282-288`) e gravam `JobStatusHistory` + `AuditEvent` na mesma transação (`JobsController.cs:183-188`).
5. **DTO público, `ShowSalary` e uniformidade de timing:** `PublicJobsController.cs:20-30,102-114` usa records explícitos sem `OrganizationId`, `CreatedByUserId`, `Status`, `RowVersion`/`ETag`, datas internas ou histórico. Filtros salariais exigem `x.Job.ShowSalary` (`PublicJobQueries.cs:53-54`), não há ordenação por salário, e `ShowSalary = false` projeta `salary: null`. `GetAsync` executa a mesma consulta única retornando `null` para qualquer vaga não pública ou inexistente (sem oráculo de contagem de queries/timing).
6. **Favoritos:** `FavoritesController.cs:13-66` herda `CandidateControllerBase` (`[Authorize(Roles = "Candidate")]`, `PlatformAdmin` recebe `403`), resolve ownership só por `sub`, serializa o teto de 200 sob `SELECT * FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE` (`line 33`), garante idempotência antes da checagem do teto (`lines 36-42`), valida `IsPublicAsync` (`line 35` → `404`), oculta completamente dados de vagas que deixaram de ser públicas (`lines 22-24`) e conta com índice único `(CandidateUserId, JobId)` (`ApplicationDbContext.cs:222`).
7. **ReDoS na heurística de termos sensíveis:** `SensitiveAttributeRules.Pattern` (`JobRules.cs:85-110`) é uma alternância plana de literais com quantificadores simples (`\s+`, `[oa]`, `u?`), sem quantificadores aninhados, com `RegexOptions.Compiled` e timeout explícito de `200 ms`, sobre entradas limitadas a `10 000` / `300` caracteres — sem vulnerabilidade de ReDoS.
8. **Auditoria, logs e migration:** `JobsController.Audit` (`lines 302-303`) grava apenas ator, organização, ação, `"Job"`, `jobId` e IP (sem PII nem texto da vaga); nenhum controller/query de M3 loga texto de vaga ou parâmetro `q`; erros de banco são mapeados para `412`/`409` genéricos (`JobsController.cs:306-311`). A migration `20261130152938_AddJobsM3.cs` cria todas as FKs contratadas em B1 (`Restrict`/`Cascade`), `xmin` como `xid rowVersion`, limites `varchar`/`numeric(14,2)`, índices e `Down()` em ordem reversa segura.

---

## IMPORTANT

### I1 — `PublicJobsController.ApplyPublicCache` sobrescreve `Vary: Origin` do CORS com `Vary: Authorization` em respostas `Cache-Control: public, max-age=30`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:173-176,204` (`UseCors("configured-origins")` executa antes dos controllers e define `Access-Control-Allow-Origin` + `Vary: Origin` em respostas cross-origin).
- `src/TalentFlow.Api/Controllers/PublicJobsController.cs:95-101`:
  ```csharp
  HttpContext.Items[PublicCacheKey] = true;
  Response.Headers.Vary = "Authorization";
  Response.Headers.CacheControl = Request.Headers.ContainsKey("Authorization") ? "no-store" : "public, max-age=30";
  ```

**Impacto:**
- `Response.Headers.Vary = "Authorization"` **sobrescreve** o header `Vary` já preenchido pelo middleware de CORS (`Vary: Origin`).
- Com `Cache-Control: public, max-age=30` e mais de uma origem em `Cors:AllowedOrigins` atrás de CDN/proxy reverso com cache, uma resposta `200` anônima gerada para `Origin: https://app-a.example` (contendo `Access-Control-Allow-Origin: https://app-a.example`) será armazenada sem `Vary: Origin` e servida para `Origin: https://app-b.example` (ou sem headers CORS para origens válidas), caracterizando *CORS cache poisoning* / quebra de CORS em cache compartilhado.

**Correção sugerida:**
- Substituir `Response.Headers.Vary = "Authorization";` por acréscimo preservando valores existentes (ex.: `if (!Response.Headers.Vary.Any(v => v is not null && v.Contains("Authorization", StringComparison.OrdinalIgnoreCase))) Response.Headers.Append("Vary", "Authorization");`).

**Teste de regressão:**
- Configurar `Cors:AllowedOrigins` com duas origens válidas (`https://a.example`, `https://b.example`), enviar `GET /api/jobs` anônimo com header `Origin: https://a.example` → resposta `200` deve conter `Cache-Control: public, max-age=30`, `Access-Control-Allow-Origin: https://a.example` e **ambos** `Origin` e `Authorization` no header `Vary`.

---

### I2 — Middleware de 404 para caminhos não casados em `/api/jobs` executa antes de `UseRateLimiter()` e `UseAuthentication()`, criando superfície anônima sem rate limit e interceptando subrotas futuras

**Evidência:**
- `src/TalentFlow.Api/Program.cs:207-217`:
  ```csharp
  app.Use(async (context, next) =>
  {
      if (context.GetEndpoint() is null && context.Request.Path.StartsWithSegments("/api/jobs"))
      {
          await WriteTenantNotFoundAsync(context);
          return;
      }
      await next();
  });
  app.UseAuthentication();
  app.UseRateLimiter();
  ```

**Impacto:**
1. **Bypass completo do rate limiting em superfície anônima:** qualquer flood de requisições anônimas em `/api/jobs/not-a-guid`, `/api/jobs/qualquer/coisa` ou `POST /api/jobs/x` aciona `WriteTenantNotFoundAsync` (`IProblemDetailsService` + serialização JSON) **antes** de `UseRateLimiter()`, permitindo volume ilimitado sem `429`.
2. **Desalinhamento com a política fail-closed e risco para M4+:** `docs/SECURITY.md:62` afirma que fora da allowlist *"Everything else keeps the authenticated fallback policy"*, porém o middleware captura qualquer caminho não casado com prefixo `/api/jobs` antes de `UseAuthentication()`. Em M4 (ex.: rotas autenticadas `/api/jobs/{id}/apply`), qualquer ID malformado ou subrota incorreta retornará `404` sem exigir autenticação nem aplicar rate limit (além de expor discrepância hoje entre `POST /api/jobs` → `401` e `POST /api/jobs/x` → `404`).

**Correção sugerida:**
- Remover o middleware genérico antes de `UseAuthentication()`/`UseRateLimiter()` e tratar IDs malformados dentro do endpoint já limitado por taxa (ex.: `GET /api/jobs/{id}` em `PublicJobsController.Detail` recebendo `string id` com `[EnableRateLimiting("job-public-detail")]` e retornando o mesmo `404` quando `!Guid.TryParse(id, out var parsed)`). Assim: (a) `/api/jobs/not-a-guid` fica sujeito ao rate limit `job-public-detail` (120/min IP) e `no-store` via `OnStarting`; (b) subrotas/métodos inexistentes continuam protegidos pela fallback policy (`401`).

**Teste de regressão:**
- Enviar >120 `GET /api/jobs/not-a-guid` em 1 minuto → após 120×`404` (`no-store`), retorna `429 application/problem+json` com `Retry-After` e `Cache-Control: no-store`.
- Enviar `POST /api/jobs/anything` sem token → retorna `401` (não `404` anônimo sem limite).

---

### I3 — `Job.Touch(now)` não garante incremento de `xmin` (`RowVersion`) quando mutações de requisitos ocorrem no mesmo tick do relógio

**Evidência:**
- `src/TalentFlow.Domain/Jobs/Job.cs:89`:
  ```csharp
  public void Touch(DateTimeOffset now) => UpdatedAt = now;
  ```
- `src/TalentFlow.Api/Controllers/JobsController.cs:217,244,267` (`AddRequirement`, `UpdateRequirement`, `DeleteRequirement`): chamam `job.Touch(time.GetUtcNow())` e em seguida `SaveAsync(tx, ct)` sem forçar `IsModified = true` na entidade `Job` nem garantir `UpdatedAt` estritamente crescente.

**Impacto:**
- Quando uma criação/edição de vaga e uma mutação de requisito (ou duas mutações de requisito consecutivas) executam dentro do mesmo tick do relógio do SO (ou sob um `TimeProvider` fixo), `now == job.UpdatedAt`. O `ChangeTracker` do EF Core compara `OriginalValue == CurrentValue`, mantém a entrada de `Job` como `EntityState.Unchanged`, **não emite `UPDATE "Jobs"`**, não avança o `xmin` do PostgreSQL e devolve o **mesmo `ETag`** anterior.
- Consequência de integridade/concorrência: uma segunda requisição concorrente carregando o `If-Match` anterior à alteração de requisitos ainda casa `job.RowVersion == expected` e prossegue (ex.: `PUT /jobs/{id}` ou `POST /publish`) em vez de receber `412 Precondition Failed`, violando o contrato de concorrência otimista sobre requisitos (`docs/API_CONTRACTS.md:134`).

**Correção sugerida:**
- Em `Job.Touch(DateTimeOffset now)`, garantir avanço monotônico mínimo (`UpdatedAt = now > UpdatedAt ? now : UpdatedAt.AddTicks(1);`) **e/ou** marcar `db.Entry(job).Property(j => j.UpdatedAt).IsModified = true;` em `JobsController` após `Touch(...)` (e no `Update` quando o conteúdo repetido ainda deve avançar versão), assegurando `UPDATE "Jobs"` e novo `xmin` em toda mutação.

**Teste de regressão:**
- Com `FakeTimeProvider` congelado no mesmo instante `T`, criar vaga (`ETag` v1) → `POST /requirements` com `If-Match: v1` → validar que o `ETag` retornado v2 é diferente de v1 e que um `POST /publish` usando `If-Match: v1` recebe `412 Precondition Failed`.

---

## OPTIONAL

### O1 — `SensitiveAttributeRules`: `FormD` vs `FormKD`, caracteres invisíveis `UnicodeCategory.Format` e `Job.Title` fora da checagem (RISCO)

**Evidência:** `src/TalentFlow.Domain/Jobs/JobRules.cs:120-127`, `src/TalentFlow.Domain/Candidates/TextRules.cs:28-35,85`, `src/TalentFlow.Domain/Jobs/Job.cs:47,62,120`.

**Impacto:**
- `Fold()` aplica `NormalizationForm.FormD` (decomposição canônica) e remove apenas `NonSpacingMark`. Caracteres de compatibilidade como ASCII fullwidth (`ｉｄａｄｅ`) ou ligaturas (`ﬁ` em `deﬁciencia`) não são normalizados; além disso, caracteres invisíveis `UnicodeCategory.Format` (`U+200B` ZWSP, `U+200C`, `U+200D`, `U+00AD` soft hyphen) passam por `TextRules.Optional` (`char.IsControl` é `false` e `IsBidiControl` cobre apenas controles bidirecionais) e quebram o match da heurística (`"i\u200Bdade"`).
- `Job.UpdateStructure` (`Job.cs:47`) não chama `SensitiveAttributeRules.EnsureNone` em `Title`, permitindo termos discriminatórios no título (campo mais exposto na listagem pública) que seriam rejeitados em `Description` e `Requirement.Text`.
- (Nota sobre ReDoS: o padrão em `JobRules.cs:109-110` é seguro contra ReDoS; apenas `RegexMatchTimeoutException`, embora praticamente inalcançável, resultaria em `500` em vez de `400` se ocorresse.)

**Correção sugerida:**
- Alterar `Fold()` para usar `NormalizationForm.FormKD` e ignorar tanto `NonSpacingMark` quanto `UnicodeCategory.Format` (ou rejeitar caracteres `Format` invisíveis em `TextRules.Optional`), e aplicar `SensitiveAttributeRules.EnsureNone(Title, "title")` em `Job.UpdateStructure` (ou documentar em `docs/SECURITY.md` que `Title` não é filtrado).

**Teste de regressão:**
- Enviar requisito/descrição com `"i\u200Bdade máxima"` e `"ｉｄａｄｅ"` (e título com termo sensível, se incluído na regra) → `400` sem eco.

---

### O2 — Custo de busca pública (`COUNT(*)` + `ILIKE '%...%'` duplo sem índice textual) e `CommandTimeout` ausente em `GetAsync`/`FavoritesAsync` (RISCO)

**Evidência:** `src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs:31,37,42,56,64,69-93`, `src/TalentFlow.Infrastructure/Migrations/20261130152938_AddJobsM3.cs:156-175`.

**Impacto:**
- `SearchAsync` executa `COUNT(*)` (`line 56`) e `SELECT` paginado (`line 64`) aplicando `ILIKE '%term%'` em `Title` e `Description` (até 10 KB/linha) sem índice `pg_trgm` ou `tsvector`, dobrando o custo de varredura sob tráfego anônimo (mitigado hoje por `CommandTimeout(5s)`, teto de 100 chars, teto de profundidade 1000 e rate limit 60/min IP; limitação já registrada em `docs/SECURITY.md:84`).
- `GetAsync` e `FavoritesAsync` não aplicam `CommandTimeout` curto, e `SearchAsync` altera o `CommandTimeout` no `DbContext` compartilhado do escopo.

**Correção sugerida:**
- Em milestone futuro (antes de escala em produção), criar índice GIN (`pg_trgm` ou `tsvector` + `websearch_to_tsquery`) e índice parcial `WHERE "Status" = 'Published'`, e restaurar/aplicar `CommandTimeout` consistentemente nas consultas públicas.

**Teste de regressão:**
- Benchmark/teste de regressão com volume representativo de vagas garantindo uso de índice (`EXPLAIN`) e tempo de resposta abaixo do timeout quando o índice textual for adicionado.

---

### O3 — `FavoritesController.Add` captura qualquer `DbUpdateException` como sucesso `204` (RISCO)

**Evidência:** `src/TalentFlow.Api/Controllers/FavoritesController.cs:50-56`.

**Impacto:**
- O bloco `catch (DbUpdateException)` presume colisão do índice único `(CandidateUserId, JobId)` e retorna `204 NoContent`, mas qualquer outra `DbUpdateException` (violação de FK `23503`, erro de conexão/serialização) seria silenciada como operação bem-sucedida.

**Correção sugerida:**
- Tratar como sucesso idempotente `204` apenas `ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }`, retornando `409` Problem Details genérico nos demais casos.

**Teste de regressão:**
- Teste unitário/integração verificando que violação de índice único retorna `204` e outro `DbUpdateException` não retorna `2xx`.

---

### O4 — Microjanela TOCTOU pós-`ActorAllowedAsync` e integridade referencial de `OrganizationId` em tabelas filhas (RISCO)

**Evidência:** `src/TalentFlow.Api/Controllers/JobsController.cs:176-188,282-288`, `src/TalentFlow.Infrastructure/Migrations/20261130152938_AddJobsM3.cs:82-133`.

**Impacto:**
- `ActorAllowedAsync` lê `Organizations` e `Memberships` sem lock (`FOR SHARE`), deixando uma microjanela entre a rechecagem e o `CommitAsync` caso a organização seja desativada ou a membership removida no exato instante após `ActorAllowedAsync`.
- Na migration `AddJobsM3`, `JobRequirements.OrganizationId` e `JobStatusHistories.OrganizationId` possuem índice, mas não têm FK para `Organizations` nem FK composta `(JobId, OrganizationId) → Jobs(Id, OrganizationId)` (a coerência depende hoje da aplicação e de `ValidateTenantWrites`).

**Correção sugerida:**
- Em migration futura, considerar FK `OrganizationId → Organizations` (ou FK composta `(JobId, OrganizationId)` para garantir consistência de tenant também no nível do banco); caso deseje fechar a microjanela TOCTOU, usar `FOR SHARE` respeitando ordem global de lock (`Organization` → `Job`).

**Teste de regressão:**
- Teste de schema verificando rejeição por FK ao tentar inserir `JobRequirement`/`JobStatusHistory` com `OrganizationId` divergente do `Job` pai.

---

### O5 — Divergências pontuais em `docs/SECURITY.md` e `docs/API_CONTRACTS.md` em relação ao código real

**Evidência:**
- `docs/SECURITY.md:15` ainda afirma *"The sole `IgnoreQueryFilters` use is in `MembershipQueries`"* (contradizendo a linha 66, que inclui `PublicJobQueries`).
- `docs/SECURITY.md:62` cita apenas o teste estático `LayerDependencyTests.Anonymous_endpoints_are_allowlisted`, omite o middleware de 404 em `Program.cs:207-215` e não menciona a janela residual de até 30 s em caches compartilhados (`max-age=30`) após pausa/encerramento/desativação de org.
- `docs/API_CONTRACTS.md:150` documenta `salaryVisible` e `salaryMin`/`salaryMax`/`currency` no nível raiz do DTO público, enquanto `PublicJobsController.cs:20-23,110-113` retorna `salary: { min, max, currency }` (ou `null`) sem `salaryVisible`.
- `docs/M3_SPEC.md:49` menciona `ClosesAt (estender)` em `Published`, enquanto `Job.cs:63` aceita qualquer data futura ou `null` (inclusive encurtar um prazo futuro existente).

**Correção sugerida:**
- Atualizar `docs/SECURITY.md` e `docs/API_CONTRACTS.md` para refletir exatamente o comportamento implementado (inclusive referenciando o teste runtime `EndpointDataSource` de `AnonymousSurfaceAllowlistTests.cs`).

**Teste de regressão:**
- N/A (documentação; a allowlist real do DTO já está travada por `PublicSearchAndFavoritesAdversarialTests`).

---

### O6 — Consumo duplo de permissões no `GlobalLimiter` encadeado quando um usuário estoura seu limite pessoal (RISCO)

**Evidência:** `src/TalentFlow.Api/Program.cs:162-165,253-269` (`AddUserOrIpPolicy` + `PartitionedRateLimiter.CreateChained`).

**Impacto:**
- No `RateLimitingMiddleware` do ASP.NET Core, quando `GlobalLimiter` (teto por IP) aprova e o limitador de endpoint (teto por usuário) rejeita, tanto `AttemptAcquire` quanto o fallback `AcquireAsync` consomem 1 permissão do `GlobalLimiter` (2 permissões de IP por requisição já rejeitada por usuário). Um único usuário ruidoso atrás de NAT compartilhado pode exaurir o teto de IP (`360/min` em `job-write`, `180/min` em `favorites-write`) 2× mais rápido (risco de disponibilidade entre usuários do mesmo IP, sem enfraquecer o bloqueio).

**Correção sugerida:**
- Documentar o comportamento em `docs/SECURITY.md` ou encadear os dois limitadores (usuário + IP) dentro da própria política do endpoint em vez de dividir entre `GlobalLimiter` e endpoint limiter.

**Teste de regressão:**
- Verificar que requisições rejeitadas pelo teto por usuário não descontam mais de 1 permissão (ou 0) do teto agregado por IP.
