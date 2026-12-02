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
| M10 | a definir | Angular Foundation | web/ | build+lint+testes+E2E | QUEUED | após M9-GATE |
| M11 | a definir | Final gate + FRONTEND_HANDOFF.md | docs | | QUEUED | |
| M9-REV | Antigravity | revisão de código/segurança do M9 | docs/security/M9_CODE_REVIEW.md, Adversarial/M9Round2 | 0 BLOCKER/IMPORTANT após correções | COMPLETED | PASS 0/0 |
| M10-A | Claude Frontend | spec + scaffold Angular em web/ | docs/M10_SPEC.md, web/ | build/test/lint verdes | RUNNING | |
| M9-FIX | Claude Fallback | corrigir M9_CODE_REVIEW B1,B2,I1-I5 | src/Infrastructure/Email, DeletionExecutor, Program.cs | M9Round2 14/14 | COMPLETED | |
| M10-CAND | Claude Frontend | portal candidato | features/candidate | lint+build+test verdes | COMPLETED | |
| M10-REC | Antigravity | portal recrutador | features/recruiter | idem | COMPLETED | |
| M10-ADM | Codex Backend | portal admin+analytics | features/admin | idem | COMPLETED | |
| M10-E2E | Codex Backend | Playwright E2E contra API real | web/e2e, scripts/e2e | cenarios verdes | RUNNING | |
