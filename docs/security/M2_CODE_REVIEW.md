# M2 — Revisão de código de segurança

**Escopo:** revisão independente somente leitura da implementação do milestone M2 no working tree (`src/TalentFlow.Domain/Candidates/*`, `src/TalentFlow.Application/Candidates/*`, `src/TalentFlow.Infrastructure/Storage/LocalFileStorage.cs`, `src/TalentFlow.Infrastructure/Persistence/ApplicationDbContext.cs`, `src/TalentFlow.Infrastructure/Migrations/20261130135351_AddCandidateProfilesM2.cs`, `src/TalentFlow.Api/Controllers/Candidate*.cs`, `src/TalentFlow.Api/Program.cs`, `docs/SECURITY.md`, `docs/API_CONTRACTS.md` e `docs/DOMAIN_RULES.md`), confrontando com `docs/M2_SPEC.md` (incluindo "Decisões pós-revisão") e `docs/security/M2_DESIGN_REVIEW.md`. Nenhum comando `dotnet build`/`test` foi executado nesta revisão.

## Resumo por severidade

- **BLOCKER:** 0
- **IMPORTANT:** 2 — **I1** (entradas duplicadas / colisão de caixa no Central Directory permitem contornar a validação estrita de `[Content_Types].xml` e XXE/macros) e **I2** (divergência não verificada entre Local File Header e Central Directory, `DataStart..CompressedSize` sem checar sobreposição/`cdOffset` e ausência de rejeição de ZIP multi-disco).
- **OPTIONAL:** 4 — **O1** (RTLO/bidi em nomes de entrada ZIP e regras case-sensitive/incompletas em `HasStrictDocxContentType`), **O2** (alocações LOH de até ~15 MB por upload de 5 MB em `CandidateResumesController` + `ResumeContentValidator`), **O3** (`Storage:Root` obrigatório apenas em `Production` e hardening de symlinks/permissões em `LocalFileStorage`), e **O4** (endpoints `GET` sem rate limit, ETag fraco `W/` em `If-Match`, `DuplicateAsync` redundante e pequenos desvios em `docs/SECURITY.md`/`docs/API_CONTRACTS.md`).
- **RISCO (condicionais / residuais):** 2 — **R1** (arquivos aninhados `word/embeddings/*.zip`/`.bin` dentro de DOCX válidos) e **R2** (janela distribuída de commit PostgreSQL vs filesystem local em `CandidateResumesController`).

---

## Matriz de verificação dos 8 eixos de revisão

| Eixo revisado | Status | Evidência (`arquivo:linha`) |
|---|---|---|
| **(1) `ResumeContentValidator` (robustez pós-ADV-004)** | PARCIAL (**I1**, **I2**, **O1**, **O2**, **R1**) | `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:21-198`: `Inflate()` (`:155-172`) usa `DeflateStream` próprio sem passar `uncompressedSize` (corrige o truncamento de `ZipArchiveEntry.Open()` do ADV-004); rejeita métodos fora de `0`/`8` (`:69`), encriptação e sentinelas ZIP64 (`:70,114,131`), trailing data após comentário EOCD (`:113`), `vbaProject` (`:68`), `..`/barra invertida/absolutos (`:65-66`) e DTD/XXE com BOM respeitado via `MemoryStream` (`:176-183`, corrige ADV-003). Porém possui **2 contornos reais de parser ZIP** (**I1**, **I2**). |
| **(2) Ownership / IDOR em todos os controllers** | OK | `src/TalentFlow.Api/Controllers/CandidateControllerBase.cs:16-18,23,28-42` (`[Authorize(Roles = "Candidate")]`, `UserId()` apenas de `sub`); `CandidateProfileController.cs:14-15,22,36`; `CandidateCollectionsController.cs:107,126,145,164,187,210` (predicado composto `Id == id && CandidateProfileId == p`); `CandidateResumesController.cs:114,134,151`; `CandidateDataRightsController.cs:41,84,109`. Zero IDs de dono aceitos do cliente; `404` uniforme. |
| **(3) `IFileStorage` (`LocalFileStorage` + upload/delete)** | OK (com **O3**, **R2**) | `src/TalentFlow.Infrastructure/Storage/LocalFileStorage.cs:14-58`: rejeita vazio, `wwwroot` case-insensitive (`:18-20`), symlink no root e no arquivo (`:22,35`), `Guid.Empty`, e valida `Path.GetFullPath` com prefixo `_root + DirectorySeparatorChar` (`:48-55`). `FileMode.CreateNew` evita sobrescrita (`:28`). `CandidateResumesController.cs:56-95,130-142`: valida antes de gravar, cleanup best-effort em falha (`:82,88,93,165-170`), `DELETE` remove binário somente após `tx.CommitAsync` (`:140-141`). |
| **(4) Transações, locks, limites e `If-Match`/`xmin`** | OK (com **O4**) | `CandidateProfileController.cs:35-79` (`LockProfileAsync` com `SELECT *, xmin ... FOR UPDATE`, `428` sem `If-Match`, `412` stale/malformado, `409` em corrida de criação); `CandidateCollectionsController.cs:39-84` (todas as mutações e contagens sob `LockProfileAsync`); `CandidateResumesController.cs:60-65,148-163` (limite de 5 arquivos e `set-current` sob `LockProfileAsync` + índice parcial `IX_ResumeFiles_OneCurrentPerProfile`). Sem ciclos de deadlock com M1. |
| **(5) Exportação, exclusão e auditoria sem PII** | OK | `CandidateDataRightsController.cs:20-139`: ambas exigem `password` via `CheckPasswordSignInAsync(..., lockoutOnFailure: true)` (`:124-134`); exportação usa DTO de allowlist explícita sem `StorageKey`/deletados/hashes (`:23-34,51-68`); `deletion-request` idempotente (1 `Pending`, `ScheduledFor = now + 14d`, cancelável via `DELETE`); `AuditEvent` em todas as ações (inclusive falhas de senha) grava apenas `ActorUserId`, ação, `TargetId` GUID e IP — sem PII, senha nem `OriginalFileName`. |
| **(6) Rate limits por metadata, `DeletedAt`, `PlatformAdmin`** | OK (com **O4**) | `src/TalentFlow.Api/Program.cs:145-152,218-234`: todas as políticas M2 (incluindo `candidate-deletion-cancel`, corrigindo ADV-001) usam `AddUserOrIpPolicy` via `EnableRateLimitingAttribute` metadata no `GlobalLimiter` encadeado, sem interferir em `/api/auth/*`. `ApplicationDbContext.cs:158` aplica query filter global `DeletedAt == null` em `ResumeFile`; `LayerDependencyTests.cs:60-92` bloqueia `IgnoreQueryFilters` fora de `MembershipQueries.cs`. `PlatformAdmin` recebe `403` (`CandidateControllerBase.cs:17`). `Cache-Control: no-store` em todo `/api/candidates/**` (`Program.cs:173-174`). |
| **(7) Logs / erros sem PII ou exceções internas** | OK | Zero chamadas `ILogger`/`Console` em todo o código M2; `CandidateControllerBase.cs:48-49` e `TextRules.cs:5-86` nunca ecoam valores submetidos; `CandidateResumesController.cs:51-54,86-95,173-174,182-195` (`NoFormModelBindingAttribute` + `InvalidDataException` → `413`, corrigindo ADV-002) retorna apenas mensagens estáticas genéricas sem detalhes de ZIP/XML/IO/DB nem `OriginalFileName`. |
| **(8) Migration M2 e fidelidade de `docs/SECURITY.md`** | OK (com **O4**) | `20261130135351_AddCandidateProfilesM2.cs:12-319`: `xmin` `rowVersion: true`, FKs `Restrict` para `AspNetUsers` em `CandidateProfiles` e `DataRequests`, FKs `Cascade` dos 7 filhos para `CandidateProfiles`, índices únicos em `UserId`, `StorageKey`, `(CandidateProfileId, NormalizedName/NormalizedLanguage)`, parciais `IX_ResumeFiles_OneCurrentPerProfile` e `IX_DataRequests_OnePendingDeletionPerUser`; `Down()` reversível. `docs/SECURITY.md:29-55` fiel no geral, com pequenos ajustes após **I1**/**I2** e `candidate-deletion-cancel`. |

---

## BLOCKER

Nenhum finding `BLOCKER` confirmado no working tree atual (nenhuma falha de isolamento entre usuários, escalação de privilégio, RCE ou vazamento de credenciais/PII; os dois contornos do parser ZIP abaixo ocorrem em uploads cujo download no M2 é restrito ao próprio autor com `attachment` + `nosniff` + `CSP: sandbox`, mas são `IMPORTANT` prioritários antes do fechamento do M2 / entrada no M4).

---

## IMPORTANT

### I1 — Entradas duplicadas e colisão de caixa no Central Directory permitem contornar a validação estrita de `[Content_Types].xml` (macros / XXE) em `ResumeContentValidator`

**Evidência:**
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:59-89`:
  ```csharp
  61: byte[]? contentTypes = null;
  62: foreach (var entry in entries)
  63: {
  ...
  79:     var keep = name == "[Content_Types].xml";
  80:     if (keep && entry.UncompressedSize > 1024 * 1024) return false;
  81:     var real = Inflate(content, dataStart, entry, keep, out var data);
  ...
  85:     if (name == "word/document.xml") hasDocument = true;
  86:     if (keep) contentTypes = data;
  87: }
  ...
  89: return hasDocument && contentTypes is not null && HasStrictDocxContentType(contentTypes);
  ```
- Não há verificação de unicidade de nomes de entrada no Central Directory (`HashSet<string>` com `StringComparer.OrdinalIgnoreCase`).
- Se o arquivo ZIP contiver **duas** entradas chamadas `[Content_Types].xml`, a linha 86 sobrescreve `contentTypes` silenciosamente com a **segunda** entrada, e `HasStrictDocxContentType` (`:89`) inspeciona apenas a última — ignorando completamente a primeira (que pode conter content-type `.docm` macro-enabled, DTD/XXE ou template externo).
- Além disso, as comparações em `:79` (`name == "[Content_Types].xml"`), `:85` (`name == "word/document.xml"`) e `:190` (`part == "/word/document.xml"`) são case-sensitive, permitindo coexistência de `[content_types].xml` ou `WORD/document.xml` sem rejeição (colisão em sistemas/extractors case-insensitive).

**Impacto:**
Um atacante pode enviar um DOCX com duas entradas `[Content_Types].xml` (1ª maliciosa com DTD/XXE ou content-type macro-enabled, 2ª limpa) e passar com `201 Created`; parsers ZIP que adotam semântica *first-wins* lerão a primeira entrada não validada.

**Correção sugerida:**
- Manter um `HashSet<string>(StringComparer.OrdinalIgnoreCase)` dentro de `IsDocx`: rejeitar imediatamente qualquer arquivo que contenha nomes de entrada duplicados (ignorando caixa).
- Comparar `[Content_Types].xml` e `word/document.xml` com `StringComparison.OrdinalIgnoreCase` (garantindo ainda existência de exatamente uma ocorrência canônica) e rejeitar em `HasStrictDocxContentType` qualquer `<Override>` ou `<Default>` cujo `ContentType` contenha `macroEnabled` ou `vbaProject`.

**Teste de regressão:**
- Criar DOCX com duas entradas `[Content_Types].xml` (1ª com `macroEnabled.main+xml` ou `<!DOCTYPE ...>`, 2ª válida) → deve retornar `400`.
- Criar DOCX com `[Content_Types].xml` + `[content_types].xml` (ou duas `word/document.xml`) → deve retornar `400`.

---

### I2 — Divergência entre Local File Header e Central Directory, faixas de bytes não verificadas (sobreposição / `cdOffset`) e ZIP multi-disco não rejeitados em `ResumeContentValidator`

**Evidência:**
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:138-152` (`TryGetLocalData`):
  - Valida apenas `method` (`h + 8`) e `name` (`h + 30..`), **sem verificar**:
    1. `localFlags` (`h + 6`) contra `cdFlags` (`pos + 8`), incluindo o bit de encriptação `(localFlags & 1) != 0` e o bit de data descriptor `(localFlags & 8) != 0`;
    2. `localCrc32` (`h + 14`), `localCompressedSize` (`h + 18`) e `localUncompressedSize` (`h + 22`) contra o Central Directory quando o bit 3 (data descriptor) está `0` (e que sejam `0` quando o bit 3 está `1`);
    3. que `start + entry.CompressedSize <= cdOffset` (`:148` verifica apenas `> data.Length`, permitindo que o payload comprimido se sobreponha ao próprio Central Directory ou a outras entradas);
    4. `TryGetLocalData` nem sequer é chamado para entradas de diretório (`name.EndsWith('/')` em `:72`).
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:109-115` (`TryReadCentralDirectory`):
  - Não valida os campos do EOCD para arquivos multi-disco (`diskNumber` em `eocd + 4 == 0`, `cdStartDisk` em `eocd + 6 == 0`, `entriesOnThisDisk` em `eocd + 8 == count`).
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:155-172` (`Inflate`):
  - Não verifica o `CRC-32` real dos bytes descompactados contra o cabeçalho (nem que o stream Deflate consumiu todo o intervalo `CompressedSize` sem bytes extras anexados).

**Impacto:**
Permite divergência entre o que `ResumeContentValidator` lê (via Central Directory) e o que descompactadores em streaming leem (via Local File Header): por exemplo, um atacante pode declarar `CompressedSize = 10` no Central Directory (com 10 bytes benignos) e `CompressedSize = 26000` / `UncompressedSize = 26 MB` no Local File Header apontando para um stream Deflate malicioso contíguo, ou contrabandear payloads em faixas sobrepostas ao Central Directory / com bit de encriptação divergente.

**Correção sugerida:**
- Em `TryReadCentralDirectory`: rejeitar se `diskNumber != 0 || cdStartDisk != 0 || entriesOnThisDisk != count` e expor `cdOffset`, `flags` e `crc32` em `ZipEntryInfo`.
- Em `TryGetLocalData`: validar `localFlags == entry.Flags`, rejeitar se `(localFlags & 1) != 0`; quando `(localFlags & 8) == 0`, exigir `localComp == entry.CompressedSize && localUncomp == entry.UncompressedSize && localCrc == entry.Crc32`; quando `(localFlags & 8) != 0`, exigir `localComp == 0 && localUncomp == 0 && localCrc == 0`; exigir `start + entry.CompressedSize <= cdOffset` (não `data.Length`); rastrear intervalos `[h, start + entry.CompressedSize)` para rejeitar **sobreposição** entre entradas; validar também Local File Header de entradas de diretório.
- Em `Inflate`: calcular `System.IO.Hashing.Crc32` (ou CRC32 simples em memória, mantendo Domain sem pacotes — `ResumeContentValidator` vive em Application) sobre os bytes realmente lidos e exigir igualdade com `entry.Crc32` (rejeitando entradas corrompidas ou truncadas).

**Teste de regressão:**
- DOCX onde o Local File Header declara `CompressedSize`/`UncompressedSize` ou `flags` divergentes do Central Directory (com data descriptor bit = 0) → `400`.
- DOCX com duas entradas apontando para o mesmo `LocalOffset` (sobreposição de dados) ou com `start + CompressedSize > cdOffset` → `400`.
- DOCX com EOCD multi-disco (`diskNumber = 1`) ou CRC-32 adulterado → `400`.
- Controle positivo: DOCX válido gerado em modo streaming com Data Descriptor (bit 3 = 1, tamanhos `0` no Local Header e reais no Central Directory) → `201`.

---

## OPTIONAL

### O1 — Caracteres bidi/RTLO permitidos em nomes de entrada ZIP e checagem incompleta de `<Default>`/`<Override>` em `HasStrictDocxContentType`

**Evidência:**
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:66`: verifica `name.Any(char.IsControl)`, que em .NET retorna `false` para caracteres Unicode de controle bidirecional (`U+202E` RTLO, categoria `Format`, diferente de `TextRules.IsBidiControl` em `TextRules.cs:85`).
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:185-196`: checa apenas `<Override PartName="/word/document.xml">` (case-sensitive), sem rejeitar outros `<Override>`/`<Default>` declarando `macroEnabled` ou `vbaProject` (ex.: `Extension="bin" ContentType="application/vnd.ms-office.vbaProject"`).

**Correção sugerida:**
- Rejeitar caracteres bidi (`U+200E`, `U+200F`, `U+202A..U+202E`, `U+2066..U+2069`) em nomes de entrada ZIP; em `HasStrictDocxContentType`, comparar `PartName` com `StringComparison.OrdinalIgnoreCase` e rejeitar qualquer `ContentType` que contenha `macroEnabled` ou `vbaProject`.

---

### O2 — Alocação de 5 MB na LOH por upload (até ~15 MB para DOCX)

**Evidência:**
- `src/TalentFlow.Api/Controllers/CandidateResumesController.cs:43-49`: aloca `var temp = new byte[5 * 1024 * 1024 + 1]` na Large Object Heap mesmo para um upload de 10 bytes, e na linha 49 copia `total` bytes para um segundo array `buffer`.
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:34`: chama `content.ToArray()` ao validar DOCX, criando uma terceira cópia de até 5 MB.

**Impacto:**
Não configura DoS crítico isoladamente (mitigado por `candidate-upload`: 10/h por usuário, 30/h por IP), mas multiplica por ~3× o uso de LOH sob uploads simultâneos (30 uploads de 5 MB = ~450 MB de LOH).

**Correção sugerida:**
- Ler em `MemoryStream` com capacidade inicial moderada (ex.: `Math.Min((int)file.Length, 256 * 1024)`) ou `ArrayPool<byte>.Shared`, limitando a 5 MB, e expor sobrecarga `ResumeContentValidator.Validate(byte[] content)` para evitar a terceira cópia em `IsDocx`.

---

### O3 — `Storage:Root` obrigatório apenas em `Production` (não em `Staging`) e hardening de `LocalFileStorage`

**Evidência:**
- `src/TalentFlow.Api/Program.cs:60-67`: falha no startup apenas se `builder.Environment.IsProduction()` (diferente de `AllowedHosts` em `:31`, que exige `!IsDevelopment() && !testing`), deixando `Staging` cair silenciosamente em `ContentRootPath/.storage`.
- `src/TalentFlow.Infrastructure/Storage/LocalFileStorage.cs:21-37`: checa `IsLink` apenas no diretório folha `_root` (não em diretórios ancestrais), cria arquivos com permissão padrão do umask (sem `UnixFileMode` restritivo em Linux), e possui janela TOCTOU local entre `IsLink` (`:35`) e `new FileStream` (`:36`) em cenário de atacante com escrita local no volume.

**Correção sugerida:**
- Exigir `Storage:Root` explícito para `!builder.Environment.IsDevelopment() && !testing` (igual a `AllowedHosts`) e, ao migrar para produção/M8, substituir por object storage privado com criptografia em repouso (já planejado em `docs/SECURITY.md:52`).

---

### O4 — Hardening secundário em endpoints de leitura, `If-Match` fraco e atualização menor da documentação

**Evidência:**
- `CandidateProfileController.cs:19`, `CandidateCollectionsController.cs:27` e `CandidateResumesController.cs:99`: endpoints `GET` de perfil/coleções/listagem de currículos não possuem `[EnableRateLimiting]` (apenas `download` e mutações possuem).
- `CandidateProfileController.cs:87`: `TryParseETag` remove prefixo `W/` e aceita ETags fracos em `If-Match` (RFC 9110 §13.1.1 exige comparação forte em `If-Match`).
- `CandidateCollectionsController.cs:62-65`: `Replace` executa `DuplicateAsync` duas vezes (antes e depois de `Apply`).
- `docs/API_CONTRACTS.md:103` e `docs/SECURITY.md:46`: não mencionam a política dedicada `candidate-deletion-cancel` (`3/dia`, `10/dia` IP) introduzida em `Program.cs:148` e `CandidateDataRightsController.cs:106` (embora o isolamento de cota entre criar e cancelar pedido seja benéfico); `docs/SECURITY.md:40` deve ser revisado após corrigir **I1**/**I2**.

---

## RISCO (condicionais / residuais)

### R1 — Arquivos aninhados (`.zip`, `.bin`, `.exe`, `word/embeddings/*`) dentro de DOCX válidos (RISCO)

**Evidência:**
- `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:62-87` inspeciona apenas o ZIP externo do pacote OOXML; um arquivo `.zip` ou objeto OLE armazenado sem compressão (`Method = 0`) em `word/embeddings/payload.zip` dentro de um DOCX de até 5 MB é aceito.

**Impacto potencial:**
No M2 o download é restrito ao próprio autor (risco contido), mas quando recrutadores baixarem currículos no M4, objetos embutidos podem carregar malware ou zip-bombs aninhados. Já parcialmente reconhecido na limitação sem antivírus/CDR em `docs/SECURITY.md:51`; considerar rejeitar entradas `word/embeddings/` ou extensões binárias/compactadas (`.zip`, `.exe`, `.dll`, `.js`, `.vbs`, `.ps1`, `.bin`) antes do M4.

---

### R2 — Janela de consistência distribuída entre PostgreSQL e disco local em `Upload` e `Delete` (RISCO)

**Evidência:**
- `src/TalentFlow.Api/Controllers/CandidateResumesController.cs:76-95,139-141`: no upload, `storage.SaveAsync` ocorre antes de `tx.CommitAsync` com cleanup best-effort no `catch`; no delete, `storage.DeleteAsync` ocorre após `tx.CommitAsync` (silenciando `IOException`/`UnauthorizedAccessException` em `LocalFileStorage.cs:43-44`).

**Impacto potencial:**
Em falha de rede exatamente no ACK de `CommitAsync`, o `catch` pode apagar o arquivo em disco para uma linha já commitada (download retorna `404` de forma segura, sem erro 500); em falha transitória de I/O no `DeleteAsync`, o binário permanece órfão em disco até limpeza operacional. Aceitável para M2 single-instance; requer job de reconciliação / object storage no M8.


---

## Reverificação

**Escopo:** reverificação independente somente leitura (sem `dotnet build`/`test`) das correções aplicadas em `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs`, `src/TalentFlow.Api/Program.cs`, `docs/SECURITY.md` e `docs/API_CONTRACTS.md` para `I1`, `I2`, `O1` e `O3`, incluindo análise específica de Data Descriptors, CRC-32/Deflate, ZIP64/EOCD, controle positivo streaming e risco de falsos positivos em DOCX reais.

### Tabela de reverificação (`finding -> status`)

| Finding | Status | Evidência (`arquivo:linha`) | Teste que cobre |
|---|---|---|---|
| **I1** (Entradas duplicadas / colisão de caixa no Central Directory) | **CORRIGIDO** | `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:60,71,85,92-93,248-263` (`HashSet<string>(OrdinalIgnoreCase)` rejeita duplicatas exatas e por caixa; `[Content_Types].xml` e `word/document.xml` comparados case-insensitively; `mainParts == 1`). | `tests/TalentFlow.IntegrationTests/Adversarial/M2/ZipParserDifferentialTests.cs:56-109` (`Duplicate_content_types_with_malicious_first_entry_must_be_rejected_400`, `Case_insensitive_duplicate_entry_names_must_be_rejected_400`). |
| **I2** (LFH vs CD, sobreposição, `cdOffset`, multi-disco, CRC-32) | **CORRIGIDO** *(ressalvas menores em **N1**, **N2**)* | `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:76-79,89,96-98,125-136,161-236` (EOCD single-disk; LFH exige igualdade de `flags`, `method`, `name` e `crc`/`comp`/`uncomp` salvo bit 3 streaming; `end <= cdOffset`; faixas ordenadas rejeitam sobreposição inclusive de diretórios; CRC-32 IEEE calculado sobre os bytes inflados). | `tests/TalentFlow.IntegrationTests/Adversarial/M2/ZipParserDifferentialTests.cs:112-211` (6 testes `M2-CR-I2`) + `:32-52` (controle positivo streaming). |
| **O1** (RTLO/bidi em nomes ZIP e `Default`/`Override` `macroEnabled`/`vbaProject`) | **CORRIGIDO** | `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:69,110,251-263` (`IsBidiControl` bloqueia `U+200E..U+200F`, `U+202A..U+202E`, `U+2066..U+2069`; `HasStrictDocxContentType` rejeita `macroEnabled` e `vbaProject` em `Default` e `Override` e compara `/word/document.xml` case-insensitively). | `tests/TalentFlow.IntegrationTests/Adversarial/M2/ZipParserDifferentialTests.cs:215-256` (2 testes `M2-CR-O1`). |
| **O3** (`Storage:Root` obrigatório em `Staging` e fora de Dev/Testing) | **PARCIAL** *(guarda de `Staging` corrigida; sem teste)* | `src/TalentFlow.Api/Program.cs:58-72` (fallback apenas para `Testing` e `Development`; `Production`, `Staging` e demais ambientes falham no startup se `Storage:Root` estiver ausente); `docs/SECURITY.md:42` e `docs/API_CONTRACTS.md:103-104` atualizados (`candidate-deletion-cancel` também documentado). | **Nenhum teste automatizado** em `tests/` cobrindo a rejeição de `Storage:Root` ausente em `Staging`/`Production` (**N2**). *(Hardening secundário de `LocalFileStorage` — `UnixFileMode` e ancestrais symlink — permanece opcional até object storage no M8.)* |

### Análise dos pontos específicos (a)–(e)

- **(a) `rangeEnd = end + (descriptor ? 12 : 0)` (`ResumeContentValidator.cs:185-191`) e `extraLen`:**
  - **Sem falso positivo** para Data Descriptor de 16 bytes (com assinatura `PK\x07\x08`) nem para extra fields: `start = h + 30 + nameLen + extraLen` (`:185`) inclui `extraLen` integralmente; se a entrada seguinte começa em `end + 16`, a checagem `ranges[i].Start < ranges[i - 1].End` (`end + 16 < end + 12`) é falsa e o arquivo legítimo passa (assim como com descriptor sem assinatura de 12 bytes, `end + 12 < end + 12` = falso).
  - **Brecha residual menor (`N1`, OPTIONAL):** os 4 bytes adicionais do descriptor de 16 bytes não comportam um Local File Header (30 bytes), portanto não permitem sobreposição de entradas; porém `:187` checa `end > cdOffset` em vez de `rangeEnd > cdOffset` e o conteúdo do Data Descriptor em si (`crc`/`comp`/`uncomp` em `end` ou `end+4`) não é conferido contra o Central Directory.
- **(b) CRC-32 e limites sobre bytes realmente inflados, Deflate truncado e bytes extras no stream:**
  - **CRC-32 e limites reais confirmados:** `Inflate()` (`:195-216`) instancia `new DeflateStream(raw, CompressionMode.Decompress)` sem limite declarado, conta `total` e atualiza `Crc32Update` sobre os bytes efetivamente descomprimidos, interrompendo 1 byte além de `entry.UncompressedSize` (`:209`) e conferindo `real == entry.UncompressedSize` (`:88`) e `crc == entry.Crc32` (`:89`).
  - **Deflate truncado:** rejeitado (`DeflateStream` lança `InvalidDataException` capturada em `:103` ou produz `real < UncompressedSize`/CRC divergente).
  - **Bytes extras concatenados dentro de `CompressedSize` (`N2`, OPTIONAL):** `DeflateStream` encerra a leitura no bloco `BFINAL` mesmo que `raw.Position < raw.Length`, e `Inflate()` não verifica se sobraram bytes não consumidos dentro de `CompressedSize`. O impacto é baixo (arquivo limitado a 5 MB e `end <= cdOffset`, e descompactadores zlib padrão também param em `BFINAL`), mas checar consumo integral endureceria contra contrabando de bytes após `BFINAL`.
- **(c) ZIP64, comentário no EOCD e EOCD falso embutido:**
  - **EOCD com comentário / EOCD falso embutido:** o loop reverso (`:122-123`) para no último `PK\x05\x06` e exige `eocd + 22 + comment == data.Length` (`:133`), falhando fechado contra trailing data ou `PK\x05\x06` aleatório no comentário (e coincidindo com a varredura reversa de `ZipArchive`, Python `zipfile` e Info-ZIP).
  - **Lacuna entre fim do Central Directory e EOCD (`N1`, OPTIONAL):** `:135` valida `(long)cdOffset + cdSize > eocd` em vez de `!= eocd`. Embora sentinelas ZIP64 (`0xFFFF`/`0xFFFFFFFF`) sejam rejeitados em `:134,153`, permitir `cdOffset + cdSize < eocd` deixa espaço para um ZIP64 EOCD Locator (`PK\x06\x07`, 20 bytes antes de `eocd`) que leitores ZIP64-aware poderiam seguir quando presente. Trocar `>` por `!=` em `:135` elimina a divergência sem quebrar nenhum arquivo não-ZIP64.
- **(d) Controle positivo de DOCX streaming (Word/LibreOffice/Google Docs):**
  - **Continua válido:** `flags == entry.Flags` (`0x0008`), `(flags & 1) == 0`, `zeros == true` (`crc/comp/uncomp == 0` no LFH), `rangeEnd = end + 12 <= nextStart (end + 16)`, `Inflate` valida tamanho real e CRC-32 contra o CD, e `HasStrictDocxContentType` encontra `mainParts == 1` (`ZipParserDifferentialTests.cs:32-52`).
- **(e) Regressões / falsos positivos em DOCX legítimos (Word, LibreOffice, Google Docs):**
  - **Nenhuma regressão confirmada** para arquivos modernos de Word, LibreOffice e Google Docs: suporta Data Descriptor (12 ou 16 bytes, com LFH zerado ou repetindo tamanhos em `:179-181`), flags de compressão/UTF-8 (`0x0002`, `0x0004`, `0x0006`, `0x0800`), extra fields (`extraLen` em `:156,185`), timestamps distintos, entradas de diretório (`:79`) e BOM UTF-8 (`:247`). Apenas um risco remoto de compatibilidade com geradores ZIP legados que limpem o bit 3 no CD deixando-o ligado no LFH (**N3**).

### Novos problemas identificados na Reverificação

#### Contagem por severidade
- **BLOCKER:** 0
- **IMPORTANT:** 0
- **OPTIONAL:** 2 (**N1**, **N2**)
- **RISCO:** 1 (**N3**)

##### N1 (OPTIONAL) — Lacuna `cdOffset + cdSize < eocd` e validação incompleta do Data Descriptor
- **Evidência:** `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:135` usa `(long)cdOffset + cdSize > eocd` em vez de `!= eocd` (permitindo bytes ou ZIP64 EOCD Locator `PK\x06\x07` entre o fim do CD e o EOCD); `:187,190` checa `end > cdOffset` em vez de `rangeEnd > cdOffset` e não compara os campos do Data Descriptor gravados após o stream com o Central Directory.
- **Correção sugerida:** exigir `(long)cdOffset + cdSize == eocd` em `:135`, validar `rangeEnd <= cdOffset` e (quando `descriptor == true`) validar os 12 ou 16 bytes do Data Descriptor contra `entry.Crc32`/`CompressedSize`/`UncompressedSize`.

##### N2 (OPTIONAL) — Bytes extras após `BFINAL` em `Inflate()` e ausência de teste de startup para `Storage:Root`
- **Evidência:** `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:195-216` não checa se `raw` foi integralmente consumido após `DeflateStream` atingir `BFINAL`; `src/TalentFlow.Api/Program.cs:64-69` (exigência de `Storage:Root` em `Staging`/`Production`) ainda não tem teste automatizado de startup em `tests/`.
- **Correção sugerida:** adicionar teste de startup garantindo falha quando `Storage:Root` está ausente em `Staging`/`Production`, e opcionalmente rejeitar streams Deflate com bytes não consumidos excedentes em `CompressedSize`.

##### N3 (RISCO) — Rejeição de geradores ZIP legados com divergência de bit 3 entre LFH e CD
- **Evidência:** `src/TalentFlow.Application/Candidates/ResumeContentValidator.cs:174` exige `flags == entry.Flags`. Geradores modernos (Word, LibreOffice, Google Docs) mantêm ambos iguais; apenas ferramentas ZIP muito antigas que limpem o bit 3 no CD após escrever o LFH seriam rejeitadas com `400` (comportamento fail-closed aceitável).
