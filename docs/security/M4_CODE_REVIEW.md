# M4 — Revisão de código de segurança

**Escopo:** revisão independente somente leitura do working tree do M4 (`src/TalentFlow.Domain/Applications/JobApplication.cs`, `src/TalentFlow.Domain/Applications/ApplicationSnapshot.cs`, `src/TalentFlow.Domain/Candidates/ResumeFile.cs`, `src/TalentFlow.Application/Candidates/IMalwareScanner.cs`, `src/TalentFlow.Infrastructure/Services/ApplicationService.cs`, `src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs`, `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs`, `src/TalentFlow.Infrastructure/Scanning/*`, `src/TalentFlow.Infrastructure/Storage/LocalFileStorage.cs`, `src/TalentFlow.Infrastructure/Services/AuthService.cs`, `src/TalentFlow.Infrastructure/Migrations/20261130165240_AddApplicationsM4.cs`, `src/TalentFlow.Api/Controllers/CandidateApplicationsController.cs`, `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs`, `src/TalentFlow.Api/Controllers/CandidateResumesController.cs`, `src/TalentFlow.Api/Controllers/JobsController.cs`, `src/TalentFlow.Api/Program.cs`, `docker-compose.yml`, `tests/TalentFlow.ArchitectureTests/LayerDependencyTests.cs`, `docs/SECURITY.md`, `docs/API_CONTRACTS.md` e `docs/DOMAIN_RULES.md`) contra `docs/M4_SPEC.md` (incluindo *Decisões pós-revisão*, vinculante) e `docs/security/M4_DESIGN_REVIEW.md`. Nenhum arquivo em `src/` ou `tests/` foi alterado; `dotnet build/test` não foi executado.

> **Estado dos achados de QA (`M4-ADV-001` a `M4-ADV-003`) no working tree atual:** os três defeitos abertos pela suíte adversarial em `docs/QA_REPORT.md` já constam corrigidos no código inspecionado — `JobApplication.RevealTo(ProfileVisibility)` (`JobApplication.cs:104-105`) e `RecruiterApplicationsController.Get` (`RecruiterApplicationsController.cs:86,93-94`) ocultam `Details` e `Contact` quando o perfil é `Private` ou a candidatura é `Withdrawn` (`M4-ADV-001`); `ApplicationService.ApplyAsync` (`ApplicationService.cs:54-58`) resolve replay exato da própria `Idempotency-Key` antes de exigir a vaga aberta (`M4-ADV-002`); e `ApplicationService.ApplyAsync` (`ApplicationService.cs:49`) serializa o teto de 30 candidaturas/24h por candidato (`M4-ADV-003`, porém introduzindo o ciclo de deadlock/contenção descrito em **I2**).

## Resumo por severidade

- **BLOCKER:** 0
- **IMPORTANT:** 5 — (**I1**) race condition entre `CandidateResumesController.Delete` e `ApplicationService.ApplyAsync` + `RetainUntil` prematuro em vaga aberta >12 meses permitem apagar fisicamente binário de currículo referenciado por candidatura ativa (violação de B2); (**I2**) ciclo de deadlock no PostgreSQL (`40P01`) entre `ApplicationService.ApplyAsync` (`AspNetUsers FOR UPDATE` → `Jobs FOR SHARE`) e `JobsController.TransitionAsync` (`Jobs FOR UPDATE` → FK `AspNetUsers FOR KEY SHARE`), além de bloqueio/starvation de `refresh`/`logout` do M1; (**I3**) `Scanner:Mode=Skipped` aceito fora de `Development`/`Testing` (ex.: `Staging` ou ambiente com nome distinto de `"Production"`), contradizendo `docs/SECURITY.md` e o padrão allowlist de `Program.cs`; (**I4**) parsing permissivo de resposta em `ClamAvScanner.ScanAsync` (`EndsWith("OK")`) e leitura de resposta truncada sem exigir terminador `\0`; (**I5**) `RecruiterApplicationsController.DownloadResume` lê stream do storage sem teto de bytes em `MemoryStream` com dupla alocação (~10–13 MB/download) e pula a conferência de `ScannedSha256` quando nulo.
- **OPTIONAL / RISCOS:** 6 — (**O1**) `JobApplication.CanShowContact` ainda exposto como propriedade `public` sem visibilidade; (**O2**) `CandidateApplicationQueries` mistura leituras do candidato com métodos privilegiados sem escopo do scanner; (**O3**) `ResumeScanService` sem índice parcial em `ResumeFiles(ScanStatus, UploadedAt)`, head-of-line blocking em exceção de I/O e retentativas fixas sem backoff (**RISCO**); (**O4**) `ApplicationEvent` imutável apenas via `ChangeTracker` (`ExecuteUpdate`/`ExecuteDelete` sem barreira no banco) e FKs ausentes em `OrganizationId` e `ApplicationEvents.ByUserId` (**RISCO**); (**O5**) inconsistências pontuais de contrato/validação (`429 daily_limit` sem `Retry-After`, sentinela `uint.MaxValue` em `If-Match`, `"+1"` em enum de `status`, janela 24h de `Idempotency-Key` com corpo divergente); (**O6**) divergências entre `docs/SECURITY.md`, `docs/API_CONTRACTS.md`, `docs/DOMAIN_RULES.md` e o código.

---

## Pontos verificados sem achado bloqueante

1. **Privacidade nas leituras do recrutador (`RecruiterApplicationsController`):** `List` (`RecruiterApplicationsController.cs:59-72`) projeta apenas `{ Id, Status, AppliedAt, WithdrawnAt, CoreSnapshot, ShareProfileDetails }` e extrai somente `fullName` e `headline` de `CoreSnapshot`. `Get` (`lines 84-96`) consulta apenas a flag `p.Visibility` (nunca conteúdo ao vivo do perfil), decide `Details` e `Contact` via `app.RevealTo(visibility)` e projeta eventos sem `ByUserId`. Nenhum endpoint de recrutador retorna `CandidateUserId`, e-mail ou telefone sem consentimento + `Active` + `VisibleToApplied`. `ApplicationSnapshotBuilder.Build` (`ApplicationSnapshot.cs:31-53`) gera todas as partes do snapshot no servidor e rejeita `shareProfileDetails=true` com perfil `Private` (`400`).
2. **Isolamento de `IgnoreQueryFilters` e `CandidateApplicationQueries`:** `LayerDependencyTests.cs:69-75` restringe `IgnoreQueryFilters` em `src/` exclusivamente a `MembershipQueries.cs`, `PublicJobQueries.cs` e `CandidateApplicationQueries.cs` (verificado por busca completa em `src/`). Todas as consultas de candidato em `CandidateApplicationQueries.cs` (`FindOwnAsync:36`, `CountSinceAsync:39`, `ListOwnAsync:44`, `GetOwnAsync:54-56`, `LockOwnAsync:62`) filtram explicitamente por `CandidateUserId == userId`. Em `GetRecruiterResumeAsync` (`lines 69-75`), `db.Applications` passa pelo filtro global de tenant (sem `IgnoreQueryFilters`) com predicado composto `(a.Id == applicationId && a.JobId == jobId)`, usando `IgnoreQueryFilters` apenas para ler o `ResumeFile` (potencialmente soft-deleted) pelo `app.ResumeFileId` já pertencente ao tenant.
3. **Cadeia `org → vaga → candidatura`, headers e auditoria no download do recrutador:** `RecruiterApplicationsController` usa `[Authorize(Policy = "OrganizationRouteMember")]` (`line 25`, recusa → `404` uniforme via `OrganizationNotFoundResultHandler`), valida `JobExistsAsync(jobId)` (`line 102`) e `(a.Id == id && a.JobId == jobId)` sob filtro de tenant (`line 103`), bloqueia não-`Clean` (e fora de `RetainUntil`) com `409 resume_not_available` sem bytes (`line 108`), lê o arquivo uma única vez em memória para conferir SHA-256 contra `app.ResumeSha256` e `resume.ScannedSha256` antes de servir os mesmos bytes (sem TOCTOU entre hash e envio), grava `AuditEvent("application.resume.downloaded")` antes de entregar a resposta (`lines 124-127`, falhando fechado em `500`), e define `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`, `X-Download-Options: noopen`, `Cache-Control: no-store` e `Content-Disposition: attachment` com nome fixo `resume-{id:N}.pdf|docx` (`lines 129-135`).
4. **Idempotência e unicidade:** índice único `(JobId, CandidateUserId)` (`AddApplicationsM4.cs:140-144`), índice único parcial `IX_Applications_Idempotency` em `(CandidateUserId, JobId, IdempotencyKey) WHERE "IdempotencyKey" IS NOT NULL` (`lines 133-138`), `BodyHash` SHA-256 sobre campos normalizados (`ApplicationService.cs:31-32`), captura exclusiva de `PostgresErrorCodes.UniqueViolation` (`23505`, `ApplicationService.cs:102`), validação de tamanho (≤64) e caracteres de controle sem eco (`lines 40-42`), e lookup `FindOwnAsync(userId, jobId)` impedindo colisão entre usuários ou vazamento de existência de vaga não pública.
5. **Autocandidatura, elegibilidade e quarentena de `Infected`:** `ApplicationService.cs:65-66` bloqueia qualquer `Membership` ativa na organização da vaga (`409 self_application`); `lines 74-79` exigem perfil com `FullName` e currículo atual `ScanStatus != ScanStatus.Infected`. `ResumeFile.ApplyScanResult(infected: true)` (`ResumeFile.cs:62-66`) limpa `IsCurrent`; `CandidateResumesController.Download:118` e `SetCurrent:157` retornam `404` para `Infected`; `RecruiterApplicationsController.DownloadResume:108` retorna `409`. Em `Production` sem scanner configurado, `ScannerRegistration.cs:41` registra `UnconfiguredScanner`, mantendo tudo `Pending` e bloqueando 100% dos downloads de recrutador (fail-closed).
6. **SSRF, timeout e `docker-compose.yml` do ClamAV:** host e porta em `ClamAvScanner` vêm exclusivamente de `Scanner:ClamAv:Host`/`Port` (`ScannerRegistration.cs:25-28`, nunca de entrada do usuário); `MaxContentBytes = 5 MB + 64 KB`, chunks de 64 KB, timeout total de 10 s cobrindo conexão/escrita/leitura (`ClamAvScanner.cs:14-15,25,33-34`), exceções de rede encapsuladas em `ScanOutcome.Error` sem detalhes. Em `docker-compose.yml:17-27`, `clamav` está sob `profiles: ["scan"]` e exposto apenas em `127.0.0.1:3310:3310`.
7. **Rate limits por metadata, `no-store` e superfície anônima:** todas as 5 políticas M4 (`application-apply` 30/h+90/h IP, `application-withdraw` 30/h+90/h IP, `application-read-candidate` 120/min+360/min IP, `application-read-recruiter` 120/min+360/min IP, `application-resume-download` 60/h+180/h IP) estão registradas em `Program.cs:169-176`, selecionadas por `EnableRateLimitingAttribute` (nunca por path) e executam antes do middleware de tenant (`Program.cs:216-218`). `Cache-Control: no-store` é aplicado centralmente em `Program.cs:197-209` para `/api/candidates`, `/api/organizations` e para todas as rotas sob `/api/jobs` exceto `200` anônimo marcado com `PublicCacheKey` (cobrindo `POST /api/jobs/{jobId}/applications`). `LayerDependencyTests.Anonymous_endpoints_are_allowlisted` (`lines 101-117`) mantém a superfície anônima fechada.
8. **Logs, auditoria e erros sem PII:** único log em M4 (`ResumeScanService.cs:28`) grava apenas mensagem estática sem nome de arquivo, conteúdo ou exceção; `AuditEvent` em `ApplicationService.cs:96,125` e `RecruiterApplicationsController.cs:124` registra apenas ator, organização, ação, tipo/id da entidade e IP; respostas de erro nunca ecoam carta de apresentação, snapshot, `Idempotency-Key` ou nomes de arquivo.
9. **Migration `AddApplicationsM4`:** `ResumeFiles.ScanStatus` tem `defaultValue: "Pending"` (`AddApplicationsM4.cs:27`), `Applications.xmin` usa `xid` rowVersion (`line 71`), FKs de `Applications` (`AspNetUsers`, `Jobs`, `ResumeFiles`) e `ApplicationEvents` (`Applications`) usam `ReferentialAction.Restrict`, e `Down()` remove tabelas/colunas em ordem reversa segura.

---

## IMPORTANT

### I1 — Race condition entre `CandidateResumesController.Delete` e `ApplicationService.ApplyAsync` + `RetainUntil` prematuro em vaga aberta permitem apagar fisicamente o binário de um currículo referenciado por candidatura ativa (violação de B2)

**Evidência:**
- `src/TalentFlow.Api/Controllers/CandidateResumesController.cs:134-146`:
  ```csharp
  await using var tx = await Db.Database.BeginTransactionAsync(ct);
  var profile = await LockProfileAsync(ct); // trava apenas CandidateProfiles
  ...
  resume.Delete(Time.GetUtcNow());
  await Db.SaveChangesAsync(ct);
  await tx.CommitAsync(ct);
  if (!await applicationQueries.IsResumeRetainedAsync(resume.Id, Time.GetUtcNow(), ct))
      await storage.DeleteAsync(key, CancellationToken.None);
  ```
- `src/TalentFlow.Infrastructure/Services/ApplicationService.cs:49,77-78,91-100`: `ApplyAsync` trava `AspNetUsers` (linha 49) e `Jobs` (linha 60), mas lê `ResumeFiles` com `AsNoTracking()` **sem lock** (linha 77) e só insere a linha de `Applications` referenciando `resume.Id` no `SaveChangesAsync()`/`CommitAsync()` (linhas 99–100).
- `src/TalentFlow.Infrastructure/Services/ApplicationService.cs:92,131-132`: ao criar a candidatura, `RetainUntil` é preenchido com `RetainFrom(now)` (`now + 12 meses`) em vez de `null` enquanto a vaga permanece aberta — apesar de `JobApplication.IsRetained` (`JobApplication.cs:87`) e `CandidateApplicationQueries.IsResumeRetainedAsync` (`CandidateApplicationQueries.cs:80`) já tratarem `RetainUntil == null` como retido.

**Impacto:**
1. **Corrida `Apply` × `Delete` (destruição imediata do binário referenciado):**
   - `T1` (`ApplyAsync`) lê `resume R1` (`IsCurrent = true, DeletedAt = null`) na linha 77.
   - `T2` (`DELETE /api/candidates/me/resumes/{R1}`) trava `CandidateProfiles` (não bloqueado por `T1`), grava `DeletedAt = now`, executa `CommitAsync()` (linha 143) e chama `IsResumeRetainedAsync(R1.Id)` (linha 145) — que retorna **`false`** porque `T1` ainda não commitou `Applications`.
   - `T1` insere `Applications(ResumeFileId = R1.Id)` (a FK `Restrict` permite porque `R1` sofreu apenas soft delete) e commita com **`201 Created`**.
   - `T2` executa `storage.DeleteAsync(key)` (linha 146) e **apaga o arquivo do disco**. A candidatura ativa fica órfã de binário (`DownloadResume` passa a retornar `404` na linha 113).
2. **Expiração prematura de `RetainUntil` em vaga aberta >12 meses:** se uma vaga ficar `Published`/`Paused` por mais de `Retention:ApplicationMonths` (padrão 12 meses) antes de ser encerrada/arquivada (`JobsController.cs:188-193`), `RetainUntil` expira com a vaga ainda aberta: `DownloadResume` passa a negar (`409`), `CandidateResumesController.Delete` vê `IsResumeRetainedAsync == false` e apaga o binário fisicamente, e o fechamento posterior da vaga recalcula `RetainUntil` apontando para um arquivo já destruído.
- Ambos violam a decisão vinculante **B2** de `docs/M4_SPEC.md:51` (*"`RetainUntil` = (fechamento/arquivamento da vaga) + 12 meses ... M4 deve garantir que NENHUM caminho apague o binário referenciado"*).

**Correção sugerida:**
1. Serializar `CandidateResumesController.Delete` com `ApplicationService.ApplyAsync` adquirindo o mesmo lock de candidato (ou travando `ResumeFiles ... WHERE Id = @id AND DeletedAt IS NULL FOR SHARE` em `ApplyAsync` e `ResumeFiles ... FOR UPDATE` em `Delete`), **ou** seguir estritamente B2 no M4: em `CandidateResumesController.Delete`, apenas marcar `DeletedAt` quando houver possibilidade de referência (ou deferir 100% da exclusão física de currículos para o job de expurgo do M8 / só apagar fisicamente após verificar `IsResumeRetainedAsync` sob lock que exclua `ApplyAsync`).
2. Inicializar `RetainUntil` como `null` em `ApplicationService.cs:92` enquanto a vaga está aberta, passando a gravar `now.AddMonths(RetentionMonths)` somente em `JobsController.TransitionAsync` (`Closed`/`Archived`, `JobsController.cs:188-193`) — já suportado por `JobApplication.IsRetained` e `IsResumeRetainedAsync`.

**Teste de regressão:**
- Corrida determinística: segurar `ApplyAsync` após a leitura do currículo (ou sob lock controlado) enquanto `DELETE /api/candidates/me/resumes/{id}` executa; validar invariante: se `Apply` retornou `201`, o arquivo físico existe em `Storage:Root` e `GET .../resume` (com `Clean`) retorna `200` com os bytes íntegros.
- Vaga aberta com relógio avançado +13 meses: `DownloadResume` continua `200`, `DELETE` do currículo pelo candidato mantém o arquivo físico em disco e o `POST /close` posterior atualiza `RetainUntil` para `closeAt + 12 meses`.

---

### I2 — Ciclo de deadlock no PostgreSQL (`40P01`) entre `ApplicationService.ApplyAsync` e `JobsController.TransitionAsync`, além de bloqueio/starvation de `refresh`/`logout` do M1

**Evidência:**
- `src/TalentFlow.Infrastructure/Services/ApplicationService.cs:49,60`:
  ```csharp
  await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {userId} FOR UPDATE")...
  ...
  if (!await queries.LockJobSharedAsync(jobId, ct)) ... // SELECT * FROM "Jobs" WHERE "Id" = {jobId} FOR SHARE
  ```
- `src/TalentFlow.Api/Controllers/JobsController.cs:176,183,192,194`:
  - Linha 176: `SELECT *, xmin FROM "Jobs" WHERE "Id" = {id} AND "OrganizationId" = {orgId} FOR UPDATE`.
  - Linha 192: em `Closed`/`Archived`, executa `UPDATE "Applications" SET "RetainUntil" = ... WHERE "JobId" = job.Id` enquanto mantém `Jobs FOR UPDATE`.
  - Linha 183 + 194: `SaveChangesAsync` insere `JobStatusHistory(ByUserId = userId)`, disparando a verificação da FK `FK_JobStatusHistories_AspNetUsers_ByUserId` (`ApplicationDbContext.cs:218`), que faz o PostgreSQL adquirir **`AspNetUsers(userId) FOR KEY SHARE`**.
- `src/TalentFlow.Infrastructure/Services/AuthService.cs:76,126,139,190`: `RefreshAsync`, `LogoutAsync` e `LogoutAllAsync` também adquirem `SELECT * FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE`.

**Impacto:**
1. **Deadlock real (`SQLSTATE 40P01` → `500 Internal Server Error` não tratado):** na matriz de conflito de row locks do PostgreSQL, `FOR UPDATE` conflita com `FOR KEY SHARE`. Se o mesmo usuário `X` (membro da organização) acionar concorrentemente `JobsController.TransitionAsync` na vaga `J` (`T1`) e `POST /api/jobs/{J}/applications` (`T2`, que só detectaria `self_application` na linha 65, depois dos dois locks):
   - `T1` detém `Jobs(J) FOR UPDATE` e aguarda `AspNetUsers(X) FOR KEY SHARE` (ao inserir `JobStatusHistory`);
   - `T2` detém `AspNetUsers(X) FOR UPDATE` e aguarda `Jobs(J) FOR SHARE`.
   O PostgreSQL aborta uma das transações com `40P01 deadlock_detected`. (O mesmo ciclo existe entre `FavoritesController.Add` em `FavoritesController.cs:33` e `JobsController.TransitionAsync`.)
2. **Contenção/starvation com fluxos de sessão do M1:** `ApplyAsync` segura `AspNetUsers(userId) FOR UPDATE` durante toda a espera em `Jobs FOR SHARE` (inclusive enquanto `JobsController.TransitionAsync` atualiza em lote todas as candidaturas de uma vaga popular na linha 192) e durante até ~13 queries sequenciais de leitura de perfil/filhos (`ApplicationService.cs:54-90`). Durante toda essa janela, qualquer `POST /api/auth/refresh`, `/logout`, `/logout-all` do candidato (ou `POST /members` adicionando-o a uma organização) fica bloqueado atrás de `AspNetUsers FOR UPDATE`.

**Correção sugerida:**
- Substituir o lock exclusivo em `AspNetUsers` em `ApplicationService.cs:49` por um lock transacional de consultoria dedicado à serialização do teto diário do candidato: `SELECT pg_advisory_xact_lock(hashtext('talentflow:m4:apply'), hashtext({userId}::text))` (ou derivar dois `int` determinísticos dos bytes de `userId` para evitar colisões de hash de 32 bits). Isso serializa 100% das candidaturas simultâneas do mesmo candidato sem conflitar com `FOR KEY SHARE` de FKs em `AspNetUsers` e sem bloquear `AuthService` (`refresh`/`logout`).
- Alternativa mínima (elimina o deadlock com FKs, mas mantém contenção com `AuthService`): trocar `FOR UPDATE` por `FOR NO KEY UPDATE` em `AspNetUsers` (que conflita com `FOR NO KEY UPDATE`/`FOR UPDATE`, mas **não** conflita com `FOR KEY SHARE`).
- Remover o comentário obsoleto em `ApplicationService.cs:25` e atualizar `ApplicationService.cs:46-48` e `docs/SECURITY.md:99`.

**Teste de regressão:**
- Concorrência determinística entre `JobsController.Close`/`Pause` (ator X na vaga J) e `POST /api/jobs/{J}/applications` (ator X na vaga J) em múltiplas iterações: zero `500`/`40P01`.
- Com `Jobs(J)` travada em `FOR UPDATE` e `ApplyAsync` bloqueado em `Jobs FOR SHARE`, executar `POST /api/auth/logout` do mesmo candidato: com advisory lock, o logout completa imediatamente sem aguardar a liberação da vaga.

---

### I3 — `Scanner:Mode=Skipped` é aceito em `Staging` e em qualquer ambiente cujo nome difira de `"Production"`, contradizendo `docs/SECURITY.md` e a política allowlist de `Program.cs`

**Evidência:**
- `src/TalentFlow.Infrastructure/Scanning/ScannerRegistration.cs:19-21,36-40`:
  ```csharp
  var relaxed = env.IsDevelopment() || env.IsEnvironment("Testing");
  if (string.Equals(mode, "Skipped", StringComparison.OrdinalIgnoreCase) && env.IsProduction())
      throw new InvalidOperationException("Scanner:Mode=Skipped is not allowed in Production.");
  ...
  if (string.Equals(mode, "Skipped", StringComparison.OrdinalIgnoreCase) || (string.IsNullOrWhiteSpace(mode) && relaxed))
  {
      services.AddSingleton<IMalwareScanner, SkippedScanner>();
      return services;
  }
  ```
- `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:138`:
  ```csharp
  private bool AllowSkipped => !environment.IsProduction() && scanner.Mode == ScannerMode.Skipped;
  ```
- `docs/SECURITY.md:107`: *"`Scanner:Mode=Skipped` is only for Development and Testing and makes the application refuse to start in Production."*
- Contraste com o restante do bootstrap (`Program.cs:32,65-70,314`), que usa allowlist `env.IsDevelopment() || env.IsEnvironment("Testing")`.

**Impacto:** Em `Staging` ou em qualquer deploy de produção cujo `ASPNETCORE_ENVIRONMENT` use nome customizado (ex.: `Prod`, `Production-EU`, `PreProd`), a variável `Scanner:Mode=Skipped` não falha no startup, marca todos os currículos enviados como `Skipped` (`CandidateResumesController.cs:72`) e libera o download pelo recrutador sem varredura antivírus (`RecruiterApplicationsController.cs:108,138`).

**Correção sugerida:**
- Em `ScannerRegistration.cs:20`, exigir `if (string.Equals(mode, "Skipped", StringComparison.OrdinalIgnoreCase) && !relaxed) throw new InvalidOperationException("Scanner:Mode=Skipped is allowed only in Development and Testing.");`.
- Em `RecruiterApplicationsController.cs:138`, restringir `AllowSkipped` a `(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && scanner.Mode == ScannerMode.Skipped`.

**Teste de regressão:**
- Iniciar `WebApplicationFactory` com `UseEnvironment("Staging")` e `UseEnvironment("Prod")` + `Scanner:Mode=Skipped` → startup deve lançar `InvalidOperationException`.

---

### I4 — `ClamAvScanner.ScanAsync` aceita qualquer resposta terminada em `"OK"` e não valida presença do terminador `\0` dentro do buffer (falha de fail-closed no protocolo `zINSTREAM`)

**Evidência:**
- `src/TalentFlow.Infrastructure/Scanning/ClamAvScanner.cs:52-64`:
  ```csharp
  var buffer = new byte[MaxResponseBytes];
  var read = 0;
  while (read < buffer.Length)
  {
      var n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token);
      if (n == 0) break;
      read += n;
      if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0) break;
  }
  var text = Encoding.ASCII.GetString(buffer, 0, read).TrimEnd('\0', '\n', ' ');
  if (text.EndsWith("FOUND", StringComparison.Ordinal)) return ScanOutcome.Infected;
  if (text.EndsWith("OK", StringComparison.Ordinal)) return ScanOutcome.Clean;
  return ScanOutcome.Error;
  ```

**Impacto:**
- O comando `zINSTREAM\0` do `clamd` retorna estritamente `"stream: OK\0"` para arquivo limpo e `"stream: <signature> FOUND\0"` para malware.
- Aceitar qualquer string terminada em `"OK"` sem prefixo `"stream: "` e sem verificar que o terminador `\0` foi recebido dentro dos `1024` bytes faz com que (a) uma porta mal configurada apontando para outro serviço de texto (ex.: `"+OK\n"`, `"200 OK\n"`) ou (b) uma resposta longa truncada em 1024 bytes terminando em `"OK"` seja classificada como **`ScanOutcome.Clean`**, liberando arquivos não escaneados para download de recrutadores.

**Correção sugerida:**
- Exigir o terminador `\0` dentro dos `MaxResponseBytes` (`var nul = Array.IndexOf(buffer, (byte)0, 0, read); if (nul < 0) return ScanOutcome.Error;`), decodificar exatamente `buffer[..nul]` (sem aceitar bytes extras ou truncamento), e aceitar `Clean` **apenas** para `string.Equals(text, "stream: OK", StringComparison.Ordinal)` e `Infected` apenas para `text.StartsWith("stream: ", StringComparison.Ordinal) && text.EndsWith(" FOUND", StringComparison.Ordinal)`.

**Teste de regressão:**
- Servidor TCP loopback devolvendo `"+OK\n"`, `"OK\0"`, `"200 OK"`, `"stream: OK"` (sem `\0`) e 1024 bytes sem `\0` terminando em `"OK"` → todos devem produzir `ScanOutcome.Error`.

---

### I5 — `RecruiterApplicationsController.DownloadResume` faz leitura sem teto de bytes em `MemoryStream` (dupla alocação em RAM) e ignora `ScannedSha256 == null`

**Evidência:**
- `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:110-122`:
  ```csharp
  await using (var stream = await storage.OpenReadAsync(resume.StorageKey, ct) ?? null!)
  {
      if (stream is null) return Missing();
      using var buffer = new MemoryStream();
      await stream.CopyToAsync(buffer, ct);
      bytes = buffer.ToArray();
  }
  var actual = Convert.ToHexString(SHA256.HashData(bytes));
  if (!string.Equals(actual, app.ResumeSha256, StringComparison.OrdinalIgnoreCase)
      || (resume.ScannedSha256 is not null && !string.Equals(actual, resume.ScannedSha256, StringComparison.OrdinalIgnoreCase)))
      return NotAvailable();
  ```
- Contraste com `ResumeScanService.ReadBoundedAsync` (`ResumeScanService.cs:60-71`), que interrompe a leitura acima de `ClamAvScanner.MaxContentBytes`.

**Impacto:**
1. **Leitura sem limite superior e amplificação de RAM (DoS):** se um objeto no storage for adulterado/substituído por um arquivo grande, `stream.CopyToAsync(buffer)` lê sem limite até `OutOfMemoryException` antes da checagem de SHA-256. Mesmo para PDFs legítimos de 5 MB, o crescimento geométrico de `MemoryStream` (~8 MB) + `buffer.ToArray()` (5 MB) aloca ~13 MB contíguos na Large Object Heap por download simultâneo (o rate limit de `60/h` por usuário e `180/h` por IP não limita concorrência entre múltiplos recrutadores/IPs).
2. **Enfraquecimento fail-closed de `ScannedSha256`:** na linha 121, se uma linha `Clean` no banco tiver `ScannedSha256 == null` (por bug futuro ou manipulação operacional), a verificação contra `ScannedSha256` é ignorada em vez de recusar com `409`.

**Correção sugerida:**
- Ler o stream com limite rígido (`Math.Min(ResumeFile.MaxSizeBytes, Math.Max(app.ResumeSizeBytes, 0))`, ou `ResumeFile.MaxSizeBytes` + 1 byte sentinela) pré-alocando o `MemoryStream` no tamanho esperado e evitando a segunda cópia `ToArray()` (ex.: `TryGetBuffer` / `File(new MemoryStream(bytes, writable: false), ...)` sobre um único array do tamanho exato).
- Exigir `ScannedSha256` preenchido: `string.IsNullOrEmpty(resume.ScannedSha256) || !string.Equals(actual, resume.ScannedSha256, StringComparison.OrdinalIgnoreCase)` (tanto `ApplyScanResult` quanto `MarkSkipped` já preenchem `ScannedSha256`).

**Teste de regressão:**
- Substituir o arquivo no storage por >5 MB + 64 KB → `DownloadResume` retorna `409 resume_not_available` sem carregar além do limite.
- Registro `ResumeFile` com `ScanStatus = Clean` e `ScannedSha256 = null` → `DownloadResume` retorna `409 resume_not_available`.

---

## OPTIONAL e RISCOS

### O1 — `JobApplication.CanShowContact` permanece `public` sem parâmetro de visibilidade (risco de regressão em M5+)

- **Evidência:** `src/TalentFlow.Domain/Applications/JobApplication.cs:96-97` (`public bool CanShowContact => ...`) ao lado de `RevealTo(ProfileVisibility)` (`lines 104-105`).
- **Impacto:** `RecruiterApplicationsController.Get` (`line 86`) já usa `RevealTo(visibility)`, porém manter `CanShowContact` público sem `ProfileVisibility` expõe futuros consumidores (ex.: M5) ao mesmo bug de privacidade de `M4-ADV-001`.
- **Correção sugerida:** Tornar `CanShowContact` `private` (ou receber `ProfileVisibility`), deixando `RevealTo(ProfileVisibility)` como único ponto público de decisão.

### O2 — `CandidateApplicationQueries` agrupa consultas escopadas ao candidato e operações privilegiadas sem escopo do scanner

- **Evidência:** `src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs:84-99` (`PendingScanIdsAsync`, `ScanTargetAsync`, `RecordScanAsync` usam `IgnoreQueryFilters()` sem filtro de `userId` ou tenant) na mesma classe pública injetada nos controllers `CandidateApplicationsController.cs:100`, `CandidateResumesController.cs:14` e `RecruiterApplicationsController.cs:28`.
- **Impacto:** Nenhum controller invoca esses métodos hoje; porém, manter métodos sem escopo de usuário/tenant na classe definida em `docs/M4_SPEC.md:53` como porta de leitura do candidato aumenta a superfície de erro futuro.
- **Correção sugerida:** Marcar `PendingScanIdsAsync`, `ScanTargetAsync` e `RecordScanAsync` como `internal` (acessíveis apenas em `TalentFlow.Infrastructure`, onde vive `ResumeScanService`, e indisponíveis para `TalentFlow.Api`).

### O3 — `ResumeScanService`: ausência de índice para fila `Pending`, head-of-line blocking em erro de I/O e retentativas sem backoff (**RISCO** operacional)

- **Evidência:** `src/TalentFlow.Infrastructure/Scanning/ResumeScanService.cs:17,24-29,38-57`; `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:154-169`; `src/TalentFlow.Infrastructure/Migrations/20261130165240_AddApplicationsM4.cs`.
- **Impacto:**
  1. `PendingScanIdsAsync` consulta `WHERE "ScanStatus" = 'Pending' ORDER BY "UploadedAt" LIMIT 10` a cada 5 s sem índice parcial em `ResumeFiles("UploadedAt") WHERE "ScanStatus" = 'Pending'`, provocando full scan recorrente.
  2. Uma exceção de I/O em `storage.OpenReadAsync` no primeiro item do lote aborta o `foreach` inteiro (capturada apenas no `catch` externo da linha 28) sem incrementar `ScanAttempts`, causando *head-of-line blocking* permanente sobre os demais currículos `Pending`.
  3. Sem backoff entre tentativas (`3 × 5 s = 15 s`), qualquer reinício rápido do ClamAV marca permanentemente currículos como `Error`. (Multi-instância sem `FOR UPDATE SKIP LOCKED` já está documentada como limitação em `docs/SECURITY.md:118`.)
- **Correção sugerida:** Criar índice parcial `WHERE "ScanStatus" = 'Pending'`, envolver cada item do `foreach` em `try/catch` próprio (contabilizando `RecordScanFailure` em falhas de leitura) e considerar backoff/reprocessamento controlado antes de produção.

### O4 — `ApplicationEvent` imutável apenas via `ChangeTracker` e FKs ausentes em `OrganizationId` / `ByUserId` (**RISCO** de defesa em profundidade)

- **Evidência:** `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs:300-301` (`ValidateTenantWrites` só intercepta `SaveChanges`/`SaveChangesAsync`, não `ExecuteUpdateAsync`/`ExecuteDeleteAsync`); `src/TalentFlow.Infrastructure/Migrations/20261130165240_AddApplicationsM4.cs:73-116` (`Applications.OrganizationId`, `ApplicationEvents.OrganizationId` e `ApplicationEvents.ByUserId` não possuem FK no banco, diferentemente de `JobStatusHistories.ByUserId` em `ApplicationDbContext.cs:218`).
- **Impacto:** Nenhum código atual chama `ExecuteUpdate`/`ExecuteDelete` em `ApplicationEvents` e `OrganizationId` é derivado de `Job` (que possui FK `Restrict` para `Organizations`). Ainda assim, um trigger `BEFORE UPDATE OR DELETE` no PostgreSQL (ou teste de arquitetura) e FKs explícitas (`Restrict`) fortalecem a garantia de imutabilidade e integridade referencial para M5–M8.

### O5 — Inconsistências menores de contrato e validação nas bordas do M4

- **Evidência:**
  - `src/TalentFlow.Api/Controllers/JobApplyController.cs:79,89-94`: `429 daily_limit` não inclui header `Retry-After` (diferente do `OnRejected` de rate limit em `Program.cs:139-143`).
  - `src/TalentFlow.Api/Controllers/CandidateApplicationsController.cs:141-143`: `If-Match` malformado usa sentinela `uint.MaxValue` (teoricamente um `xid` alcançável após wrap-around) e `If-Match` só com espaços vira `412` em vez de `428` (diferente de `JobsController.cs:299`).
  - `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:52` (e `JobApiSupport.cs:12`): `char.IsDigit(s[0])` bloqueia `"1"`, mas `Enum.TryParse<ApplicationStatus>("+1")` aceita `"+1"`/`"+2"` (sem impacto de segurança).
  - `src/TalentFlow.Infrastructure/Services/ApplicationService.cs:139-143`: após expirar a janela de 24 h da `Idempotency-Key`, reenviar a mesma chave com corpo diferente continua retornando `422` em vez de `409 AlreadyApplied`/`AlreadyWithdrawn` (sem vazamento de dados).

### O6 — Divergências de documentação em `docs/SECURITY.md`, `docs/API_CONTRACTS.md` e `docs/DOMAIN_RULES.md`

- **Evidência:**
  1. `docs/SECURITY.md:15`: seção M1 ainda afirma que `IgnoreQueryFilters` é permitido em *"exactly two classes"* (`MembershipQueries` e `PublicJobQueries`), contradizendo `docs/SECURITY.md:98` e `LayerDependencyTests.cs:69-75` (3 classes com `CandidateApplicationQueries`).
  2. `docs/SECURITY.md:99` e `ApplicationService.cs:25,47-48`: afirmam que não pode haver deadlock com transições de vaga (refutado por **I2**) e mantêm comentário obsoleto na linha 25 (`Job (FOR SHARE) -> Application`).
  3. `docs/SECURITY.md:107`: afirma que `Scanner:Mode=Skipped` é apenas para Development e Testing (refutado por **I3**, que aceita `Staging`/outros nomes).
  4. `docs/SECURITY.md:112`: afirma que nenhum binário referenciado é apagado fisicamente (refutado por **I1** sob concorrência `Apply × Delete` e em vaga aberta >12 meses).
  5. `docs/API_CONTRACTS.md:217`: documenta `409`/`404` para `Pending`, `Infected`, `Error` ou retenção expirada no download do recrutador, enquanto `RecruiterApplicationsController.cs:108,147-148` retorna sempre `409 resume_not_available` (`404` apenas para org/vaga/candidatura inexistente ou arquivo ausente no storage).
  6. `docs/DOMAIN_RULES.md:42`: texto ligeiramente contraditório (*"e (para Details) o perfil continua VisibleToApplied"*, seguido de *"perfil que passou a Private oculta Details e contato"*); alinhar com `docs/API_CONTRACTS.md:216` e `JobApplication.RevealTo`.

---

## Reverificação final M4

**Escopo:** reverificação independente somente leitura do diff final da rodada 2 em `src/` (`ApplicationService.cs`, `AdvisoryLocks.cs`, `CandidateApplicationQueries.cs`, `CandidateResumesController.cs`, `FavoritesController.cs`, `JobsController.cs`, `RecruiterApplicationsController.cs`, `ScannerRegistration.cs`, `ClamAvScanner.cs`, `ResumeScanService.cs`, `ApplicationDbContext.cs`, `JobApplication.cs`, migration `20261130175809_AddScanQueueIndexM4.cs` e documentação `docs/SECURITY.md`, `docs/API_CONTRACTS.md`, `docs/DOMAIN_RULES.md`) contra todos os achados `I1`–`I5` e `O1`–`O6` deste relatório.

### Matriz de reverificação (`finding -> status`)

| Finding | Status | Evidência (`arquivo:linha`) | Cobertura de teste |
|---|---|---|---|
| **I1** | **CORRIGIDO** | `ApplicationService.cs:80-83,96-97` (`ResumeFiles ... FOR SHARE` + `retainUntil: null` com vaga aberta); `CandidateResumesController.cs:138-150` (`ResumeFiles ... FOR UPDATE` + `IsResumeRetainedAsync` antes de `CommitAsync`); `JobsController.cs:188-193` (recalcula `RetainUntil` em `Closed`/`Archived`). | `CodeReviewRound2RegressionTests.I1a_*`, `I1b_*` e `ApplicationSnapshotPrivacyAndIdorTests.Mass_assignment_on_apply_*` |
| **I2** | **CORRIGIDO** | `AdvisoryLocks.cs:11-23` (`pg_advisory_xact_lock(int, int)` com escopos distintos `ApplyScope`/`FavoritesScope`); `ApplicationService.cs:50` e `FavoritesController.cs:33` (nenhum lock de linha em `AspNetUsers`). | `CodeReviewRound2RegressionTests.I2a_*` e `I2b_*` |
| **I3** | **CORRIGIDO** *(defesa em profundidade parcial — ver N2)* | `ScannerRegistration.cs:19-48`: allowlist `IsDevelopment() \|\| IsEnvironment("Testing")` (case-insensitive); qualquer outro ambiente (`Production`, `Staging`, nome desconhecido) exige `Scanner:Mode=ClamAv` com `Host`/`Port` válidos e falha no startup caso contrário (`Skipped`, vazio ou `ClamAv` incompleto). *Resquício não explorável:* `RecruiterApplicationsController.cs:152` manteve `!environment.IsProduction()` (registrado em **N2**). | `CodeReviewRound2RegressionTests.I3_*` (5 casos) e `ApplicationResumeScanAndDownloadTests.Production_rejects_skipped_mode_*` |
| **I4** | **CORRIGIDO** | `ClamAvScanner.cs:54-68`: exige terminador `\0` dentro dos `1024` bytes (`if (terminator < 0) return ScanOutcome.Error`), aceita `Clean` **apenas** para `text == "stream: OK"` e `Infected` apenas para `stream: ... FOUND`. | `ClamAvScannerProtocolRegressionTests` (15 casos) e `ClamAvScannerTests` |
| **I5** | **CORRIGIDO** | `RecruiterApplicationsController.cs:110-136`: rejeita `string.IsNullOrEmpty(resume.ScannedSha256)` e `SizeBytes` fora de `1..MaxSizeBytes`, lê em **buffer único** de tamanho exato (`bytes = new byte[expectedLength]`) com `IncrementalHash`, valida `total == expectedLength` + sentinela de 1 byte (`ReadAsync(new byte[1]) != 0`), confere SHA-256 contra `app.ResumeSha256` e `resume.ScannedSha256` e serve o mesmo `bytes`. | `CodeReviewRound2RegressionTests.I5a_*` e `I5b_*` |
| **O1** | **NÃO CORRIGIDO** | `JobApplication.cs:97` mantém `public bool CanShowContact => ...` sem parâmetro de visibilidade (hoje `RecruiterApplicationsController.cs:86` usa `RevealTo(visibility)`). | `ApplicationSnapshotPrivacyAndIdorTests.Switching_profile_to_Private_*` |
| **O2** | **NÃO CORRIGIDO** | `CandidateApplicationQueries.cs:84-99` (`PendingScanIdsAsync`, `ScanTargetAsync`, `RecordScanAsync`) permanecem `public` na classe injetada nos controllers. | *(estático / revisão)* |
| **O3** | **PARCIAL** | Índice parcial `IX_ResumeFiles_PendingScan` criado (`ApplicationDbContext.cs:166`, `20261130175809_AddScanQueueIndexM4.cs:13-26`) e backoff em memória adicionado (`ResumeScanService.cs:19,41,64-65`); porém falta `try/catch` por item no `foreach` (`ResumeScanService.cs:42-61`, HOL em exceção de I/O) e `_retryAfter` nunca remove entradas finalizadas (ver **N1**). | `ApplicationResumeScanAndDownloadTests.Scan_lifecycle_*` |
| **O4** | **NÃO CORRIGIDO** | Imutabilidade de `ApplicationEvent` segue apenas no `ChangeTracker` (`ApplicationDbContext.cs:300-301`, sem trigger no PostgreSQL); FKs explícitas em `Applications.OrganizationId`, `ApplicationEvents.OrganizationId` e `ApplicationEvents.ByUserId` continuam ausentes. | `ApplicationSnapshotPrivacyAndIdorTests.ApplicationEvent_is_immutable_*` |
| **O5** | **NÃO CORRIGIDO** | `JobApplyController.cs:79` (`429 daily_limit` sem `Retry-After`); `CandidateApplicationsController.cs:143` (sentinela `uint.MaxValue` em `If-Match`); `RecruiterApplicationsController.cs:52` (`"+1"` aceito em `Enum.TryParse`); `ApplicationService.cs:141-143` (`422` após janela de 24 h). | *(bordas não bloqueantes)* |
| **O6** | **PARCIAL** | `docs/SECURITY.md:99,107,112`, `docs/API_CONTRACTS.md:217` e `docs/DOMAIN_RULES.md:44-45` atualizados para refletir I1–I5; permanecem desatualizados `docs/SECURITY.md:15` (*"exactly two classes"*), `docs/API_CONTRACTS.md:217` (`409`/`404`), `docs/DOMAIN_RULES.md:42` (frase ambígua *"(para Details)"*) e comentários XML em `ApplicationService.cs:25` e `FavoritesController.cs:11`. | *(revisão documental)* |

### Análise de regressões e ângulos específicos (`a`–`f`)

- **(a) I1 — Grafo de locks, `RetainUntil == null` e fechamento/arquivamento:**
  - Ordem real de `ApplyAsync` (`ApplicationService.cs:50,61,80-83,104`): `advisory(ApplyScope, user)` → `Jobs (FOR SHARE)` → `ResumeFiles (FOR SHARE)` → `Applications (INSERT; FK KEY SHARE em Jobs, AspNetUsers, ResumeFiles)`.
  - Verificação de ciclos com todos os fluxos concorrentes:
    - `JobsController.TransitionAsync` (`Jobs FOR UPDATE` → `Applications UPDATE` → `JobStatusHistories INSERT [AspNetUsers FOR KEY SHARE]`): não adquire `AdvisoryLocks` nem `ResumeFiles` → **sem ciclo**.
    - `CandidateResumesController.Delete` (`CandidateProfiles FOR UPDATE` → `ResumeFiles FOR UPDATE` → `IsResumeRetainedAsync` `AsNoTracking`): não adquire `AdvisoryLocks`, `Jobs` nem `Applications`; `ApplyAsync` lê `CandidateProfiles` sem lock (`AsNoTracking` na linha 75) → **sem ciclo**.
    - `CandidateResumesController.Upload`/`SetCurrent` (`CandidateProfiles FOR UPDATE` → `ResumeFiles`): não tocam `AdvisoryLocks`/`Jobs` → **sem ciclo**.
    - `FavoritesController.Add` (`advisory(FavoritesScope, user)` → `JobFavorites INSERT`): escopo advisory distinto, não toca `ResumeFiles` → **sem ciclo**.
    - `AuthService.Refresh`/`Logout`/`LogoutAll` (`AspNetUsers FOR UPDATE` → `RefreshTokens`): não adquirem `AdvisoryLocks`, `Jobs` nem `ResumeFiles` → **sem ciclo** (`ApplyAsync` só pede `AspNetUsers FOR KEY SHARE` no `INSERT` final).
    - `ResumeScanService.RecordScanAsync` (`UPDATE ResumeFiles` isolado): lock único de linha em `ResumeFiles` → **sem ciclo**.
    - Expurgo: inexistente em M4 (planejado para M8).
  - `RetainUntil == null` com vaga aberta é tratado como retido em **todos** os caminhos: `RecruiterApplicationsController.Get:89` e `DownloadResume:108` (`JobApplication.IsRetained:87`), `CandidateResumesController.Delete:147` (`CandidateApplicationQueries.IsResumeRetainedAsync:80`); `SetCurrent` e `Upload` nunca removem binários de outros currículos.
  - Recálculo em `JobsController.cs:188-193` aplica-se tanto a `JobStatus.Closed` quanto a `JobStatus.Archived`, e `Where(a => a.JobId == job.Id)` não filtra por `Status`, cobrindo candidaturas `Active` **e** já `Withdrawn`. *(Nota operacional: vaga com `ClosesAt` passado sem chamada a `/close` ou `/archive` mantém `RetainUntil == null`, postura conservadora sem perda prematura de binário.)*
- **(b) I2 — `AdvisoryLocks.LockUserAsync` (`AdvisoryLocks.cs:11-23`):**
  - Usa `pg_advisory_xact_lock(int, int)` dentro de `BeginTransactionAsync` (escopo transacional, liberado automaticamente em commit/rollback; sobrecarga `(integer, integer)`, não `bigint`).
  - `ApplyScope = 0x4D340001` e `FavoritesScope = 0x4D340002` não são usados em nenhum outro local do repositório.
  - Chaves `key1 = BitConverter.ToInt32(bytes, 0) ^ scope`, `key2 = BitConverter.ToInt32(bytes, 4)`: para o mesmo `userId`, os escopos nunca colidem (`a ^ 1 != a ^ 2`); para usuários distintos sob `Guid.NewGuid()` (UUIDv4, 64 bits aleatórios), a probabilidade de colisão é `2^-64`. *(Observação futura: caso o sistema migre para UUIDv7, os primeiros 48 bits seriam timestamp — conviria derivar `(key1, key2)` via SHA-256 dos 16 bytes do GUID.)*
  - Nenhum lock de linha em `AspNetUsers` permanece em `ApplicationService` ou `FavoritesController`.
- **(c) I3 — Matriz de ambientes (`ScannerRegistration.cs:18-48`):**
  - `env.IsDevelopment()` e `env.IsEnvironment("Testing")` usam comparação `StringComparison.OrdinalIgnoreCase`, portanto `Development`/`development` e `Testing`/`TESTING` são aceitos como `relaxed = true`.
  - `Staging`/`staging`, `Production`/`PRODUCTION` e qualquer nome desconhecido (`Prod`, `Custom`) têm `relaxed = false` e **falham no startup** para `Scanner:Mode=Skipped`, vazio ou `ClamAv` sem `Host`/`Port` válidos (1–65535).
- **(d) I4 — Parser do ClamAV (`ClamAvScanner.cs:30-74`):**
  - Nova instância `TcpClient` descartada a cada chamada (sem reuso de conexão, sem risco de desync entre scans); enquadramento binário por tamanho (`zINSTREAM\0` + chunks `<= 64 KB` big-endian + `0x00000000`) impede injeção de comandos pelo conteúdo do arquivo; timeout total de `10 s` cobre conexão/envio/leitura; buffer fixo de `1024` bytes exige terminador `\0` (`terminator < 0` → `Error`, rejeitando CRLF/`\n` sem `\0`, vazio, truncado e gigante); só `"stream: OK"` exato resulta em `Clean`. *(Detalhe menor: bytes extras após o primeiro `\0` no mesmo pacote são ignorados em `buffer[0..terminator]` — inócuo contra `clamd` real.)*
- **(e) I5 — Download do recrutador (`RecruiterApplicationsController.cs:110-150`):**
  - Leitura única, teto rígido `ResumeFile.MaxSizeBytes` + verificação de comprimento exato (`total == expectedLength`) + sentinela de 1 byte contra crescimento do arquivo, cálculo incremental de SHA-256 durante a leitura e comparação obrigatória contra `app.ResumeSha256` **e** `resume.ScannedSha256` (nulo sempre recusado com `409`), servindo o mesmo `byte[]` (zero TOCTOU e metade do pico de RAM).
- **(f) Backoff e migration `AddScanQueueIndexM4`:**
  - `20261130175809_AddScanQueueIndexM4.cs:11-26` cria índice parcial `IX_ResumeFiles_PendingScan` em `ResumeFiles("UploadedAt") WHERE "ScanStatus" = 'Pending'` (exatamente alinhado a `PendingScanIdsAsync`) e `Down()` remove o índice de forma limpa.
  - Backoff em memória em `ResumeScanService.cs:19,41,64-65` evita esgotamento imediato em 15 s, mas introduziu o vazamento lento em `_retryAfter` registrado em **N1** abaixo.

### Novos problemas encontrados na reverificação (por severidade)

- **BLOCKER:** `0`
- **IMPORTANT:** `0`
- **OPTIONAL / RISCOS:** `2`
  - **N1 (OPTIONAL — vazamento lento de memória em `ResumeScanService._retryAfter`):** `src/TalentFlow.Infrastructure/Scanning/ResumeScanService.cs:19,51,56-58,64-65` adiciona `id` a `_retryAfter` em toda falha (`Error` ou leitura nula), mas **nunca chama `_retryAfter.Remove(id)`** quando o currículo se torna `Clean` (linha 56), `Infected` (linha 57) ou atinge o estado terminal `Error` (`ScanAttempts == 3`, deixando de aparecer em `PendingScanIdsAsync`). Como `ResumeScanService` é singleton, cada falha transitória retém a entrada em RAM até o reinício do processo. (Adicionalmente, 50 currículos em backoff simultâneo podem atrasar novos uploads em até ~70 s devido ao `Take(50)` em `PendingScanIdsAsync` na linha 41.) *Correção sugerida:* remover `id` de `_retryAfter` em `Clean`/`Infected` e quando `target.Attempts + 1 >= ResumeFile.MaxScanAttempts` (além de limpar entradas expiradas periodicamente).
  - **N2 (OPTIONAL — defesa em profundidade incompleta em `RecruiterApplicationsController.AllowSkipped` e comentários obsoletos):** `src/TalentFlow.Api/Controllers/RecruiterApplicationsController.cs:152` manteve `private bool AllowSkipped => !environment.IsProduction() && scanner.Mode == ScannerMode.Skipped;` em vez de `(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && scanner.Mode == ScannerMode.Skipped`. Não é explorável hoje porque `ScannerRegistration.cs:21,44-45` impede o startup com `Skipped` fora de `Development`/`Testing`, mas convém alinhar à mesma allowlist (e corrigir os comentários obsoletos em `ApplicationService.cs:25` e `FavoritesController.cs:11`).

