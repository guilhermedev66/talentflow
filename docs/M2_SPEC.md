# M2 — Candidate Profiles: spec de design

Escopo: perfil profissional global do candidato (dados pessoais, formação, experiências, cursos/certificações, competências, idiomas, links), upload privado de currículo, privacidade (visibilidade, exportação e exclusão de dados do próprio candidato). Sem endpoints de recrutador neste milestone: recrutadores só acessarão perfis via candidaturas (M4), com regras de privacidade próprias.

## Modelo (Domain, sem pacotes)
- `CandidateProfile` (Id, UserId único, FullName, Headline, Summary, Phone?, City?, State?, Country?, DateOfBirth NÃO coletado, Visibility, CreatedAt, UpdatedAt, RowVersion/xmin para concorrência otimista). 1:1 com usuário; criado sob demanda por `PUT /api/candidates/me/profile`.
- Coleções filhas, todas com `CandidateProfileId` e limites: `Education` (máx 20), `WorkExperience` (máx 30), `Certification` (máx 30), `Skill` (máx 50, nome único por perfil case-insensitive), `LanguageProficiency` (máx 15; nível enum), `ProfessionalLink` (máx 10; só http/https; tipo enum).
- `ResumeFile` (Id, CandidateProfileId, OriginalFileName sanitizado só para exibição, StorageKey aleatório GUID, ContentType detectado, SizeBytes, Sha256, UploadedAt, IsCurrent, DeletedAt?). Máx 5 arquivos ativos por candidato.
- Não coletar atributos sensíveis desnecessários (data de nascimento, gênero, raça, foto, estado civil, deficiência, religião). Campos de texto livre têm tamanho máximo e são tratados como dados do usuário (sem HTML).
- `DataRequest` (Id, UserId, Type: Export | Deletion, Status, RequestedAt, CompletedAt?).

## Regras de segurança (obrigatórias, aprendidas no M1)
1. **Ownership**: tudo sob `/api/candidates/me/...` resolve o perfil SOMENTE pelo `sub` do token (sessão validada). Nenhum endpoint aceita `candidateId`/`userId` do cliente para decidir dono. Acesso a recurso filho de outro candidato (id manipulado) retorna **404**.
2. **Quem pode**: apenas usuários autenticados com role global `Candidate` (o padrão). Membros de organização também são Candidates globais e podem ter perfil; staff NÃO ganha acesso a perfis de terceiros por isso.
3. **Sem endpoint público de perfil.** Nenhuma listagem/busca de candidatos neste milestone.
4. **Upload**: limite 5 MB (rejeitar por Content-Length e por bytes lidos; `RequestSizeLimit` + `FormOptions`); allowlist PDF, DOCX (opcional DOC não); validar por **magic bytes** (PDF `%PDF-`; DOCX zip `PK` + estrutura `[Content_Types].xml`/`word/`), ignorar Content-Type e extensão enviados; nome de armazenamento = GUID gerado no servidor, nunca derivado do nome enviado (anti path traversal); nome original sanitizado (remover separadores, controles, limitar 100 chars); rejeitar zip-bomb (limite de tamanho descomprimido/entradas ao inspecionar DOCX); armazenar fora de qualquer pasta servida estaticamente, via abstração `IFileStorage` (implementação local em disco configurável; sem URL pública). Download apenas via endpoint autenticado do dono, com `Content-Disposition: attachment`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`. Sem antivírus real: documentar como limitação (não afirmar que arquivos são seguros).
5. **Concorrência**: edição do perfil com `If-Match`/RowVersion (xmin) → 412/409 em conflito; limites de coleção verificados dentro de transação.
6. **Privacidade**: `Visibility` (Private padrão | VisibleToApplied). No M2 só armazenar e expor ao dono; a aplicação da visibilidade a recrutadores é regra do M4 e fica documentada em docs/DOMAIN_RULES.md.
7. **Exportação**: `POST /api/candidates/me/data-export` gera JSON com os dados do próprio candidato (perfil, filhos, metadados de currículos; sem bytes) — síncrono, apenas do dono, `no-store`. **Exclusão**: `POST /api/candidates/me/deletion-request` registra pedido (DataRequest) e **não apaga imediatamente**: executa anonimização/remoção do perfil, arquivos e revoga sessões após confirmação por senha na mesma chamada (`password` obrigatório) e período de graça documentado; implementar a execução `DELETE /api/candidates/me` apenas se couber, caso contrário registrar como pendência para M8 (retenção). Não prometer conformidade integral com a LGPD.
8. **Validação**: FluentValidation (ou equivalente já usado) para todos os DTOs: tamanhos, datas coerentes (início ≤ fim, não futuras para formação concluída), URLs http/https, enums; rejeitar `javascript:`/`data:`. Mass assignment: DTOs explícitos sem `Id`, `UserId`, `ProfileId`, `IsCurrent` etc.
9. **Rate limiting**: upload (ex.: 10/h por usuário + teto por IP encadeado, decidido por metadata/nome de política, NUNCA por comparação literal de path), exportação (3/h), exclusão (3/dia).
10. **Logs/auditoria**: AuditEvent para upload, remoção de currículo, exportação, pedido de exclusão. Sem PII (nome, telefone, conteúdo) nem nomes de arquivo originais nos logs; ProblemDetails sem detalhes internos.
11. Erros 404 para recursos de outro dono, sempre em `application/problem+json` com o mesmo formato do restante da API.

## Endpoints (todos `[Authorize]`, role Candidate)
- `GET/PUT /api/candidates/me/profile` (PUT com If-Match)
- `GET/POST /api/candidates/me/education` · `PUT/DELETE .../education/{id}` (idem `experiences`, `certifications`, `skills`, `languages`, `links`)
- `POST /api/candidates/me/resumes` (multipart) · `GET .../resumes` · `GET .../resumes/{id}/download` · `DELETE .../resumes/{id}` · `POST .../resumes/{id}/set-current`
- `POST /api/candidates/me/data-export` · `POST /api/candidates/me/deletion-request`

## Critérios de aceitação (testes reais com PostgreSQL via Testcontainers)
- IDOR: candidato B recebe 404 em GET/PUT/DELETE de qualquer filho/currículo do candidato A; ids manipulados no body são ignorados.
- Sem token → 401; usuário sem perfil recebe 404/estado vazio previsto (documentar).
- Upload: PDF válido aceito; arquivo > 5 MB rejeitado (413/400); executável renomeado `.pdf`, HTML/SVG/ZIP com Content-Type forjado e DOCX adulterado rejeitados; nome `../../x.pdf` não escapa do storage; zip-bomb rejeitado; limite de 5 arquivos; download de outro dono → 404; headers de download corretos.
- Concorrência: duas edições com o mesmo If-Match → uma 200 e outra 412/409; limites de coleção respeitados sob concorrência.
- Validação: URLs inválidas, datas incoerentes, tamanhos estourados → 400 Problem Details sem eco de dados sensíveis.
- Exportação contém apenas dados do dono; exclusão exige senha; ambas auditadas.
- Rate limits retornam 429 problem+json; variações de path (barra final/caixa) não contornam.
- Migration aplica em banco limpo e sobre o schema do M1.
- Testes de arquitetura continuam passando (Domain sem pacotes).

## Papéis
Claude Backend Fallback implementa; Antigravity escreve testes adversariais independentes e depois revisa o código de segurança; Codex QA/Backend ficam como reserva (limite semanal baixo); Orchestrator integra e valida. Cada agente edita só os arquivos da própria tarefa.

## Decisões pós-revisão de segurança (docs/security/M2_DESIGN_REVIEW.md) — VINCULANTES
A regra 7 acima é SUBSTITUÍDA por esta seção onde houver conflito. Para I1–I7 e O1–O4, as "Correção sugerida" e "Teste de regressão" do relatório são vinculantes, com os valores abaixo.
- **B1 (exclusão)**: `POST /api/candidates/me/deletion-request` exige `password` validada por `SignInManager.CheckPasswordSignInAsync(..., lockoutOnFailure: true)` (falha => 401 genérico, sem criar DataRequest). Cria no máximo UM `DataRequest` Pending por usuário (repetição = 200 com o mesmo pedido; idempotente), com `ScheduledFor = agora + 14 dias`. NÃO apaga nem anonimiza nada no M2; NÃO revoga sessões; perfil continua editável. `DELETE /api/candidates/me/deletion-request` cancela o pedido pendente. A execução destrutiva (anonimização, remoção de arquivos, tratamento de usuários que são OrganizationAdmin com FKs Restrict) fica para o M8 e é registrada em docs/ROADMAP.md. Documentar que CandidateProfile/ResumeFile são distintos da conta ApplicationUser.
- **Exportação** também exige `password` pela mesma via (com lockout) e usa DTO de allowlist explícita (nunca serializar entidades).
- **I1 (upload)**: DOCX: ≤200 entradas, ≤25 MB descomprimidos medidos lendo o stream (não confiar em Length), razão ≤100:1, rejeitar nomes com `..`/absolutos, rejeitar `word/vbaProject.bin`, exigir `word/document.xml` e content-type estrito de docx em `[Content_Types].xml`, XmlReader com `DtdProcessing.Prohibit`, `XmlResolver=null`. PDF: `%PDF-1.` ou `%PDF-2.` no offset 0 e `%%EOF` nos últimos 1024 bytes. Request limit = 5 MB + 64 KB. Gravar no storage só após validação; cleanup best-effort se a transação falhar; DELETE marca DeletedAt e remove o binário após commit. Limite de 5 arquivos serializado por lock da linha do perfil.
- **I2**: download com nome fixo `resume-{id}.pdf|docx` montado via ContentDispositionHeaderValue (nunca o nome original), `attachment`, `nosniff`, `Content-Security-Policy: sandbox; default-src 'none'`, `Cache-Control: no-store`; `Cache-Control: no-store` em TODA resposta de `/api/candidates/**`.
- **I3**: `PUT /profile` sem perfil existente cria (sem If-Match); com perfil existente exige `If-Match` (ausente => 428; desatualizado => 412). Coleções e limites sob lock da linha do perfil (`SELECT ... FOR UPDATE`) na mesma transação; `set-current` idem.
- **I5**: links só http/https, ≤2048 chars, sem userinfo; o servidor NUNCA busca a URL. Texto livre: sem caracteres de controle, tamanhos máximos por campo, tratado como texto puro (escape é responsabilidade do frontend, documentado).
- **I6**: rate limit por usuário + teto encadeado por IP, decidido por metadata/nome de política (NUNCA path literal): upload 10/h, export 3/h, deletion 3/dia, download 60/h, mutações de perfil 120/min.
- **I7**: query filter global exclui ResumeFile com DeletedAt; filhos sempre consultados via ProfileId resolvido pelo `sub`; PlatformAdmin NÃO tem acesso especial a dados de candidatos.
- **O1** idempotência/auditoria de falhas de senha e set-current; **O2** IFileStorage com containment de caminho (GUID, Path.GetFullPath dentro da raiz, rejeitar links simbólicos) e raiz fora de wwwroot; **O3** sem antivírus: limitação documentada em docs/SECURITY.md; **O4** nenhuma mensagem de exceção de IO/ZIP/DB nas respostas ou logs.
