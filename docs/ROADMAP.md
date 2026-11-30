# Roadmap

Status: PASS / FAIL / NOT RUN / BLOCKED. Só marcar PASS com evidência executada.

| Milestone | Status | Critérios de aceitação |
|---|---|---|
| M0 Foundation | PASS (2026-11-30) | solução builda; testes de arquitetura passam; compose válido; CI inicial; ADRs; docs |
| M1 Identity & Orgs | PASS com ressalvas (2026-11-30) | registro/login JWT + refresh; memberships; roles; isolamento por tenant com teste adversarial |
| M2 Candidate Profiles | PASS com ressalvas (2026-11-30) | CRUD de perfil; upload validado; privacidade |
| M3 Jobs | pendente | máquina de estados da vaga; busca/filtros |
| M4 Applications | pendente | sem duplicidade (índice único); concorrência; desistência |
| M5 Pipeline | pendente | transições validadas; histórico; audit |
| M6 Assessments | pendente | questionários versionados |
| M7 Interviews & Notifications | pendente | conflito de horários; outbox |
| M8 Analytics & Admin | pendente | métricas só de dados reais |
| M9 Hardening | pendente | regressão, segurança, performance |
| M10 Angular | pendente | portais + E2E Playwright |
| M11 Final gate + handoff | pendente | docs/FRONTEND_HANDOFF.md |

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
