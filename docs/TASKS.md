# Registro de tarefas delegadas (atualizar a cada mudança de estado)

Estados: QUEUED · RUNNING · REVIEW · COMPLETED · FAILED · BLOCKED · RATE_LIMITED

| Id | Agente | Objetivo | Arquivos | Aceite | Estado | Resultado / próxima ação |
|---|---|---|---|---|---|---|
| M9-W1 | Codex Backend | Onda 1 (startup, ForwardedHeaders, headers/CORS) + ADV-001/002 | Program.cs, StartupConfiguration.cs | testes M9 adversariais verdes | REVIEW | src entregue; validar na suíte final |
| M9-W2 | Claude Fallback | Onda 2 e-mail + confirmação + Mailpit | Infrastructure/Email, AuthService, migrations | testes e-mail verdes, 0 avisos | REVIEW | entregue; EF1002 corrigido; validar na suíte final |
| M9-ADV | Antigravity | adversariais M9 + testes ClamAV real | Adversarial/M9, Scanning/Real | rodar com ClamAV real | COMPLETED | ClamAV real 5/5 |
| M9-BKP | Codex Backend | backup/restore isolado | scripts/backup, docs/OPERATIONS_M9.md | restore com dados | REVIEW | rodou com banco vazio; repetir com seed |
| M9-SEED | Antigravity (scripts) + Orquestrador (execução) | seed sintético + backup/restore com dados | scripts/backup/seed-* | contagens e hashes iguais | COMPLETED | restore PASS: 46 tabelas, 12 checksums, 10 objetos, RPO 23s RTO 241s |
| M9-CI | Orquestrador | job ClamAV real no CI; docs dos testes ignorados | .github/workflows, docs | CI verde | COMPLETED | Actions 4/4 verdes em 5d9a6b3 (build+testes, gitleaks, dependências, ClamAV+Mailpit reais) |
| M9-GATE | Orquestrador | suíte 2x limpa, review do diff, commit/push, Actions | — | verde | COMPLETED | M9 PASS com ressalvas |
| M10 | vários | Angular Foundation | web/ | build+lint+testes+E2E | COMPLETED | PASS com ressalvas (ROADMAP) |
| M11 | Orquestrador + Antigravity | Final gate + FRONTEND_HANDOFF.md | docs | | COMPLETED | escopo autônomo concluído; bloqueios humanos em M11_FINAL_GATE §3 |
| M9-REV | Antigravity | revisão de código/segurança do M9 | docs/security/M9_CODE_REVIEW.md, Adversarial/M9Round2 | 0 BLOCKER/IMPORTANT após correções | COMPLETED | PASS 0/0 |
| M10-A | Claude Frontend | spec + scaffold Angular em web/ | docs/M10_SPEC.md, web/ | build/test/lint verdes | RUNNING | |
| M9-FIX | Claude Fallback | corrigir M9_CODE_REVIEW B1,B2,I1-I5 | src/Infrastructure/Email, DeletionExecutor, Program.cs | M9Round2 14/14 | COMPLETED | |
| M10-CAND | Claude Frontend | portal candidato | features/candidate | lint+build+test verdes | COMPLETED | |
| M10-REC | Antigravity | portal recrutador | features/recruiter | idem | COMPLETED | |
| M10-ADM | Codex Backend | portal admin+analytics | features/admin | idem | COMPLETED | |
| M10-E2E | Codex Backend | Playwright E2E contra API real | web/e2e, scripts/e2e | cenarios verdes | COMPLETED | |
| M10-REV | Antigravity | revisão de segurança do front | docs/security/M10_FRONTEND_REVIEW.md | 0 BLOCKER/IMPORTANT | COMPLETED | |
| M10-FIX | Claude Frontend | corrigir F1-F6 (tokens só em memória, fragment, OrgContext, LGPD, restore, logoutAll) | web/src/app/core/auth, features | 4 m10-review specs verdes | COMPLETED | iniciado 14:42 |
| M11-DOC | Antigravity | docs/FRONTEND_HANDOFF.md | docs/FRONTEND_HANDOFF.md | cobre itens 1-9 | COMPLETED | 14:43 |
| M10-REVERIFY | Antigravity | reverificação front F1-F6 | docs/security/M10_FRONTEND_REVIEW.md | 0 BLOCKER/IMPORTANT | COMPLETED | 14:50 |
| M10-GAPS | Claude Frontend | lacunas funcionais do front (confirm-email alias, 404, filtros, favoritar, reenvio, org shell, hardening) | web/src | lint+build+test verdes | COMPLETED | 14:51 |
| M11-GATE-DOC | Antigravity | docs/M11_FINAL_GATE.md | docs/M11_FINAL_GATE.md | matriz com evidência real | REVIEW | 15:01 |
| M10-E2E-FIX | Codex Backend | runner E2E portátil (sem rg, migrations por SQL) e execução real | scripts/e2e, docs/E2E.md | Playwright passed real | COMPLETED | 15:02 |
| M11-SMOKE | Codex Backend | script local de Production Security Smoke Test (S1-S13) | scripts/smoke/, docs/SMOKE.md | relatório real PASS/FAIL | COMPLETED | run-local.sh executado em Staging local: PASS 5 (S1,S2,S8,S10,S11), FAIL 0, NOT RUN 8 (S3-S7,S9,S12,S13: faltam fixtures/proxy/browser; cobertos por testes automatizados) |
| M11-E2E | Antigravity | E2E ampliado (admin, convites, avaliações, entrevistas, LGPD) | web/e2e/ novos | run.sh verde | COMPLETED | 5/5 duas rodadas; bug real corrigido (questionário texto) |
| M11-E2E-CI | Claude Backend Fallback | job e2e no CI + run.sh em Linux | ci.yml, scripts/e2e/run.sh, docs/E2E.md | Actions verde | COMPLETED | job e2e verde no CI |
| CI-FIX | Orquestrador | job real-services (E2E_POSTGRES_PASSWORD) + unit ClamAV | ci.yml | CI verde | COMPLETED | 5/5 verde em b99c948 |
| M11-SMOKE-2 | Antigravity | fixtures S3-S7,S9,S12,S13 no smoke local | scripts/smoke, docs/SMOKE* | PASS/FAIL reais | COMPLETED | 10 PASS, 0 FAIL, 3 NOT RUN |
| M11-OPT | Codex QA | triagem read-only OPTIONAL M9/M10 | scratchpad | tabela corrigir/aceitar | COMPLETED | 6 corrigidos, 5 aceitos |
| M11-OPT-BE | Claude Fallback | O4/O5 M9 por TDD | src/, tests/ | suites verdes | COMPLETED | O4 purge retry, O5 guarda token; integração 584 |
| M11-OPT-CFG | Antigravity | O1-O3 M9 + O4 M10 | .gitleaks.toml, ci.yml, compose, web/src | CI verde | COMPLETED | CI 6/6 |
