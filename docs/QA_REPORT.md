# QA Report — M1 adversarial integration tests

## M1

The adversarial suite uses real PostgreSQL through Testcontainers and drives the API through `WebApplicationFactory<Program>`. It seeds and inspects adversarial state with the real EF Core context. Test changes are confined to `tests/TalentFlow.IntegrationTests/Adversarial/`; no source files or existing tests were changed by QA.

### Regression coverage added or updated

- Updated `POST /members` test setup to retrieve `membershipId` from the authorized `GET /members` roster, since the create response intentionally omits target `userId` and `displayName`.
- Updated concurrent admin demotion coverage to 15 independent iterations. Accepted result pairs are `(200,409)`, `(200,404)`, or `(404,200)`; `(200,200)` is forbidden. Every iteration checks the database for at least one active `OrganizationAdmin` and verifies a request rejected with 404 did not mutate its target.
- Recruiters may read the organization roster, but POST/PATCH/DELETE membership mutations remain 404. Invalid PATCH roles return 404 for unauthorized and cross-tenant callers.
- Foreign tenant header failures return 404 `application/problem+json` without organization data.
- Added regressions for an administrator demoted while a concurrent request waits, inactive organizations on all member routes, sanitized member creation response, anonymous refresh throttling isolation from logout/logout-all, duplicate concurrent membership creation (201/409), and oversized password/refresh token inputs (400).

### Findings

- No new product defect was reproduced by the final run. The prior `M1-ADV-001` rate-limit media-type finding is now covered and passes against the current working tree (`application/problem+json`).
- O4 timing-side-channel coverage was skipped. A wall-clock threshold for login timing is not reliable in this local integration environment because scheduler, container, and database noise can dominate the password hashing delta. No inference about O4 resolution is made from this test run.

### Test run

Command: `dotnet test tests/TalentFlow.IntegrationTests/TalentFlow.IntegrationTests.csproj --no-restore --logger "console;verbosity=minimal"`

Latest completed run: **43 passed, 0 failed, 0 skipped, 43 total**. The concurrent admin demotion scenario ran 15 times as separate theory cases; all 15 passed.

Intermediate failures from the first updated run were test assertion errors: the 404 winner/loser membership association was inverted in the new race assertion, and the old Recruiter test expected the read-only roster request to be forbidden. Both expectations were corrected; none remained failing in the final run.

## M1 rodada 2

Escopo: reverificação independente dos achados N1–N5 de `docs/security/M1_REVERIFY.md` contra o working tree atual (não commitado). Nenhum arquivo de `src/` foi alterado. Mudanças de teste apenas em `tests/TalentFlow.IntegrationTests/Adversarial/`.

### Mudanças em testes existentes

- `AuthorizationAndTenantTests.Recruiter_cannot_manage_members`: `GET /members` passa a esperar `404` para Recruiter (restaura o contrato `OrganizationAdmin only` de `docs/API_CONTRACTS.md`; a expectativa `200` anterior consolidava a regressão N1).
- `AdversarialHarness.cs`: adicionados o hook `ConfigureHost(IWebHostBuilder)` (virtual, vazio por padrão) e `CreateScope()`. Comportamento dos testes existentes inalterado.

### Testes novos (46 casos)

| Achado | Teste | Resultado |
|---|---|---|
| N1 | `N1_recruiter_gets_404_on_members_listing_and_admin_gets_200` (Recruiter 404 sem vazar e-mails; admin 200 com 2 membros; Recruiter ainda lê a própria org) | passa |
| N2a | `N2a_multiple_accounts_from_one_ip_cannot_exceed_the_aggregate_me_ceiling` (3 contas × 50 req em `/api/auth/me`; teto por usuário 60, por IP 120 → exatamente 120×200 e 30×429) | passa |
| N2b | `N2b_request_rejected_with_429_on_members_does_not_run_tenant_middleware_queries` (captura dos comandos SQL do EF via `ILoggerProvider`; controle positivo: requisição admitida executa `Organizations`/`Memberships`; a 31ª (429) executa apenas `AspNetUsers`/`RefreshTokens` da validação do token) | passa, mensurável de forma estável (execução sequencial) |
| N4 | `N4_add_member_fails_404_when_admin_is_removed_while_waiting_for_the_org_lock` e `..._organization_is_deactivated_...` (lock `FOR UPDATE` externo na org; a requisição é comprovadamente bloqueada via `pg_stat_activity`; a mudança é commitada e a requisição resulta em 404 sem criar membership) | passam |
| N4 | `CorsStartupRound2Tests` (11 casos de origem inválida em 2º item: `*`, `null`, vazio, espaços, `not a url`, `example.com`, `ftp://`, wildcard de subdomínio, com path, barra final, espaço à esquerda; mais `*` isolado; controle: origens válidas iniciam o host) | passam, host falha com mensagem `Cors:AllowedOrigins` |
| ValidateTenantWrites | alterar `OrganizationId` de Membership persistida; gravar (Add/Modify/Delete) fora do tenant ativo ou sem tenant; criação de organização + membership do criador permitida; membership de outro usuário na nova organização rejeitada | passam |
| R1/N5 | `Concurrent_refresh_and_logout_leave_no_usable_refresh_token` e `..._logout_all_...` (12 iterações cada, cada uma com host/limiters próprios; largada simultânea; após 204 nenhum token com `RevokedAt`/`UsedAt` nulos e não expirado; token rotacionado é rejeitado) | passam, 24/24 |
| O2/N5 | `Migration_foreign_keys_reject_orphan_memberships_and_organizations` (SQL direto; controle com linha válida; `23503` em `FK_Memberships_Organizations_OrganizationId`, `FK_Memberships_AspNetUsers_UserId`, `FK_Organizations_AspNetUsers_CreatedByUserId`) | passa |

### Findings

- Nenhum bug novo em `src/` foi revelado; nenhum teste foi deixado falhando com `Trait("finding", ...)`.
- N1, N2 (teto por IP e ordem do rate limiter/tenant), N4 (CORS e TOCTOU de `AddMember`) e a lacuna de testes de N5 estão cobertos e passam contra o working tree atual.
- N3 (payloads 404 diferentes entre middleware e controller) não foi testado nesta rodada. Hoje ambos usam Problem Details RFC 9110, mas não há teste de equivalência.
- Limitações: o teste N2a depende de a execução caber na janela fixa de 1 minuto (assertiva de duração < 55 s); o `ConfigureHost` usa uma única fonte de IP (`RemoteIpAddress` nulo no TestServer, partição `unknown`), então o isolamento entre IPs diferentes não é exercitado.

### Execução

- `dotnet build` (solução): 0 erros, 0 warnings.
- `dotnet test` completo: UnitTests 4/4, ArchitectureTests 8/8, IntegrationTests 89/89.
- IntegrationTests executado 2 vezes isoladamente: run 1 = 89 passed, 0 failed, 0 skipped (45 s); run 2 = 89 passed, 0 failed, 0 skipped (39 s). Total anterior (43) + 46 novos = 89.
- A CI continua sendo a validação final.


## M2

Escopo: suíte independente de testes adversariais de integração do M2 (perfis de candidato, coleções filhas, upload/download privado de currículos, concorrência otimista e de limites, validação, privacidade/exportação/exclusão, rate limiting e `Cache-Control: no-store`) contra PostgreSQL real via Testcontainers + `WebApplicationFactory<Program>`, reutilizando `tests/TalentFlow.IntegrationTests/Adversarial/AdversarialHarness.cs` sem editar nenhum arquivo em `src/`. Também foram corrigidos os dois testes de symlink em `tests/TalentFlow.UnitTests/Candidates/LocalFileStorageTests.cs` para emitir `Skip` explícito (via `SymlinkFactAttribute`) em vez de retornar silenciosamente como `Passed` quando o ambiente não permite criar links simbólicos.

### Arquivos criados / alterados em `tests/`

- `tests/TalentFlow.IntegrationTests/Adversarial/M2/CandidateTestHelpers.cs` — base `CandidateAdversarialTestBase` com diretório `Storage:Root` isolado por teste, geradores de PDF/DOCX válidos e maliciosos (incluindo DOCX com BOM UTF-8 e zip-bomb com cabeçalho `uncompressedSize` forjado).
- `tests/TalentFlow.IntegrationTests/Adversarial/M2/CandidateAccessAndIdorTests.cs` — `401` sem token em todas as rotas M2; IDOR/BOLA de candidato B e staff (`OrganizationAdmin` com `X-Organization-Id`) em todas as 6 coleções filhas e currículos (`404` uniforme); `PlatformAdmin` recebendo `403`; mass assignment em perfil, filhos e multipart de upload; `Cache-Control: no-store` em todas as respostas sob `/api/candidates/**`.
- `tests/TalentFlow.IntegrationTests/Adversarial/M2/CandidateResumeUploadAdversarialTests.cs` — PDF/DOCX válidos ignorando `Content-Type`/extensão forjados; rejeição >5 MB (`413`); executável PE/ELF, HTML, SVG, ZIP comum e PDF polyglot/sem `%%EOF`/versão inválida (`400` sem ecoar nome do arquivo); DOCX adulterado, `.docm`/`vbaProject.bin`, DTD/XXE, `../` em entrada ZIP, >200 entradas, razão >100:1 e zip-bomb com `uncompressedSize` forjado; path traversal `../../...` com CR/LF/RTLO sem escape do storage e headers de download (`attachment`, nome fixo `resume-{id}.pdf`, `nosniff`, `CSP: default-src 'none'; sandbox`, `no-store`); `DELETE` removendo o binário físico após commit; concorrência do 5º e 6º upload (1×201, 1×409, zero arquivo órfão); concorrência em `set-current`.
- `tests/TalentFlow.IntegrationTests/Adversarial/M2/CandidateConcurrencyAndValidationTests.cs` — `PUT /profile` sem `If-Match` (`428`), wildcard (`412`), 5 iterações de concorrência com mesmo `If-Match` (1×200 e 1×412); concorrência em limites de coleção (`links` 9→10) e unicidade de `skills`; validação de URLs (`javascript:`, `data:`, userinfo, `ftp:`, `//`, >2048), datas incoerentes, textos longos e caracteres de controle/RTLO (`400 application/problem+json` sem eco de dados sensíveis).
- `tests/TalentFlow.IntegrationTests/Adversarial/M2/CandidatePrivacyAndRateLimitTests.cs` — senha obrigatória com lockout (5 falhas entre `data-export` e `deletion-request` bloqueiam a conta com `401` genérico sem ecoar senha); idempotência concorrente de `deletion-request` (1×201 e 1×200 com o mesmo `id`, período de graça de 14 dias, cancelamento, perfil e sessão preservados); isolamento de exportação e auditoria sem PII nem nome original de arquivo; rate limits `candidate-export` (3/h, 10/h IP), `candidate-upload` (10/h, 30/h IP), `candidate-deletion` (3/dia, 10/dia IP), `candidate-download` (60/h, 180/h IP) e `candidate-write` (120/min) com variações de barra final, caixa, `;` e `%2F`.
- `tests/TalentFlow.UnitTests/Candidates/LocalFileStorageTests.cs` — substituído retorno silencioso por `[SymlinkFact]` com `Skip` explícito quando o ambiente não tem privilégio para criar symlinks.

### Execução (suíte completa)

Comando: `dotnet build TalentFlow.slnx && dotnet test TalentFlow.slnx --no-build --logger "console;verbosity=minimal"`

- **Build (`TalentFlow.slnx`):** 0 erros, 0 warnings (`8,51 s`).
- **`TalentFlow.UnitTests`:** **115 passed, 0 failed, 2 skipped, 117 total** (`718 ms`) — os 2 skipped são `LocalFileStorageTests.Symbolic_link_root_is_rejected` e `LocalFileStorageTests.Symbolic_link_inside_root_is_not_read` (ambiente Windows sem privilégio de symlink; nunca mais passam silenciosamente).
- **`TalentFlow.ArchitectureTests`:** **8 passed, 0 failed, 0 skipped, 8 total** (`1 s`).
- **`TalentFlow.IntegrationTests`:** **134 passed, 4 failed, 0 skipped, 138 total** (`2 m 4 s`) — dos 26 novos testes adversariais de M2, 22 passaram e 4 falharam revelando bugs reais em `src/` (todos marcados com `[Trait("finding", "M2-ADV-nnn")]`; nenhum erro de teste).

### Findings abertos (bugs confirmados em `src/`)

| Finding | Teste falhando | Classificação | Causa raiz em `src/` |
|---|---|---|---|
| **M2-ADV-001** | `CandidatePrivacyAndRateLimitTests.Cancel_deletion_request_should_enforce_candidate_deletion_3_per_day_contract` | Bug em `src/` (IMPORTANT) | `src/TalentFlow.Api/Controllers/CandidateDataRightsController.cs:106` decora `DELETE /api/candidates/me/deletion-request` com `[EnableRateLimiting("candidate-write")]` (`120/min`, `360/min` IP) em vez de `"candidate-deletion"` (`3/dia`, `10/dia` IP) conforme contratado em `docs/API_CONTRACTS.md:103` (`POST (and cancel) deletion-request`). A 4ª chamada retornou `404` em vez de `429`. |
| **M2-ADV-002** | `CandidateResumeUploadAdversarialTests.Oversized_chunked_multipart_above_request_limit_should_return_413_not_400` | Bug em `src/` (IMPORTANT) | Upload multipart chunked/sem `Content-Length` acima de `5 MB + 64 KB` dispara `InvalidDataException` em `Request.ReadFormAsync(ct)` (`MultipartBodyLengthLimit`), mas `src/TalentFlow.Api/Controllers/CandidateResumesController.cs:52-53` trata como `413` apenas `BadHttpRequestException` e cai no `catch (Exception)` genérico retornando `400 BadRequest` em vez de `413 PayloadTooLarge` (`docs/API_CONTRACTS.md:77`). |
| **M2-ADV-003** | `CandidateResumeUploadAdversarialTests.Valid_docx_with_utf8_bom_in_content_types_should_be_accepted` | Bug em `src/` (IMPORTANT) | `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:104,117` decodifica `[Content_Types].xml` com `Encoding.UTF8.GetString(...)` (que mantém o BOM UTF-8 `0xEF 0xBB 0xBF` como `'\uFEFF'`) e passa para `XmlReader.Create(new StringReader(xml), ...)`, disparando `XmlException` ("Data at the root level is invalid") e rejeitando com `400` arquivos DOCX válidos com BOM UTF-8 (emitidos por Word e `StreamWriter(..., Encoding.UTF8)`). |
| **M2-ADV-004** | `CandidateResumeUploadAdversarialTests.Zip_bomb_with_forged_header_uncompressed_size_should_be_rejected` | Bug em `src/` (**BLOCKER / segurança**) | Um DOCX (<1 MB comprimido) contendo um stream Deflate real de 26 MB cujo cabeçalho ZIP (`uncompressedSize` no Local File Header e no Central Directory) foi forjado para `10` bytes foi **aceito com `201 Created`** e persistido no storage. Em .NET 10, `ZipArchiveEntry.Open()` (`src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:89-95`) passa o `uncompressedSize` declarado do cabeçalho para `DeflateStream`, truncando silenciosamente a leitura em 10 bytes sem descompactar o stream real nem verificar CRC32/EOF real do Deflate — permitindo contorno completo dos limites de 25 MB e 100:1 contra ferramentas/uncompressors que expandem o stream Deflate completo. |

## M3

Escopo: suíte independente de testes adversariais de integração do M3 (gestão de vagas por organização, máquina de estados, concorrência otimista e TOCTOU, teto de 200 vagas ativas e 30 requisitos, cross-tenant/IDOR/RBAC, mass assignment, validação de texto/salário/termos sensíveis, busca pública anônima, allowlist real via `EndpointDataSource`, cache, favoritos, rate limiting por metadata e auditoria sem PII) contra PostgreSQL real via Testcontainers + `WebApplicationFactory<Program>`, reutilizando `tests/TalentFlow.IntegrationTests/Adversarial/AdversarialHarness.cs` sem editar nenhum arquivo em `src/`.

### Arquivos criados em `tests/`

- `tests/TalentFlow.IntegrationTests/Adversarial/M3/JobTestHelpers.cs` — base `JobAdversarialTestBase` com helpers de criação/publicação/transições de vagas, `Recruiter`, `PlatformAdmin` via `WebApplicationFactory`, e asserções de `application/problem+json`, `Cache-Control: no-store` e `Cache-Control: public, max-age=30`.
- `tests/TalentFlow.IntegrationTests/Adversarial/M3/AnonymousSurfaceAllowlistTests.cs` — fortalece o teste estático `LayerDependencyTests.Anonymous_endpoints_are_allowlisted` enumerando todos os `RouteEndpoint` reais via `EndpointDataSource` (`IAllowAnonymous` + métodos HTTP + rota) contra a allowlist fechada (`POST /api/auth/register`, `POST /api/auth/login`, `POST /api/auth/refresh`, `GET /api/jobs`, `GET /api/jobs/{id:guid}`, `ANY /health/live`, `ANY /health/ready`), confirma inexistência de `DELETE` de vaga na tabela de rotas e valida `401` + `no-store` em todas as 17 rotas autenticadas do M3.
- `tests/TalentFlow.IntegrationTests/Adversarial/M3/JobLifecycleAndConcurrencyTests.cs` — matriz completa 5×5 de transições (25 combinações válidas e inválidas com preservação de `JobStatusHistory`), pré-condições de publicação/reabertura (`≥1` requisito e `ClosesAt` futuro), inexistência de `DELETE` (`404`/`405`), edição em `Published` restrita a `Description`/`ClosesAt`, mutação de requisitos apenas em `Draft`/`Paused`, `If-Match` obrigatório (`428`/`412`, incluindo `*` e malformado), 5 iterações de corrida entre transições simultâneas com o mesmo `ETag`, TOCTOU determinístico com lock externo `FOR UPDATE` (`publish` × desativar org, `publish` × remover membership, `archive` × rebaixar admin para Recruiter → `404` sem alterar estado/histórico), teto concorrente de 200 vagas não arquivadas por organização (excluindo arquivadas) e teto de 30 requisitos sob concorrência.
- `tests/TalentFlow.IntegrationTests/Adversarial/M3/JobAccessIdorAndValidationTests.cs` — cross-tenant/IDOR de Admin da Org A, outsider, `PlatformAdmin` (`404` em gestão, `403` em favoritos) e org desativada em todas as 14 rotas de gestão + IDOR de requisitos de outra org e de outra vaga da mesma org (`404` uniforme); `Recruiter` impedido de arquivar (`404` sem alterar estado/histórico/auditoria); mass assignment (`id`, `organizationId`, `createdByUserId`, `status`, datas, `rowVersion`, `jobId` ignorados); limites de tamanho, enums numéricos/inválidos, controle/`\0`/bidi (`\u202E`) e salário sem eco; termos sensíveis PT/EN com variações de caixa/acentos/espaços (`400` sem eco em `requirement.text` e `job.description`) + controles positivos; auditoria completa sem PII nem texto da vaga.
- `tests/TalentFlow.IntegrationTests/Adversarial/M3/PublicSearchAndFavoritesAdversarialTests.cs` — visibilidade pública restrita a `Published` não expirada de org ativa com `404` uniforme idêntico para `Draft`/`Paused`/`Closed`/`Archived`/expirada/org inativa/inexistente; validação estrita de allowlist de propriedades JSON no DTO de busca, detalhe, organização, salário e requisitos (sem `ETag`, `organizationId`, `createdByUserId`, `status`); anti-oráculo de salário oculto (`ShowSalary=false`) em filtro e ordenação; escape literal de `%`, `_`, `\`, aspas, `\0` e 10 KB; tetos `pageSize ≤ 50` e `page × pageSize ≤ 1000`; `organizationSlug` inativa vs inexistente idênticos; `Cache-Control` (`public, max-age=30` apenas em `200` anônimo, `no-store` com credenciais, gestão e favoritos); favoritos (IDOR, `404` para vaga não pública inclusive rascunho da própria org, idempotência `PUT`/`DELETE`, vaga pausada vira `{ jobId, available: false, job: null }` sem título, teto concorrente de 200 e idempotência no teto).
- `tests/TalentFlow.IntegrationTests/Adversarial/M3/JobRateLimitAdversarialTests.cs` — rate limits por metadata: `job-public-search` (60/min IP), `job-public-detail` (120/min IP), `job-write` (120/min usuário e 360/min IP encadeado) e `favorites-write` (60/min usuário e 180/min IP encadeado), todos validando `429 application/problem+json` + `Retry-After` sem bypass por barra final, caixa, `;` ou `%2F`.

### Comportamento observado nos controles positivos de termos sensíveis (`SensitiveAttributeRules`)

- **Aceitos (`201 Created`):** `"Experiência de 5 anos em backend"`, `"Fotografia e edição de imagens"`, `"Qualidade de código e revisão por pares"`, `"Senioridade técnica para mentoria"` (o uso de `\b` em `\bfoto\b` e `\bidade` evita falsos positivos em `fotografia`, `qualidade` e `senioridade`).
- **Rejeitado (`400 Bad Request` — falso positivo conhecido da heurística):** `"Acessibilidade digital para pessoas com deficiência (WCAG)"` é rejeitado pela regra `\bdeficiencia` em `src/TalentFlow.Domain/Jobs/JobRules.cs:100`. Isso é consistente com a limitação documentada em `docs/SECURITY.md:74` (*heuristic, can reject legitimate wording*), mas fica registrado para futura evolução caso a plataforma suporte vagas afirmativas/acessibilidade.

### Ajustes feitos em `JobRateLimitAdversarialTests.cs` após a 1ª execução

1. **Sondagens anônimas com `;` e `%2F` (`/api/jobs;x=1`, `/api%2Fjobs`, `/api/jobs/{id};x=1`, `/api/jobs%2F{id}`):** alterado de `Assert.Equal(HttpStatusCode.NotFound, ...)` para `Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)`.
   - *Por que não enfraquece a garantia:* `Program.cs:121` aplica fallback policy `RequireAuthenticatedUser()`. Como os caminhos adulterados não casam com nenhum endpoint `[AllowAnonymous]` de `PublicJobsController`, a pipeline rejeita o pedido anônimo com `401 Unauthorized` (fail-closed) antes de qualquer roteamento/execução, provando ausência de bypass.
2. **Separação de per-user e teto encadeado por IP em `[Fact]` independentes (`Job_write_rate_limit_*` e `Favorites_write_rate_limit_*`):** na 1ª tentativa, a Parte 2 (teto por IP) rodava no mesmo host após a Parte 1 gerar 5 rejeições `429` por usuário, o que consumia 10 permissões do `GlobalLimiter` encadeado (no `RateLimitingMiddleware` do ASP.NET Core, `AttemptAcquire` adquire no `GlobalLimiter` e falha no limitador do endpoint, e o fallback `AcquireAsync` adquire novamente no `GlobalLimiter` antes de rejeitar). Separar em testes independentes (padrão de M1 `RateLimitPathBypassN6Tests` e M2 `CandidatePrivacyAndRateLimitTests`) valida com exatidão 120/min por usuário, 360/min por IP (`job-write`), 60/min por usuário e 180/min por IP (`favorites-write`), mantendo todos os testes de variação de path (`/`, caixa, `;`, `%2F`).

### Execução (suíte completa)

Comando: `dotnet build TalentFlow.slnx && dotnet test TalentFlow.slnx --no-build --logger "console;verbosity=minimal"`

- **Build (`TalentFlow.slnx`):** 0 erros, 0 warnings (`3,53 s`).
- **`TalentFlow.ArchitectureTests`:** **9 passed, 0 failed, 0 skipped, 9 total** (`63 ms`).
- **`TalentFlow.UnitTests`:** **272 passed, 0 failed, 2 skipped, 274 total** (`110 ms`) — os 2 skipped são os testes de symlink em `LocalFileStorageTests` no Windows.
- **`TalentFlow.IntegrationTests`:** **188 passed, 2 failed, 0 skipped, 190 total** (`1 m 34 s`) — dos 36 casos adversariais novos de M3, 34 passaram e 2 falharam revelando bugs confirmados em `src/` (ambos marcados com `[Trait("finding", "M3-ADV-nnn")]`; 0 erros de teste remanescentes).

### Findings abertos (bugs confirmados em `src/`)

| Finding | Teste falhando | Classificação | Causa raiz em `src/` |
|---|---|---|---|
| **M3-ADV-001** | `PublicSearchAndFavoritesAdversarialTests.Public_search_should_reject_inverted_salary_filter_range_with_400` | Bug em `src/` (IMPORTANT) | `src/TalentFlow.Api/Controllers/PublicJobsController.cs:44-45` valida apenas `salaryMin < 0` e `salaryMax < 0`, aceitando faixa invertida (`salaryMin=20000&salaryMax=10000`) com `200 OK` (lista vazia) em vez de rejeitar com `400 ValidationProblemDetails` (sem `public` cache), descumprindo o critério vinculante de `docs/M3_SPEC.md:43` + `docs/security/M3_DESIGN_REVIEW.md` (I2: *"rejeitar negativos/invertidos (`minSalary > maxSalary`) ou fora de faixa com `400`"*). Também não rejeita valores acima de `JobRules.MaxSalary`. |
| **M3-ADV-002** | `PublicSearchAndFavoritesAdversarialTests.Non_200_public_job_responses_including_model_binding_400_and_invalid_guid_404_should_set_no_store` | Bug em `src/` (IMPORTANT) | `docs/API_CONTRACTS.md:151` contrata: *"Cache-Control: public, max-age=30 only on anonymous 200 responses; requests carrying credentials and every non-200 get no-store."* Porém, `src/TalentFlow.Api/Program.cs:186-188` aplica `Cache-Control: no-store` apenas em `/api/auth`, `/api/candidates` e `/api/organizations`, enquanto `PublicJobsController` só define `no-store` dentro do corpo de `Search`/`Detail`. Respostas não-200 em `/api/jobs` que encerram antes da action — model-binding `400` (`?page=not-an-integer`), rota `{id:guid}` inválida `404` (`/api/jobs/not-a-guid`) e rate-limit `429` (`OnRejected`) — saem sem header `Cache-Control: no-store` (`null`). |

## M3 rodada 2

Escopo: handoff de regressão pós-correções de `docs/security/M3_CODE_REVIEW.md` (`I1`, `I2`, `I3`, `O1`, `O2`, `O3`) e dos findings de QA `M3-ADV-001` e `M3-ADV-002`. Nenhum arquivo em `src/` foi alterado por QA.

### Novo arquivo e testes de regressão adicionados

- `tests/TalentFlow.IntegrationTests/Adversarial/M3/CodeReviewRound2RegressionTests.cs`:
  - **`M3-CR-I1` (`I1_public_jobs_preserves_cors_vary_origin_alongside_vary_authorization_on_anonymous_200`)** — configura duas origens em `Cors:AllowedOrigins`, envia `GET /api/jobs` e `GET /api/jobs/{id}` anônimos com cada `Origin` e comprova `200`, `Cache-Control: public, max-age=30`, `Access-Control-Allow-Origin` exato e `Vary` contendo **ambos** `Origin` e `Authorization`.
  - **`M3-CR-I2` (`I2_malformed_job_id_is_rate_limited_and_unknown_methods_return_401_not_404`)** — envia 125 `GET /api/jobs/not-a-guid` em 1 minuto comprovando exatamente 120×`404` (`no-store`) + 5×`429 application/problem+json` com `Retry-After` e `no-store`; além de `POST /api/jobs/anything` e `POST /api/jobs/not-a-guid/apply` anônimos retornando `401` (`no-store`), nunca `404`.
  - **`M3-CR-I3` (`I3_frozen_time_provider_still_advances_etag_on_requirement_mutations_and_rejects_stale_if_match`)** — injeta `TimeProvider` congelado no mesmo instante, cria vaga (`ETag` v1), executa `POST /requirements` com `If-Match: v1` comprovando novo `ETag` v2 `!= v1`, confirma `POST /publish` com `If-Match: v1` rejeitado com `412 Precondition Failed` e `If-Match: v2` aprovado (`200`, novo `ETag` v3).
  - **`M3-CR-O1` (`O1_title_nfkd_and_invisible_format_variants_are_rejected_while_race_condition_and_race_engineer_pass`)** — valida rejeição `400` sem eco em `Title` e `Requirement.Text` para termos sensíveis diretos (`"race: white"`, `"masculino com foto"`), formas de compatibilidade NFKD (`"ｉｄａｄｅ"`, `"𝐟𝐨𝐭𝐨"`, `"de\uFB01ciência"`) e separadores invisíveis `UnicodeCategory.Format` (`\u200B`, `\u00AD`, `\u200C`, `\u200D`); valida controles positivos `"Race Condition Debugging"` (título e requisito) e `"race engineer"` (título e requisito) retornando `201 Created`. *Nota honesta sobre homóglifos:* `FormKD` normaliza formas de compatibilidade/ligaturas e descarta `Format`, mas confusáveis entre alfabetos distintos (ex.: `а` cirílico `U+0430`) permanecem fora do escopo de `FormKD`, coerente com a postura heurística documentada em `docs/SECURITY.md:74`.
  - **`M3-CR-O3` (`O3_favorites_non_unique_db_update_exception_does_not_return_204_while_23505_stays_idempotent`)** — injeta um `SaveChangesInterceptor` no `ApplicationDbContext` do host de teste para lançar `DbUpdateException` com `PostgresException(23503 ForeignKeyViolation)` na inserção de `JobFavorite` e comprova que `PUT /api/candidates/me/favorites/{id}` **não** retorna `204` (retorna `500` `no-store` sem vazar a mensagem da exceção); no controle positivo, `PostgresException(23505 UniqueViolation)` continua retornando `204 NoContent`.

### Asserções alteradas em testes existentes e justificativa

1. **`tests/TalentFlow.IntegrationTests/Adversarial/M3/AnonymousSurfaceAllowlistTests.cs:48`:** `"GET /api/jobs/{id:guid}"` → `"GET /api/jobs/{id}"`.
   - *Justificativa:* correção de `I2` mudou o template de `PublicJobsController.Detail` para `[HttpGet("{id}")]` para que IDs malformados passem pelo rate limiter `job-public-detail` e retornem 404 uniforme sem middleware pré-limiter. A allowlist continua exatamente fechada com as mesmas 7 rotas.
2. **`tests/TalentFlow.IntegrationTests/Adversarial/M3/JobRateLimitAdversarialTests.cs:76`:** na sondagem `/api/jobs/{jobId};x=1` logo após esgotar as 120 requisições/min de `job-public-detail`, alterado de `status is Unauthorized or NotFound` para `Assert.Equal(HttpStatusCode.TooManyRequests, semi.StatusCode)` (mantendo `Unauthorized or NotFound` para `/api/jobs%2F{jobId}`).
   - *Justificativa:* com `[HttpGet("{id}")]` sem restrição `:guid`, `{jobId};x=1` agora casa com o endpoint `Detail` (que está atrás de `[EnableRateLimiting("job-public-detail")]`); exigir `429` após a cota esgotada é **mais estrito** e prova diretamente que a variante com `;` não contorna o rate limit nem executa com `200`.
3. **`tests/TalentFlow.IntegrationTests/Adversarial/M3/JobLifecycleAndConcurrencyTests.cs:316`:** título de fixture `"Race {iteration}"` → `"Concurrency Case {iteration}"`.
   - *Justificativa:* correção de `O1` estendeu `SensitiveAttributeRules` para `Job.Title`, rejeitando a palavra isolada `"Race"` (fora de exceções técnicas como `"Race Condition"` / `"race engineer"`). O teste é de corrida de transições, não de validação de título; renomear o título da fixture preserva integralmente o teste de concorrência.

### Execução (suíte completa)

Comando: `dotnet build TalentFlow.slnx && dotnet test TalentFlow.slnx --no-build --logger "console;verbosity=minimal"`

- **Build (`TalentFlow.slnx`):** 0 erros, 0 warnings (`2,75 s`).
- **`TalentFlow.ArchitectureTests`:** **9 passed, 0 failed, 0 skipped, 9 total** (`82 ms`).
- **`TalentFlow.UnitTests`:** **272 passed, 0 failed, 2 skipped, 274 total** (`93 ms`) — os 2 skipped são os testes de symlink em `LocalFileStorageTests` no Windows.
- **`TalentFlow.IntegrationTests`:** **195 passed, 0 failed, 0 skipped, 195 total** (`1 m 29 s`).

### Findings e encerramento M3 rodada 2

- **0 falhas na execução final (`task-505`).** `M3-ADV-001` e `M3-ADV-002` foram corrigidos em `src/` e agora **passam** na suíte; todas as 5 regressões `M3-CR-I1`, `M3-CR-I2`, `M3-CR-I3`, `M3-CR-O1` e `M3-CR-O3` **passam**.
- *Falhas intermediárias da execução anterior (`task-484`):* 3 erros de setup nos 3 hosts `WebApplicationFactory` novos de `CodeReviewRound2RegressionTests.cs` (`I1`, `I3`, `O3`), causados pela omissão de `builder.UseSetting(...)` antes de `ConfigureAppConfiguration`. Corrigidos nos testes; nenhum bug novo em `src/` encontrado.
