# TalentFlow

Projeto de portfólio: um ATS (Applicant Tracking System) multi-organização. Candidatos se candidatam a vagas públicas; recrutadores de cada organização conduzem o processo seletivo (pipeline, avaliações, entrevistas); administradores gerenciam membros, convites e auditoria.

> **Status:** desenvolvimento concluído até o M11 e validado localmente e na CI. **Não está publicado** — não há URL de frontend ou backend. Detalhes e bloqueios em [`docs/DEPLOY.md`](docs/DEPLOY.md).

## Problema
Processos seletivos espalhados em planilhas e e-mails perdem histórico, expõem dados de candidatos e misturam informações entre empresas. O TalentFlow centraliza o fluxo com isolamento entre organizações, privacidade do candidato e trilha de auditoria.

## Funcionalidades (implementadas)
- Cadastro/login com JWT e refresh com rotação, confirmação de e-mail, organizações e papéis (`Candidate`, `Recruiter`, `OrganizationAdmin`).
- Perfil de candidato com upload de currículo (validação de conteúdo, antivírus ClamAV, armazenamento criptografado).
- Vagas com máquina de estados e busca pública; candidaturas sem duplicidade, com desistência.
- Pipeline com etapas, histórico, notas e avaliações; questionários versionados com cronômetro no servidor.
- Entrevistas sem conflito de horário, notificações por outbox, convites com aceite explícito.
- Analytics com dados reais, exportação/exclusão de dados do titular (LGPD), retenção, auditoria.
- Frontend Angular com portais público, candidato, recrutador e admin (pt-BR).

## Arquitetura
Monólito modular em camadas (`src/`): `Domain`, `Application`, `Infrastructure`, `Api`, protegido por testes de arquitetura. PostgreSQL com schema compartilhado e filtro por organização (ADRs em [`docs/adr/`](docs/adr/)). SPA Angular em `web/`. Mais: [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md), [`docs/FRONTEND_ARCHITECTURE.md`](docs/FRONTEND_ARCHITECTURE.md).

## Stack
.NET 10 / ASP.NET Core, EF Core, PostgreSQL 17, Angular 22 (signals, standalone), Vitest, Playwright, Docker Compose, GitHub Actions, gitleaks.

## Escolhas e alternativas
- **Monólito modular** em vez de microsserviços: projeto solo, um único deployable (ADR 0001).
- **Multi-tenant em schema compartilhado** em vez de um banco por organização (ADR 0002).
- **Refresh token com rotação** (ADR 0003); no SPA os tokens ficam só em memória (sem `localStorage`), ao custo de novo login após F5.
- Sem CQRS/mediator por padrão. As alternativas completas estão nos ADRs; não há benchmark que justifique números de desempenho.

## Regras de negócio
Resumidas em [`docs/DOMAIN_RULES.md`](docs/DOMAIN_RULES.md): visibilidade de perfis, máquina de estados de vagas, uma candidatura por vaga, transições de pipeline validadas, questionários imutáveis, conflito de horário em entrevistas, retenção e exclusão.

## Segurança
Autorização por organização com 404 uniforme, rate limiting (em memória, instância única), validação de upload, criptografia AES-GCM em repouso, scanner obrigatório em Production, regras ESLint anti-XSS, varredura de segredos na CI. Ver [`docs/SECURITY.md`](docs/SECURITY.md). **Veredito registrado:** não aprovado para produção até os itens humanos de [`docs/M11_FINAL_GATE.md`](docs/M11_FINAL_GATE.md).

## Testes
Unitários, arquitetura e integração (PostgreSQL real via Testcontainers), unitários do frontend (Vitest), E2E Playwright contra API real e smoke de segurança local. Números por milestone em [`docs/ROADMAP.md`](docs/ROADMAP.md); validação externa não executada está marcada NOT RUN (SMTP real, KMS/object storage, rate limit distribuído).

## Execução local
```bash
cp .env.example .env          # ajuste a senha
docker compose up -d db
dotnet build && dotnet test   # um projeto de teste por chamada
cd web && npm ci && npm start # requer a API em http://localhost:5026 (proxy /api)
./scripts/e2e/run.sh          # E2E isolado (Docker)
```

## Docker
`docker-compose.yml` sobe o PostgreSQL (e perfis opcionais para ClamAV/Mailpit). Há um `Dockerfile` da API, **ainda não testado**.

## Deploy
Não realizado. Veja [`docs/DEPLOY.md`](docs/DEPLOY.md). Links publicados: nenhum.

## Limitações conhecidas
Sem deploy; rate limit em memória; refresh token perdido no F5; heurística de termos sensíveis com falsos positivos; frontend funcional porém sem identidade visual (redesign pendente — [`DESIGN.md`](DESIGN.md), [`docs/FRONTEND_HANDOFF.md`](docs/FRONTEND_HANDOFF.md)); e-mail do autor visível no histórico Git público.
