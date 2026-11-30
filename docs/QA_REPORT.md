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
