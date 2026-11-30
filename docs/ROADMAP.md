# Roadmap

Status: PASS / FAIL / NOT RUN / BLOCKED. Só marcar PASS com evidência executada.

| Milestone | Status | Critérios de aceitação |
|---|---|---|
| M0 Foundation | PASS (2026-11-30) | solução builda; testes de arquitetura passam; compose válido; CI inicial; ADRs; docs |
| M1 Identity & Orgs | pendente | registro/login JWT + refresh; memberships; roles; isolamento por tenant com teste adversarial |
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
