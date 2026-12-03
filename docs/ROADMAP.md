# Roadmap

Status: PASS / FAIL / NOT RUN / BLOCKED. Só marcar PASS com evidência executada.

| Milestone | Status | Critérios de aceitação |
|---|---|---|
| M0 Foundation | PASS (2026-11-30) | solução builda; testes de arquitetura passam; compose válido; CI inicial; ADRs; docs |
| M1 Identity & Orgs | PASS com ressalvas (2026-11-30) | registro/login JWT + refresh; memberships; roles; isolamento por tenant com teste adversarial |
| M2 Candidate Profiles | PASS com ressalvas (2026-11-30) | CRUD de perfil; upload validado; privacidade |
| M3 Jobs | PASS com ressalvas (2026-11-30) | máquina de estados da vaga; busca/filtros |
| M4 Applications | PASS com ressalvas (2026-11-30) | sem duplicidade (índice único); concorrência; desistência |
| M5 Pipeline | PASS com ressalvas (2026-12-01) | transições validadas; histórico; audit |
| M6 Assessments | PASS com ressalvas (2026-12-01) | questionários versionados e imutáveis; atribuição; cronômetro no servidor; nota só informativa |
| M7 Interviews, Notifications & Convites | IMPLEMENTADO (2026-12-02), gate de segurança PENDENTE (testes adversariais independentes + revisão de código) | conflito de horário por restrição GiST; outbox; convite com aceite explícito (POST /members removido) |
| M8 Analytics & Admin | PASS com ressalvas (2026-12-02) | métricas só de dados reais; exclusão/anonimização; retenção; storage criptografado |
| M9 Hardening | PASS com ressalvas (2026-12-02) | regressão, segurança, performance; CI; ClamAV real; backup/restore |
| M10 Angular | PASS com ressalvas (2026-12-02) | portais + E2E Playwright |
| M11 Final gate + handoff | EM ANDAMENTO (2026-12-02): FRONTEND_HANDOFF.md e M11_FINAL_GATE.md escritos; falta fechamento | docs/FRONTEND_HANDOFF.md |

## Evidência M0
- `dotnet build`: 0 erros. `dotnet test`: Unit 1/1, Architecture 7/7, Integration 1/1 (Postgres 17 real via Testcontainers). PASS.
- `docker compose config` OK; `compose up --wait db` healthy; `pg_isready` OK; Postgres 17.11. PASS.
- CI (GitHub Actions): NOT RUN (repo remoto ainda não criado).
- Maestri: 7 agentes responderam ao ping (nonce TF-7731) com cwd=/mnt/c/dev/TalentFlow. PASS.

## Evidência M1
- `dotnet build`: 0 avisos, 0 erros. `dotnet test`: Unit 4/4, Architecture 8/8, Integration 104/104 (PostgreSQL real via Testcontainers; suíte de integração rodada 2x). Total 116/116. PASS.
- Segurança: design review (`docs/security/M1_DESIGN_REVIEW.md`), code review e reverificações em 3 rodadas (`M1_CODE_REVIEW.md`, `M1_REVERIFY.md`) por agentes independentes do implementador. Último estado: 0 BLOCKER, 0 IMPORTANT abertos.
- QA adversarial independente: `docs/QA_REPORT.md`.
- Ressalvas conhecidas (não declaradas como cobertas):
  - O4 (timing side-channel no login): corrigido (hash dummy), SEM teste de tempo (seria flaky).
  - N7: sem teste automatizado de startup de AllowedHosts em Production.
  - I4: adição direta de membro por e-mail é RISCO ACEITO documentado em docs/SECURITY.md; convite com aceite explícito planejado até o M7.
  - Rate limiter em memória, single-instance; testes usam um único IP (isolamento entre IPs não exercitado); atrás de proxy exige ForwardedHeaders antes do deploy.
  - CI do GitHub Actions: NOT RUN (sem remoto). Migration FK falha em banco pré-existente com órfãos (inexistente hoje).

## Pendências registradas do M2 (para o M8 e M4)
- M8: execução da exclusão/anonimização (`DataRequest` Deletion hoje só é registrado, com carência de 14 dias), remoção de arquivos e revogação de sessões; tratamento de usuários que são OrganizationAdmin ou criadores de organizações (FKs `Restrict`).
- M8: política de retenção (perfil, currículos, auditoria) e criptografia em repouso / object storage privado no lugar do armazenamento local em disco.
- M4: scanner antimalware com quarentena (ou CDR) antes de expor currículos a recrutadores; aplicar as regras de visibilidade de docs/DOMAIN_RULES.md.

## Evidência M2
- `dotnet build`: 0 avisos, 0 erros. `dotnet test`: Architecture 8/8, Unit 115 passed + 2 skipped (symlink, sem privilégio no ambiente Windows), Integration 149/149 (PostgreSQL real; rodada 2x). PASS.
- Segurança: revisão de desenho (`docs/security/M2_DESIGN_REVIEW.md`: 1 BLOCKER + 7 IMPORTANT, todos tratados na spec), testes adversariais independentes (`docs/QA_REPORT.md` seção M2: 4 bugs ADV-001..004 corrigidos), revisão de código (`docs/security/M2_CODE_REVIEW.md`: I1/I2 corrigidos via TDD, 10 contornos de ZIP demonstrados e fechados) e reverificação final: 0 BLOCKER, 0 IMPORTANT.
- Ressalvas abertas (NÃO declaradas como cobertas):
  - N1 (OPTIONAL): exigir cdOffset+cdSize == eocd; conferir Data Descriptor contra o Central Directory; checar rangeEnd<=cdOffset. Planejado para o M9.
  - N2 (OPTIONAL): rejeitar bytes extras após BFINAL; SEM teste de startup para Storage:Root ausente em Staging/Production (O3 parcial).
  - N3 (RISCO): geradores ZIP legados com bit 3 divergente entre LFH e CD são rejeitados (fail-closed).
  - Sem antivírus/CDR nos uploads: exigir scanner antes do M4 (recrutadores abrirem currículos). Armazenamento local em disco, sem criptografia em repouso (M8).
  - Execução da exclusão (anonimização, FKs Restrict com OrganizationAdmin) fica para o M8; hoje só há pedido idempotente com período de 14 dias.
  - Migration inclui coluna de sistema xmin: confirmar em banco real antes do deploy.
  - Rate limits em memória/single-instance; testes usam 1 IP (isolamento entre IPs não exercitado).
  - Testes de symlink do storage: SKIP neste ambiente (rodar no CI Linux).

## Evidência M3
- `dotnet build`: 0 avisos, 0 erros. `dotnet test`: Architecture 9/9, Unit 272 passed + 2 skipped (symlink), Integration 195/195 (PostgreSQL real; rodada 2x). PASS.
- Segurança: revisão de desenho (`M3_DESIGN_REVIEW.md`: 2 BLOCKER + 7 IMPORTANT, tratados na spec), QA adversarial independente (`QA_REPORT.md` M3: ADV-001/002 corrigidos), revisão de código (`M3_CODE_REVIEW.md`: 0 BLOCKER, 3 IMPORTANT corrigidos: Vary/CORS, middleware pré-limiter, xmin/ETag) com regressões escritas por agente independente do implementador.
- Ressalvas abertas (NÃO declaradas como cobertas):
  - Sem nova revisão independente do diff FINAL de correção da rodada 2; a cobertura é pelos testes de regressão (I1, I2, I3, O1, O3).
  - O2 parcial: COUNT(*) + ILIKE '%..%' sem índice textual (custo da busca pública); CommandTimeout aplicado. Avaliar índice trigram/tsvector no M9.
  - O4: microjanela TOCTOU pós-ActorAllowed e FK de OrganizationId em tabelas filhas; O6: rejeição consome 2 permissões do GlobalLimiter encadeado (documentado). Rate limit em memória/single-instance.
  - Heurística de termos sensíveis: falsos positivos conhecidos (ex.: "pessoas com deficiência" é rejeitado, o que impede vagas afirmativas PCD). Decisão de produto em aberto. "race condition/engineer" foi liberado por lookahead.
  - Caminhos anônimos não casados fora de /api/jobs/{id} seguem a fallback policy (401).

## Pendências registradas do M4 (para o M8 e demais)
- M8: expurgo físico dos binários de currículo após `RetainUntil` e anonimização dos snapshots de candidatura (inclusive por pedido de exclusão aprovado após os 14 dias do M2); até lá nenhum caminho apaga o binário referenciado por uma candidatura.
- M8: política final de retenção (`Retention:ApplicationMonths`, padrão 12 meses após o fechamento/arquivamento da vaga), criptografia em repouso / object storage privado, sem alegar conformidade integral com a LGPD.
- M8/M9: varredura com fila persistente e retentativas mais sofisticadas (hoje: serviço de background, 3 tentativas, estado `Error` tratado como não limpo); o ClamAV reduz risco e não prova segurança.
- M9: rate limits em memória por instância e `ForwardedHeaders` antes do deploy atrás de proxy.
- M5: movimentações de etapa entram como novos `ApplicationEvent`; recrutador nunca vê `Details`/contato de candidatura `Withdrawn` ou de perfil `Private`.

## Evidência M4
- `dotnet build`: 0 avisos, 0 erros. `dotnet test`: Architecture 9/9, Unit 350 passed + 2 skipped (symlink), Integration 246/246 (PostgreSQL real; rodada 2x). PASS.
- Segurança: design review (`M4_DESIGN_REVIEW.md`: 3 BLOCKER de produto/privacidade + 12 IMPORTANT, decididos na spec), QA adversarial independente (`QA_REPORT.md` M4: ADV-001 BLOCKER de privacidade [contato exposto após perfil Private], ADV-002 idempotência, ADV-003 teto diário concorrente), revisão de código (`M4_CODE_REVIEW.md`: 5 IMPORTANT [corrida Apply x DELETE de currículo, deadlock 40P01, scanner Skipped fora de Dev, protocolo ClamAV, download sem teto] demonstrados por TDD e corrigidos) e reverificação independente do diff final: 0 BLOCKER, 0 IMPORTANT.
- Ressalvas abertas (NÃO declaradas como cobertas):
  - OPTIONAL não corrigidos: N1 vazamento lento de memória em ResumeScanService._retryAfter; N2 RecruiterApplicationsController.AllowSkipped usa !IsProduction em vez da allowlist Development/Testing (não explorável: o startup já bloqueia); O1 CanShowContact ainda public; O2 CandidateApplicationQueries mistura leitura do candidato e operações do scanner; O4 imutabilidade de ApplicationEvent só no ChangeTracker (sem trigger) e FKs de OrganizationId/ByUserId ausentes; O5 bordas (Retry-After em daily_limit, sentinela If-Match, Enum.TryParse '+1'); O6 docs parcialmente desatualizados. Planejado para o M9.
  - Falta a seção "M4 rodada 2" completa em docs/QA_REPORT.md (o Antigravity não a gravou); o resultado está nesta evidência e no M4_CODE_REVIEW.md.
  - Antivírus: ClamAV não foi exercitado contra um daemon real (só servidor TCP falso); validar com `docker compose --profile scan` antes do deploy. Em Production sem scanner o app não inicia.
  - Exclusão/anonimização de snapshots e expurgo de binários: M8. Sem alegar conformidade integral com a LGPD.
  - Decisão de produto assumida: download do currículo NÃO depende da visibilidade do perfil (currículo faz parte do Core enviado deliberadamente).
  - Advisory lock por candidato usa chave derivada do Guid (ok p/ UUIDv4; revisar se migrar para UUIDv7). Backoff do scanner só em memória.
  - Rate limits em memória/single-instance; CI do GitHub Actions NOT RUN; testes de symlink SKIP no Windows.

## Pendências registradas do M5 (para o M8 e demais)
- M8: notas (`ApplicationNote`), avaliações (`Evaluation`) e `ApplicationMovement.Note` entram no expurgo/anonimização (junto com snapshots, currículos e dados de conta); o M5 não os apaga.
- M7: notificações de mudança de etapa ficam para o M7; até lá o candidato só vê o estado ao consultar.
- Limitações herdadas: rate limit em memória por instância; o Kanban usa um número constante de consultas agregadas (até 13), não uma por cartão.


## Estado da sessão e como retomar (checkpoint final de 2026-11-30, ~15:55)
**Concluídos e commitados com gate completo:** M0, M1, M2, M3, M4 (PASS com ressalvas; evidência nas seções acima).
**M5 (Recruitment Pipeline): IMPLEMENTADO e COMMITADO com o gate de segurança PENDENTE.** Verificado pelo orquestrador: `dotnet build` 0 erros e 1 aviso (NÃO investigado); Architecture 9/9, Unit 441 passed + 2 skipped, Integration 251/251 (uma rodada). NÃO houve testes adversariais independentes, revisão de código nem reverificação. Não conta como PASS. Fragilidades que o próprio implementador declarou: corridas só testadas no fluxo feliz (mover x mover, mover x configurar etapas, mover x desistir, avaliação duplicada); rate limits do M5 sem teste de bypass; inserção/remoção de etapas com deslocamento em duas fases só no fluxo feliz (recusa de remover etapa referenciada testada só para etapas fixas); `API_CONTRACTS.md` escrito antes dos controllers (códigos de erro e campos de resposta não reconferidos); cliente precisa abrir o detalhe para obter o ETag antes de mover.
**Para retomar amanhã (nesta ordem):**
1. Abrir o Docker Desktop. `docker.exe compose up -d --wait db` (o volume do Postgres persiste).
2. `dotnet build` (ver o aviso) e `dotnet test`; integração 2x.
3. Gate do M5: (a) Antigravity escreve testes adversariais independentes em `Adversarial/M5` sem editar `src/` (cobrir as fragilidades acima, a matriz de transições, IDOR hierárquico, vazamento ao candidato, antiancoragem das avaliações, notas Author, Withdraw só em Active e RevealTo por estado); (b) Fallback corrige só bugs confirmados (TDD quando fizer sentido); (c) Antigravity revisa o código e reverifica o diff final; (d) marcar PASS com ressalvas em ROADMAP/MEMORY e commitar.
4. Depois: M6 Assessments, M7 Interviews & Notifications, M8 Analytics & Admin (inclui exclusão/anonimização e expurgo), M9 Hardening (OPTIONALs abertos de M1-M5, validar ClamAV real, CI), M10 Angular, M11 Handoff para o Orca (docs/FRONTEND_HANDOFF.md).
**Pendências de produto para o dono decidir:** (i) vagas afirmativas PCD são rejeitadas pela heurística de termos sensíveis; (ii) download de currículo não depende da visibilidade do perfil; (iii) validar ClamAV real (`docker compose --profile scan`); (iv) criar o repositório remoto para rodar a CI (NOT RUN até hoje).
**Limites de agentes:** Codex quase no limite semanal (~19% às 13:27); usar Claude Fallback (implementação) e Antigravity (testes/revisão). Textos digitados nos terminais dos agentes não são instruções do orquestrador. `maestri ask` costuma voltar antes de o agente terminar: conferir com `maestri check` e não rodar build/test enquanto um agente roda os dele.

## Evidência M5
- Testes adversariais independentes (Antigravity, `Adversarial/M5`, 48 testes): 7 findings confirmados (`QA_REPORT.md` seção M5): ADV-001 BLOCKER (candidato que virou membro lia dados internos, movia e contratava a própria candidatura), ADV-002..007 IMPORTANT (enum com `+`, reasonCode vs direção, ordem 404/428/412, 2 de 3 índices únicos de JobStages ausentes no Postgres, contrato de resposta das etapas, campos/ordenação do Kanban).
- Correções (Claude Fallback, testes não editados; Codex sem cota): 48/48 adversariais passam. Validação do orquestrador: build 0 avisos; Architecture 9/9, Unit 441 (+2 skip), Integration 299/299 (2 rodadas). Migration nova `FixJobStageUniqueIndexesM5`.
- Ressalvas abertas: revisão de código independente do diff de correção NÃO feita (pendente Antigravity); OPTIONAL M5-OPT-001..003 (400 vs 404 em `stages/order`, displayName nulo em respostas de criação, Kanban sem janela única) para o M9; CI NOT RUN.

## Estado M6 (2026-12-01)
- Spec + revisão de desenho (`M6_DESIGN_REVIEW.md`: 4 BLOCKER + 7 IMPORTANT, decididos na spec) feitas. Implementação pelo Claude Fallback; validação do orquestrador: build 0 avisos; Architecture 9/9, Unit 458 (+2 skip), Integration 311/311 (1 rodada). NÃO é PASS.
- Pendente (Antigravity, após 14h): revisão de código do diff de correção do M5; testes adversariais independentes do M6 (`Adversarial/M6`); correções por TDD; reverificação.

## Pendências do M6 registradas para o M9 (de docs/security/M6_CODE_REVIEW.md)
- O1: `GET /api/candidates/me/assessments` roda a expiração global (até 50 linhas, cross-tenant) a cada leitura; escopar ao `userId` do chamador e deixar o sweep global só no `AssessmentExpiryService`.
- O5: `CandidateAssessmentQueries.ExportOwnAsync` faz 4 consultas por atribuição enviada (N+1, sem `SetCommandTimeout`; mitigado pelo rate limit `candidate-export` 3/h); e o teto de 200 atribuições abertas por organização não é serializado entre candidaturas distintas (trade-off aceito para não travar `Organizations` depois de `Job`/`Application`).

## Fechamento M5 e M6 (2026-12-01)
- M5: 7 findings adversariais (1 BLOCKER) + 2 IMPORTANT da revisão de código corrigidos e reverificados por agente independente.
- M6: design review (4 BLOCKER + 7 IMPORTANT), adversarial (1 BLOCKER + 4 IMPORTANT), code review (2 IMPORTANT) corrigidos; reverificação final `2d0605e`: 0 BLOCKER, 0 IMPORTANT (`M6_CODE_REVIEW.md`). Evidência do orquestrador: build 0 avisos; Architecture 9/9, Unit 458 (+2 skip), Integration 353/353 (2 rodadas).
- Ressalvas abertas (NÃO declaradas como cobertas): M5 OPTIONAL O2/M5-OPT-001..003; M6 O1 (expiração global cross-tenant em GET do candidato), O5 (N+1 no export; teto de atribuições sem lock global), O6 (TakesQuestionnaire em archive/retire/discard), O7 (FOR NO KEY UPDATE em Organizations + precisão em SECURITY.md:153); rate limits em memória; CI NOT RUN; ClamAV real não exercitado; sem alegar conformidade integral com a LGPD.

## Pendências do M7 registradas para o M9 (de docs/security/M7_CODE_REVIEW.md)
- O1: `InterviewsController.List` e `CandidateInterviewQueries.ListOwnAsync` fazem uma consulta de participantes/Lead por entrevista (N+1 limitado a 50 por candidatura); carregar os participantes da página em uma só consulta (`interviewIds.Contains(...)`).
- O2: faltam `[RequestSizeLimit]` (ex.: 32 KB) em `Interviews.Create/Reschedule` e em `Invitations.Create/Accept` (só `SetPreferences` tem); hoje valem o limite padrão do Kestrel e os DTOs pequenos.


## Evidência M7 (2026-12-01)
- Spec + design review (`M7_DESIGN_REVIEW.md`: 4 BLOCKER + 7 IMPORTANT, decididos na spec: convite só Recruiter, token só hash, `POST /members` removido, slots por organização com EXCLUDE gist, ordem de locks com `Organizations` primeiro). Adversarial independente (`QA_REPORT.md` M7: ADV-001..004) + code review (`M7_CODE_REVIEW.md`: 6 IMPORTANT) corrigidos; reverificação final `02d4a69`: 0 BLOCKER, 0 IMPORTANT.
- Validação do orquestrador: build 0 avisos; Architecture 9/9, Unit 513 (+2 skip), Integration 401/401 (2 rodadas).
- Ressalvas abertas (NÃO declaradas como cobertas): M7 O1 (N+1 em listagens de entrevistas), O2 (sem `RequestSizeLimit` nas rotas de escrita), O6 (rejeitar `\` em MeetingUrl), O7 (SKIP LOCKED no reaper + doc de locks); sem entrega real de e-mail (`INotificationSender` só registra; convites fail-closed fora de Development até o M9); sem verificação de e-mail no registro (aceite de convite compara e-mail normalizado); entrevistas/notificações/convites (com e-mail) sem expurgo até o M8; rate limit em memória; CI NOT RUN.

## Estado da sessão e como retomar (checkpoint de 2026-12-01)
**Concluídos com gate completo:** M0–M7 (PASS com ressalvas). Próximo: **M8 Analytics & Admin** (métricas só de dados reais; inclui exclusão/anonimização e expurgo de snapshots, currículos, respostas, notas, avaliações, entrevistas, notificações, convites; retenção; criptografia em repouso/object storage), depois M9 Hardening (OPTIONALs abertos M1–M7, ClamAV real, CI, ForwardedHeaders, rate limit distribuído, e-mail real + verificação), M10 Angular, M11 Handoff.
**Fluxo que funciona:** spec -> Antigravity faz design review -> decisões vinculantes na spec -> Fallback (ou Codex, se tiver cota) implementa -> Antigravity escreve testes adversariais + code review -> Fallback corrige com TDD -> Antigravity reverifica -> orquestrador valida (build + suíte 2x) e commita. `maestri ask ... &` em background + Monitor local; nunca rodar dotnet enquanto um agente roda os dele.
**Retomar:** abrir Docker Desktop; `docker.exe compose up -d --wait db`; `dotnet build`; `dotnet test` (integração leva ~4 min). Pendências de produto: PCD na heurística de termos sensíveis; download de currículo independe da visibilidade do perfil; validar ClamAV real; criar repositório remoto para a CI.


## Evidência M8 (2026-12-02)
- Spec (Codex) + design review (`M8_DESIGN_REVIEW.md`: 5 BLOCKER + 7 IMPORTANT, adotados na spec). Implementação: Codex (exclusão, retenção, storage AES-GCM) e Claude Fallback (analytics, admin). Adversarial independente (`QA_REPORT.md` M8: ADV-001..009, 2 BLOCKER) + code review (`M8_CODE_REVIEW.md`: 1 BLOCKER + 4 IMPORTANT) corrigidos; reverificação final: 0 BLOCKER, 0 IMPORTANT.
- Validação do orquestrador: build 0 avisos; Architecture 9/9, Unit 552 (+2 skip), Integration 486 (+2 skip), 2 rodadas.
- Ressalvas abertas (NÃO declaradas como cobertas): ADV-002/003 RISCO ACEITO (subtração entre janelas aninhadas e overview−funil; testes com Skip, ver SECURITY.md); OPTIONAL R1 (409 ao remover membership de admin inativo), R2 (note.created/updated de nota apagada no audit), R3 (DisableParticipantSlots sem transação), O1/O2/O6b/c; sem provedor real de object storage/KMS/rotação de chave (M9); sem alegar conformidade integral com a LGPD; rate limit em memória; CI NOT RUN; ClamAV real não exercitado.


## Evidência M9 (2026-12-02)
- Spec + design review (`M9_DESIGN_REVIEW.md`: 6 BLOCKER + 6 IMPORTANT, adotados). Implementação: Codex (Onda 1, ClamAV, backup/restore), Claude Fallback (Onda 2 e-mail, faixa B, correções). Adversarial independente (`QA_REPORT.md` M9: ADV-001/002) + code review (`M9_CODE_REVIEW.md`: 2 BLOCKER + 5 IMPORTANT) corrigidos por TDD; reverificação final `5d9a6b3..7adf754`: 0 BLOCKER, 0 IMPORTANT.
- Validação do orquestrador: build 0 avisos (`-warnaserror` no CI); Architecture 9/9, Unit 594 (+2 skip), Integration 577 (+8 skip), 2 rodadas limpas sem build concorrente.
- Serviços reais: ClamAV 5/5 (EICAR, limpo, indisponível, timeout, resposta inválida); Mailpit SMTP real 1/1; restore isolado com dados sintéticos PASS (46 tabelas, 12 checksums, 10 objetos de storage, RPO 23 s, RTO 241 s, banco principal intocado).
- GitHub Actions (https://github.com/guilhermedev66/talentflow): 5/5 jobs verdes em `9fb65dc` (build+testes, gitleaks, dependências, Angular, ClamAV+Mailpit reais).
- Testes ignorados documentados individualmente em `docs/TEST_SKIPS.md`.
- NOT RUN (validação externa pendente de configuração): provedor SMTP real/DNS (SPF, DKIM, DMARC); KMS e object storage gerenciados; backend de rate limit distribuído (modo single-instance aceito e documentado em `OPERATIONS_M9.md`, com caminho de evolução); CIDRs reais de proxy; branch protection do GitHub; deploy.
- Ressalvas abertas: OPTIONAL M9-CR-O1..O6; ADV-002/003 do M8 (risco aceito); e-mail pessoal do autor visível no histórico público (decisão do dono).


## Evidência M10 (2026-12-02)
- Fundação Angular 22 (standalone, signals, SCSS, ESLint) em `web/`: portais público, candidato, recrutador, admin/analytics com integração real à API. Spec `docs/M10_SPEC.md`.
- Revisão de segurança independente do front (`docs/security/M10_FRONTEND_REVIEW.md`: 2 BLOCKER + 4 IMPORTANT) corrigida por TDD (4 specs `m10-review-*`); reverificação independente: PASS. Decisão vinculante: access e refresh token SOMENTE em memória (reautenticação no reload); cookie HttpOnly é evolução futura com mudança de backend.
- Validação do orquestrador: Angular lint limpo, build ok, 69 testes unitários (vitest); `npm audit --omit=dev` 0 vulnerabilidades; E2E Playwright real 2/2 (anônimo/404/login e fluxo registro → e-mail Mailpit → confirmação → perfil → candidatura → mover no Kanban) com API compilada, Postgres efêmero e Mailpit (`./scripts/e2e/run.sh`, `docs/E2E.md`); suíte .NET 2x limpa (9 + 594 + 577).
- Ressalvas abertas: E2E cobre 2 cenários (ampliar: admin, convites, avaliações, entrevistas, LGPD); E2E ainda não roda no CI; `window.confirm()` nativo e demais itens de UX no backlog do handoff (§8); OPTIONAL O3–O7 da revisão do front; reauth no reload até o cookie HttpOnly; sem teste manual em navegadores além do Chromium do Playwright.

## Onde retomar (checkpoint 2026-12-02 ~15:35)
1. M11 restante: revisar `docs/M11_FINAL_GATE.md` (Antigravity) item a item com evidência executável; rodar o "Production Security Smoke Test" local contra a API em configuração Staging (script novo) e registrar como NOT RUN contra produção; ampliar E2E (admin/convites/avaliações/entrevistas/LGPD) e levá-lo ao CI (job com dotnet + Docker); fechar OPTIONAL abertos (M9-CR-O1..O6, M10 O3–O7) ou aceitar formalmente; atualizar ROADMAP/MEMORY e declarar o handoff ao Orca. NÃO iniciar M12 nem deploy sem autorização.
2. NOT RUN por dependência externa: provedor SMTP real + SPF/DKIM/DMARC, KMS/object storage gerenciado, backend de rate limit distribuído (hoje single-instance), branch protection, deploy e URLs reais.

## Checkpoint M11 (2026-12-03 ~05:00)
- CI 6/6 verde em `HEAD` (build+testes, gitleaks, dependências, Angular, ClamAV+Mailpit reais, Playwright E2E novo job). E2E ampliado: 5 testes (portal, admin/convites/analytics, avaliações/entrevistas, LGPD) 2 rodadas limpas; bug real achado e corrigido (questão de texto invalidava o formulário de questionário). Frontend: lint limpo, 71 testes. .NET: 9 + 594 (+2 skip) + 577 (+8 skip), sem mudança em `src/`.
- Pendente: execução real do smoke local (`scripts/smoke`, em andamento por Antigravity), decisão sobre OPTIONAL M9-CR-O1..O6 / M10 O3–O7, atualização da matriz `M11_FINAL_GATE.md`. NOT RUN permanece: SMTP real, KMS/object storage, rate limit distribuído, deploy/URLs reais.

## M11 — estado final do escopo autônomo (2026-12-03)
- Escopo autorizado até o M11 concluído e validado no que é possível sem humano: CI 6/6, E2E 5/5, smoke local 10 PASS/0 FAIL, OPTIONAL fechados ou aceitos, matriz atualizada (`docs/M11_FINAL_GATE.md` §4). Veredito: **não aprovado para produção** até os bloqueios humanos da §3 (inalterados). M12 e deploy NÃO iniciados (exigem autorização).
