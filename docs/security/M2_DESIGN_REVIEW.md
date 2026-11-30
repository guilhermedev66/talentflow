# M2 — Revisão de segurança do desenho

**Escopo:** revisão somente leitura da especificação `docs/M2_SPEC.md` em conjunto com o estado atual do M1 (`docs/SECURITY.md`, `docs/API_CONTRACTS.md`, `docs/MEMORY.md`, `src/TalentFlow.Api/Program.cs` e `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs`). Não houve análise de código do M2 (ainda não implementado). Findings marcados com `(RISCO)` apontam lacunas ou ambiguidades de desenho que dependem de decisões antes da implementação, sem afirmar vulnerabilidade já existente. Os testes indicados são propostas de regressão para o milestone.

> **Observação positiva sobre minimização de dados:** a spec acerta ao excluir explicitamente atributos sensíveis desnecessários (`DateOfBirth`, gênero, raça, foto, estado civil, deficiência e religião — `docs/M2_SPEC.md:6,9`) e ao não criar endpoints públicos ou de busca de candidatos neste milestone (`docs/M2_SPEC.md:3,15`).

## Resumo por severidade

- **BLOCKER:** 1 — contradição interna na Regra 7 sobre a semântica de exclusão de dados (`POST /deletion-request` vs execução imediata vs `DELETE /api/candidates/me`), conflito com as FKs `Restrict` do M1 e ausência de política de lockout na confirmação de senha.
- **IMPORTANT:** 7 — upload (zip-bomb por cabeçalho forjado, XXE, macros `.docm`, polyglots PDF e órfãos em storage), headers de download e `no-store` em endpoints de PII, concorrência (`If-Match`/criação/limites/`IsCurrent`), escopo e reautenticação da exportação, validação de URLs/texto livre (XSS/SSRF/DoS), cobertura de rate limiting, e garantias de ownership/BOLA/`DeletedAt`/`PlatformAdmin`.
- **OPTIONAL:** 4 — idempotência/auditoria de `deletion-request` e `set-current`, isolamento físico/containment/retenção do `IFileStorage`, postura sem antivírus até M4, e higienização de exceções de IO/ZIP.

---

## BLOCKER

### B1 — Contradição interna na Regra 7 sobre exclusão de dados, conflito com FKs `Restrict` do M1 e validação de senha sem política de lockout

**Trecho da spec (`docs/M2_SPEC.md:19,29,37`):**
> `Exclusão: POST /api/candidates/me/deletion-request registra pedido (DataRequest) e **não apaga imediatamente**: executa anonimização/remoção do perfil, arquivos e revoga sessões após confirmação por senha na mesma chamada (password obrigatório) e período de graça documentado; implementar a execução DELETE /api/candidates/me apenas se couber, caso contrário registrar como pendência para M8 (retenção).`

**Impacto:**
1. **Contrato contraditório:** a frase afirma simultaneamente que `POST /api/candidates/me/deletion-request` *"não apaga imediatamente"* e que *"executa anonimização/remoção do perfil, arquivos e revoga sessões após confirmação por senha na mesma chamada"*, além de tornar `DELETE /api/candidates/me` opcional sem contrato de segurança próprio. Implementador e QA podem construir comportamentos opostos (apaga agora vs apenas agenda; revoga sessões agora vs mantém sessões vivas durante o período de graça).
2. **Conflito com integridade referencial do M1 (`ApplicationDbContext.cs:31,39`):** usuários que são `Candidate` globais podem ter criado organizações ou possuir `Memberships` (ambas com `DeleteBehavior.Restrict`, inclusive podendo ser o único `OrganizationAdmin` de uma org). A spec não define se a exclusão incide apenas sobre o `CandidateProfile` + `ResumeFile` ou também desativa/anonimiza `ApplicationUser` — tentar deletar `AspNetUsers` quebrará por FK `Restrict` ou deixará organizações sem administrador.
3. **Brute-force / bloqueio na confirmação de senha:** não está definido se a validação de `password` em `deletion-request` usa `SignInManager.CheckPasswordSignInAsync(..., lockoutOnFailure: true)` ou `UserManager.CheckPasswordAsync` (que não contabiliza falhas nem aplica lockout).

**Correção sugerida:**
- Fixar decisão vinculante antes do código:
  1. Definir escopo único do M2: `POST /api/candidates/me/deletion-request` exige `password` validado via `CheckPasswordSignInAsync(..., lockoutOnFailure: true)` (retornando `401`/`403` genérico em falha, sem revelar detalhes), registra `DataRequest` (`Status = Pending`) com data prevista de execução após período de graça documentado (ex.: 14 ou 30 dias), e **definir explicitamente** se revoga sessões imediatamente ou não (e se impede novas edições enquanto pendente). Adiar a execução destrutiva/anonimização definitiva (e a regra para usuários que também são `OrganizationAdmin`) para o M8 — **não** deixar `DELETE /api/candidates/me` como "se couber" sem contrato fechado.
  2. Documentar que `CandidateProfile` e `ResumeFile` são distintos da conta `ApplicationUser` (que tem FKs `Restrict` para `Organizations`/`Memberships`).

**Teste de regressão:**
- Chamar `POST /api/candidates/me/deletion-request` sem senha e com senha incorreta → rejeição (`400`/`401`) sem criar `DataRequest`, sem alterar perfil/arquivos e incrementando contagem de lockout após falhas repetidas.
- Com senha correta → cria exatamente um `DataRequest` `Pending`, registra `AuditEvent` sem PII/senha e produz exatamente o efeito definido sobre perfil, arquivos e sessões (conforme decisão vinculante). Testar também com usuário que é `OrganizationAdmin` de uma org.

---

## IMPORTANT

### I1 — Validação de upload vulnerável a zip-bomb por cabeçalho forjado, XXE em OOXML, macros `.docm`, polyglots PDF e arquivos órfãos no storage (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:8,16,34`):**
> `Upload: limite 5 MB (rejeitar por Content-Length e por bytes lidos; RequestSizeLimit + FormOptions); allowlist PDF, DOCX (opcional DOC não); validar por magic bytes (PDF %PDF-; DOCX zip PK + estrutura [Content_Types].xml/word/), ignorar Content-Type e extensão enviados; ... rejeitar zip-bomb (limite de tamanho descomprimido/entradas ao inspecionar DOCX); armazenar fora de qualquer pasta servida estaticamente, via abstração IFileStorage ...`

**Impacto:**
1. **Zip-bomb com cabeçalho forjado:** a spec não define limites numéricos (máx. de entradas, bytes descomprimidos totais, razão de compressão) nem exige contagem de bytes reais lidos do stream descomprimido. Confiar apenas em `ZipArchiveEntry.Length` permite que um ZIP com tamanho declarado forjado expanda gigabytes em memória/CPU ao ser lido.
2. **XXE / Billion Laughs ao inspecionar DOCX:** ao abrir `[Content_Types].xml` ou arquivos XML de `word/`, um parser XML padrão mal configurado pode expandir DTDs/entidades externas (XXE ou bomba de entidades XML dentro de um arquivo < 5 MB).
3. **Macros VBA (`.docm`) aceitas como DOCX:** arquivos `.docm` (Word com macros) possuem magic bytes `PK`, `[Content_Types].xml` e pasta `word/`. Pela regra atual, um `.docm` malicioso passa como DOCX válido.
4. **Polyglot PDF+HTML/ZIP:** validar apenas os 5 primeiros bytes `%PDF-` permite aceitar arquivos truncados ou polyglots (`%PDF-1.4\n<html>...`).
5. **Consistência storage ↔ PostgreSQL e soft-delete:** gravar no `IFileStorage` antes de validar limite de 5 arquivos dentro da transação pode deixar arquivos órfãos em disco; `ResumeFile` tem `DeletedAt?` (soft-delete), mas a spec não define se `DELETE /resumes/{id}` apaga o binário em disco imediatamente.

**Correção sugerida:**
- **DOCX:** limitar explicitamente entradas (ex.: ≤ 200 entradas), tamanho total descomprimido lido em stream (ex.: ≤ 25 MB, lendo em buffer limitado sem confiar em `entry.Length`), razão de compressão máxima (ex.: ≤ 100:1), rejeitar nomes de entrada com `..`/raiz absoluta, **rejeitar `word/vbaProject.bin` (macros)** e validar em `[Content_Types].xml` (com `XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 1024 }`) o content-type estrito de `.docx` (`application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml`) e a presença de `word/document.xml`.
- **PDF:** validar cabeçalho `%PDF-1.` ou `%PDF-2.` no início (offset 0), presença de marcador `%%EOF` na cauda do arquivo e tamanho mínimo plausível, além de nunca servir inline.
- **Streaming e atomicidade:** configurar `RequestSizeLimit` e `FormOptions.MultipartBodyLengthLimit` com margem mínima sobre 5 MB (ex.: 5 MB + 64 KB), rejeitar antes de gravar no storage se exceder 5 MB lidos do stream; gravar no `IFileStorage` somente após validação completa e, se a transação no PostgreSQL falhar (ex.: 6º arquivo concorrente), remover o objeto gravado em bloco `catch` (best-effort cleanup). Definir que `DELETE /resumes/{id}` marca `DeletedAt` no banco **e** remove o arquivo físico do `IFileStorage` após o commit (ou documentar job de expurgo).

**Teste de regressão:**
- Upload de DOCX com `word/vbaProject.bin` (`.docm` renomeado para `.docx`) → `400`.
- Upload de DOCX contendo DTD/entidade externa em `[Content_Types].xml` → `400` sem resolução externa nem consumo excessivo de memória.
- Upload de zip-bomb (inclusive com `UncompressedSize` alterado no cabeçalho ou razão > 100:1 / > 200 entradas) → `400`.
- Upload de polyglot `%PDF-1.4\n<html><script>...` sem estrutura mínima/`%%EOF` → `400`.
- Upload concorrente no limite (5º e 6º arquivo simultâneos) → exatamente um `201` e um `409`/`422`, sem arquivo órfão deixado no `IFileStorage`.

---

### I2 — Download de currículo sem regra anti-injeção em `Content-Disposition` / `CSP: sandbox` e ausência de `Cache-Control: no-store` nos demais endpoints de PII (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:16,19,26-29`) e contexto (`src/TalentFlow.Api/Program.cs:153`):**
> `Download apenas via endpoint autenticado do dono, com Content-Disposition: attachment, X-Content-Type-Options: nosniff, Cache-Control: no-store.`
> Em `Program.cs:153`: `if (context.Request.Path.StartsWithSegments("/api/auth")) context.Response.Headers.CacheControl = "no-store";`

**Impacto:**
1. **`Content-Disposition` e `Content-Type` no download:** sem regra estrita para o nome no header `Content-Disposition`, caracteres `\r`, `\n`, `"`, `;` ou controles Unicode (ex.: RTLO `U+202E`) em `OriginalFileName` podem causar header injection ou spoofing de extensão (`curriculo_fdp.exe`). Além disso, a extensão do arquivo baixado precisa corresponder ao tipo **detectado** (`.pdf`/`.docx`), nunca à extensão enviada pelo usuário.
2. **Falta de `Content-Security-Policy: default-src 'none'; sandbox`:** mesmo com `attachment` + `nosniff`, adicionar `CSP: default-src 'none'; sandbox` (e `X-Download-Options: noopen`) fornece defesa em profundidade caso um cliente/WebView renderize o arquivo na mesma origem.
3. **Cache de PII do candidato:** `Program.cs:153` só aplica `Cache-Control: no-store` em `/api/auth`. A spec exige `no-store` no download e em `data-export`, mas omite `GET /api/candidates/me/profile`, `GET /api/candidates/me/resumes` e os `GET` das coleções filhas — permitindo que proxies ou cache do navegador retenham telefone, cidade e histórico profissional.

**Correção sugerida:**
- No download: definir `Content-Type` exclusivamente a partir do tipo detectado (`application/pdf` ou `application/vnd.openxmlformats-officedocument.wordprocessingml.document`); construir `Content-Disposition` via `ContentDispositionHeaderValue("attachment")` usando nome sanitizado apenas com caracteres seguros (`[A-Za-z0-9._-]`, sem controles/RTLO, extensão forçada para `.pdf` ou `.docx` conforme conteúdo detectado); enviar `Content-Security-Policy: default-src 'none'; sandbox`, `X-Content-Type-Options: nosniff` e `Cache-Control: no-store`.
- Estender `Cache-Control: no-store` no middleware global (ou filtro do controller) para todas as respostas de `/api/candidates/me/*`.

**Teste de regressão:**
- Upload com nome contendo `..\r\nX-Injected: 1`, aspas, `;`, RTLO (`\u202E`) e extensão `.html` com conteúdo PDF válido → download retorna `Content-Type: application/pdf`, `Content-Disposition: attachment` sem header injetado e com extensão `.pdf`, `Content-Security-Policy: default-src 'none'; sandbox`, `X-Content-Type-Options: nosniff` e `Cache-Control: no-store`.
- `GET /api/candidates/me/profile` e `GET /api/candidates/me/education` retornam `Cache-Control: no-store`.

---

### I3 — Concorrência otimista (`If-Match`/`xmin`) ambígua no `PUT /profile`, ausência de política para perfil inexistente e falta de serialização explícita para coleções, limite de 5 currículos e `IsCurrent` (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:6,8,17,26,33,35`):**
> `CandidateProfile (... RowVersion/xmin para concorrência otimista). 1:1 com usuário; criado sob demanda por PUT /api/candidates/me/profile.`
> `5. Concorrência: edição do perfil com If-Match/RowVersion (xmin) → 412/409 em conflito; limites de coleção verificados dentro de transação.`
> `usuário sem perfil recebe 404/estado vazio previsto (documentar).`

**Impacto:**
1. **Contorno do lock otimista no `PUT /profile`:** como `PUT` cria o perfil sob demanda e também o atualiza, se `If-Match` for opcional para permitir a primeira criação, uma chamada subsequente sem `If-Match` sobre um perfil já existente sobrescreverá silenciosamente edições concorrentes (lost update). Além disso, `"412/409"` deixa o status HTTP indefinido.
2. **Corrida nos limites de coleção e em `IsCurrent`:** contar itens e inserir na mesma transação sob `READ COMMITTED` no PostgreSQL **não impede** duas requisições simultâneas de observarem `count == 19` (ou `4` currículos) e ambas inserirem, estourando o limite (21 itens / 6 currículos) ou deixando dois currículos com `IsCurrent = true` — é indispensável um lock explícito (como `SELECT ... FOR UPDATE` no `CandidateProfile`, padrão aprendido no M1) e índice único parcial no banco.
3. **Endpoints filhos antes de criar o perfil:** não está definido o comportamento de `GET/POST /education` ou `POST /resumes` quando `CandidateProfile` ainda não existe (risco de `500` por FK ou criação implícita de perfil inválido sem `FullName`).

**Correção sugerida:**
- Fixar contrato de `ETag`/`If-Match`:
  - `GET /api/candidates/me/profile` retorna `404` se não existir (documentado) e, se existir, retorna `ETag: "<xmin>"`.
  - `PUT /api/candidates/me/profile`: se o perfil não existir, aceita criação (sem `If-Match` ou com `If-None-Match: *`) protegida por índice único em `UserId` (corrida de criação → `409`); se o perfil já existir, **`If-Match` é obrigatório** — ausente → `428 Precondition Required` (ou `412`), divergente/malformado → `412 Precondition Failed`.
- Serializar criação de filhos, upload de currículo e `set-current` bloqueando a linha de `CandidateProfile` com `SELECT * FROM "CandidateProfiles" WHERE "Id" = {profileId} FOR UPDATE` na transação.
- Adicionar índices únicos no PostgreSQL: `CandidateProfiles(UserId)`, `Skills(CandidateProfileId, NormalizedName)` e índice parcial `ResumeFiles(CandidateProfileId) WHERE "IsCurrent" = TRUE AND "DeletedAt" IS NULL`.
- Definir que todos os endpoints filhos e de currículo retornam `404` (Problem Details) se o candidato ainda não tiver criado o `CandidateProfile`.

**Teste de regressão:**
- `PUT /api/candidates/me/profile` sem `If-Match` em perfil já existente → `428`/`412` (nunca `200`).
- Duas chamadas simultâneas `PUT /profile` com mesmo `If-Match` → uma `200` e uma `412`.
- Duas inserções simultâneas no limite (ex.: 20ª e 21ª `Education`, 5º e 6º `ResumeFile`, dois `set-current` simultâneos, duas `Skill` com mesmo nome em caixas diferentes) → limites preservados e no máximo um `IsCurrent = true` no banco.

---

### I4 — Exportação de dados (`POST /data-export`) sem allowlist explícita de campos e sem reautenticação contra token comprometido (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:8,19,29,37`) e contexto (`docs/SECURITY.md:8`):**
> `Exportação: POST /api/candidates/me/data-export gera JSON com os dados do próprio candidato (perfil, filhos, metadados de currículos; sem bytes) — síncrono, apenas do dono, no-store.`
> Em `docs/SECURITY.md:8`: `JavaScript-accessible storage carries an XSS theft risk`.

**Impacto:**
1. **Vazamento de campos internos ou excluídos:** sem allowlist explícita do DTO de exportação, serializar entidades ou metadados de `ResumeFile` pode vazar `StorageKey` (chave física do storage), `RowVersion/xmin`, `SecurityStamp` ou currículos já removidos (`DeletedAt != null`).
2. **Exfiltração de PII por token roubado:** diferentemente de `deletion-request` (que exige `password`), `data-export` não exige confirmação de senha. Caso um access token (15 min) seja capturado via XSS no futuro frontend, uma única requisição exfiltra todos os dados pessoais do candidato.

**Correção sugerida:**
- Definir DTO explícito de exportação contendo somente dados de negócio do titular (`profile`, coleções filhas ativas, metadados seguros de currículos **ativos** — `id`, `originalFileName`, `contentType`, `sizeBytes`, `sha256`, `uploadedAt`, `isCurrent` — excluindo estritamente `StorageKey`, `DeletedAt != null`, `PasswordHash`, `SecurityStamp`, `TokenHash` e dados de organizações/outros usuários).
- Decidir explicitamente se `POST /api/candidates/me/data-export` exigirá confirmação de senha (recomendado) ou documentar o risco residual aceito em `docs/SECURITY.md`.

**Teste de regressão:**
- Exportar perfil com currículo ativo e currículo deletado; confirmar que o JSON contém apenas dados do chamador (zero dados de candidato B), não contém currículos deletados nem `storageKey`/`passwordHash`/`securityStamp`/`tokenHash`, e retorna `Cache-Control: no-store`.

---

### I5 — Validação de `ProfessionalLink` e texto livre ("sem HTML") insuficientemente especificada para XSS armazenado (M10), SSRF futuro e DoS por tamanho (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:7,9,20,36`):**
> `ProfessionalLink (máx 10; só http/https; tipo enum).`
> `Campos de texto livre têm tamanho máximo e são tratados como dados do usuário (sem HTML).`
> `Validação: ... URLs http/https, enums; rejeitar javascript:/data:.`
> `Validação: URLs inválidas, datas incoerentes, tamanhos estourados → 400 Problem Details sem eco de dados sensíveis.`

**Impacto:**
1. **Bypass em validação frouxa de URL:** checar apenas `StartsWith("http")` ou aceitar `UriKind.RelativeOrAbsolute` permite URLs malformadas, `http://user:pass@host`, espaços/controles, URLs protocol-relative (`//evil.com`) ou caracteres de quebra de atributo; além disso, se no futuro houver busca de preview/metadata de links, URLs apontando para `localhost`/IPs internos (`127.0.0.1`, `169.254.169.254`, `::1`) introduziriam SSRF.
2. **Ambiguidade de "sem HTML":** tentar remover HTML com regex no backend corrompe entradas legítimas (ex.: `C++ <templates>`, `A & B`) e gera falsa sensação de segurança; por outro lado, omitir contrato de codificação deixa o M10 (Angular) exposto a XSS armazenado caso use `[innerHTML]`.
3. **Ausência de tetos por campo e risco de eco em erros 400:** a spec não fixa `MaxLength` por campo (`Summary`, `Headline`, `Phone`, URL, etc.), podendo permitir strings de vários MBs em JSON válido; e erros de desserialização/validação mal configurados podem ecoar `AttemptedValue` (incluindo `password` em `deletion-request` ou PII) no `ProblemDetails`.

**Correção sugerida:**
- **URL (`ProfessionalLink`):** validar com `Uri.TryCreate(url, UriKind.Absolute, out var uri)` exigindo `uri.Scheme` estritamente `http` ou `https`, `Host` não vazio, `string.IsNullOrEmpty(uri.UserInfo)`, sem caracteres de controle/whitespace nas pontas e `Length <= 500`; documentar que a API nunca faz requisições HTTP server-side a essas URLs (sem SSRF).
- **Texto livre:** definir postura clara — armazenar texto puro (`string`, JSON `application/json` com `nosniff`), rejeitar caracteres de controle ASCII (`\0`..`\x1F`, exceto `\n`/`\r`/`\t` em campos multilinha como `Summary` e descrição de experiência) e proibir renderização como HTML bruto no frontend (contrato explícito em `docs/SECURITY.md` / `docs/API_CONTRACTS.md`).
- Fixar limites concretos de tamanho para todos os campos (ex.: `FullName` 200, `Headline` 200, `Summary` 3000, `Phone` 30, `City`/`State`/`Country` 100, descrições 2000, `Skill` 80) e garantir que respostas `400 ValidationProblemDetails` contenham apenas nomes de campo e mensagens genéricas, nunca `AttemptedValue` nem exceções brutas do parser JSON.

**Teste de regressão:**
- Enviar `javascript:alert(1)`, `data:text/html,...`, `file:///etc/passwd`, `//evil.com`, `https://user:pass@example.com`, string com `\0` e payload acima do `MaxLength` → `400 application/problem+json` sem ecoar o valor enviado.
- Enviar `<script>alert(1)</script>` em `Summary` e confirmar tratamento consistente com a política definida e resposta `application/json` + `X-Content-Type-Options: nosniff`.

---

### I6 — Cobertura de rate limiting incompleta no M2: falta teto encadeado por IP em exportação/exclusão e limites em download e mutações de perfil (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:21,26-29,38`) e contexto (`src/TalentFlow.Api/Program.cs:130-132,197-213`):**
> `9. Rate limiting: upload (ex.: 10/h por usuário + teto por IP encadeado, decidido por metadata/nome de política, NUNCA por comparação literal de path), exportação (3/h), exclusão (3/dia).`

**Impacto:**
1. **Amplificação multi-conta em `exportação` e `exclusão`:** sem teto por IP encadeado (como corrigido em `N2a`/`N6` no M1), múltiplas contas do mesmo IP podem disparar exportações síncronas pesadas ou gravações de `DataRequest` em massa.
2. **Download e mutações sem rate limit:** `GET /api/candidates/me/resumes/{id}/download` transfere até 5 MB por requisição (vetor de exaustão de banda/I/O se ilimitado); `PUT /profile` e CRUD dos 6 recursos filhos também ficam sem proteção contra flood de gravações no PostgreSQL.
3. **Integração no `GlobalLimiter` do M1:** adicionar novos limiters encadeados em `Program.cs:132` precisa usar estritamente `httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName` para não colidir com `/api/auth/login`, `/register` e `/refresh` nem permitir bypass por barra final/caixa.

**Correção sugerida:**
- Aplicar o padrão `AddUserOrIpPolicy` (por usuário + teto encadeado por IP via metadata do endpoint) em:
  - Upload (`10/h` por usuário, teto IP ex.: `30/h`);
  - Exportação (`3/h` por usuário, teto IP ex.: `10/h`);
  - Exclusão (`3/dia` por usuário, teto IP ex.: `10/dia`);
  - Download de currículo (ex.: `30/min` por usuário, teto IP `90/min`);
  - Mutações de perfil/filhos (ex.: `60/min` por usuário, teto IP `180/min`).
- Confirmar nos testes que nenhuma política de `/api/auth/*` foi alterada.

**Teste de regressão:**
- Exceder cota de upload, exportação e exclusão → `429 application/problem+json` com `Retry-After`; confirmar que `/api/candidates/me/resumes/` (barra final e caixa mista) e múltiplas contas no mesmo IP respeitam o teto encadeado por IP.

---

### I7 — Garantias de ownership/BOLA em filhos, currículos soft-deleted (`DeletedAt`), mass assignment e papel `PlatformAdmin` (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:8,13-14,20,25,32`):**
> `1. Ownership: tudo sob /api/candidates/me/... resolve o perfil SOMENTE pelo sub do token ... Acesso a recurso filho de outro candidato (id manipulado) retorna 404.`
> `2. Quem pode: apenas usuários autenticados com role global Candidate (o padrão).`
> `8. ... Mass assignment: DTOs explícitos sem Id, UserId, ProfileId, IsCurrent etc.`

**Impacto:**
1. **BOLA / vazamento de existência (`403` vs `404`):** se qualquer endpoint filho (`education/{id}`, `experiences/{id}`, `certifications/{id}`, `skills/{id}`, `languages/{id}`, `links/{id}`, `resumes/{id}`, `resumes/{id}/download`, `resumes/{id}/set-current`) buscar primeiro por `Id` e depois checar ownership retornando `403`, revelará existência de recursos de terceiros.
2. **Acesso a currículo já deletado (`DeletedAt != null`):** como `ResumeFile` possui `DeletedAt?`, esquecer `DeletedAt == null` em `download`, `set-current` ou `DELETE` permitiria baixar currículo excluído, reativá-lo como atual ou re-deletá-lo.
3. **Mass assignment incompleto na lista de exemplos:** campos como `CandidateProfileId`, `StorageKey`, `Sha256`, `SizeBytes`, `ContentType`, `CreatedAt`, `UpdatedAt`, `DeletedAt`, `RowVersion`, `Status` (`DataRequest`) e `Visibility` (onde não aplicável) também não podem ser bindáveis via DTO.
4. **Comportamento para `PlatformAdmin`:** pela configuração do M1 (`AuthService.cs:59`, `Program.cs:270`), `PlatformAdmin` não possui role `"Candidate"`; `[Authorize(Roles = "Candidate")]` retornará `403`. Isso precisa estar documentado para evitar confusão com a regra `404` de recursos de terceiros.

**Correção sugerida:**
- Exigir que **toda** consulta/mutação em filhos e currículos inclua o predicado composto `x.Id == id && x.CandidateProfileId == profileId` na query SQL (nunca `FindAsync(id)` isolado), e para `ResumeFile` sempre `&& x.DeletedAt == null`; ausência de linha → `404 application/problem+json` uniforme.
- Documentar explicitamente que `PlatformAdmin` recebe `403` em `/api/candidates/me/*` (não tem role `Candidate`) e que `CandidateProfile` + filhos **não** implementam `ITenantEntity` (pois são globais e não usam `X-Organization-Id`).

**Teste de regressão:**
- Candidato B tenta `GET`/`PUT`/`DELETE` em cada um dos 6 tipos de filho e `GET /download`, `DELETE`, `POST /set-current` de currículo do Candidato A → todos retornam `404 application/problem+json` idêntico a ID inexistente.
- Candidato A deleta próprio currículo e tenta `download`, `set-current` e `DELETE` novamente → `404`.
- `PlatformAdmin` tenta acessar `/api/candidates/me/profile` → `403`.
- Payloads contendo `id`, `userId`, `candidateProfileId`, `isCurrent`, `storageKey`, `sha256`, `deletedAt` → ignorados e não alteram estado no banco.

---

## OPTIONAL

### O1 — Idempotência de `POST /deletion-request` e auditoria de falhas de senha e `set-current` (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:10,19,22`):**
> `DataRequest (Id, UserId, Type: Export | Deletion, Status, RequestedAt, CompletedAt?).`
> `10. Logs/auditoria: AuditEvent para upload, remoção de currículo, exportação, pedido de exclusão.`

**Impacto:**
Sem bloqueio de duplicidade, um usuário pode criar múltiplos registros `Deletion` pendentes (gerando estado inconsistente para o job do M8). Além disso, omitir auditoria em `deletion-request` com senha incorreta e em `resume.set_current` reduz visibilidade de tentativas de abuso de sessão comprometida.

**Correção sugerida:**
- Adicionar índice único parcial em `DataRequests(UserId, Type) WHERE "Status" = 'Pending'` retornando `409 Conflict` se já houver pedido de exclusão pendente.
- Auditar também `candidate.deletion_request.failed` (sem senha/PII) e `candidate.resume.set_current` (com `TargetId = resumeId` apenas).

**Teste de regressão:**
- Enviar dois `POST /api/candidates/me/deletion-request` válidos seguidos → primeiro `201`/`202`, segundo `409`, apenas um `DataRequest` pendente no banco; confirmar `AuditEvent` sem e-mail, senha ou `OriginalFileName`.

---

### O2 — Isolamento físico do `IFileStorage` local, containment de caminho e criptografia/retenção em repouso (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:8,16`):**
> `nome de armazenamento = GUID gerado no servidor ... armazenar fora de qualquer pasta servida estaticamente, via abstração IFileStorage (implementação local em disco configurável; sem URL pública).`

**Impacto:**
Mesmo usando `StorageKey` GUID, se o diretório base do `IFileStorage` for mal configurado (ex.: dentro de `wwwroot` ou pasta estática) ou sem checagem de containment (`Path.GetFullPath`), erros de configuração/chamadores futuros podem expor arquivos ou escapar do diretório raiz. Além disso, currículos PDF/DOCX frequentemente contêm dados sensíveis inseridos livremente pelo próprio candidato (CPF, endereço, foto), exigindo estratégia de criptografia em repouso e retenção antes da produção (M8).

**Correção sugerida:**
- Validar na inicialização do `LocalFileStorage` que o diretório configurado é explícito e fora de qualquer diretório estático, e validar em toda leitura/escrita/remoção que `StorageKey` é um GUID estrito e que `Path.GetFullPath(fullPath)` inicia com `Path.GetFullPath(rootDir) + Path.DirectorySeparatorChar`.
- Documentar em `docs/SECURITY.md` que o storage local em disco é adequado para desenvolvimento/single-instance e que criptografia em repouso/object storage privado (S3/Blob) e política de retenção ficam para M8/produção.

**Teste de regressão:**
- Teste unitário do `LocalFileStorage` rejeitando `StorageKey` contendo `..`, `/`, `\` ou não-GUID com exceção antes de tocar o sistema de arquivos.

---

### O3 — Ausência de antivírus/CDR em uploads e transição para o M4 (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:16`):**
> `Sem antivírus real: documentar como limitação (não afirmar que arquivos são seguros).`

**Impacto:**
No M2, apenas o próprio candidato faz download do arquivo que enviou, mantendo o risco de malware contido ao próprio remetente. Quando recrutadores passarem a baixar currículos de terceiros no M4, a ausência de varredura antimalware ou CDR (Content Disarm and Reconstruction) passa a representar risco direto de distribuição de malware para clientes corporativos.

**Correção sugerida:**
- Documentar explicitamente a limitação em `docs/SECURITY.md` e registrar como pré-requisito/risco de entrada do M4 a integração de scanner assíncrono (quarentena até aprovação) ou conversão/CDR antes de liberar download para recrutadores.

**Teste de regressão:**
- Revisão documental em `docs/SECURITY.md` confirmando que a limitação sem antivírus está registrada sem promessas indevidas de segurança de conteúdo.

---

### O4 — Higienização de exceções de IO, ZIP e banco em logs e respostas de erro (RISCO)

**Trecho da spec (`docs/M2_SPEC.md:22,36`):**
> `Sem PII (nome, telefone, conteúdo) nem nomes de arquivo originais nos logs; ProblemDetails sem detalhes internos.`

**Impacto:**
Operações de `IFileStorage` e `ZipArchive` lançam `IOException`, `DirectoryNotFoundException` e `InvalidDataException` contendo caminhos internos do servidor ou nomes de entradas do ZIP; repassar `ex.Message` para `ProblemDetails` ou logs operacionais vazaria estrutura do filesystem ou conteúdo do arquivo do usuário.

**Correção sugerida:**
- Retornar sempre mensagens estáticas genéricas em `400`/`500` `ProblemDetails` para falhas de validação/upload/storage; registrar em logs apenas códigos de erro e `Guid` de correlação/alvo, nunca `OriginalFileName`, caminho completo em disco nem payload do candidato.

**Teste de regressão:**
- Forçar erro de arquivo corrompido (ZIP/DOCX truncado) e verificar que a resposta `400` `application/problem+json` não contém stack trace, caminhos do sistema de arquivos, nomes de classes de exceção nem `OriginalFileName`.
