# Roadmap

Status: PASS / FAIL / NOT RUN / BLOCKED. Só marcar PASS com evidência executada.

| Milestone | Status | Critérios de aceitação |
|---|---|---|
| M0 Foundation | PASS (2026-11-30) | solução builda; testes de arquitetura passam; compose válido; CI inicial; ADRs; docs |
| M1 Identity & Orgs | PASS com ressalvas (2026-11-30) | registro/login JWT + refresh; memberships; roles; isolamento por tenant com teste adversarial |
| M2 Candidate Profiles | pendente | CRUD de perfil; upload validado; privacidade |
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
