# Registro de tarefas delegadas (atualizar a cada mudança de estado)

Estados: QUEUED · RUNNING · REVIEW · COMPLETED · FAILED · BLOCKED · RATE_LIMITED

| Id | Agente | Objetivo | Arquivos | Aceite | Estado | Resultado / próxima ação |
|---|---|---|---|---|---|---|
| M9-W1 | Codex Backend | Onda 1 (startup, ForwardedHeaders, headers/CORS) + ADV-001/002 | Program.cs, StartupConfiguration.cs | testes M9 adversariais verdes | REVIEW | src entregue; validar na suíte final |
| M9-W2 | Claude Fallback | Onda 2 e-mail + confirmação + Mailpit | Infrastructure/Email, AuthService, migrations | testes e-mail verdes, 0 avisos | REVIEW | entregue; EF1002 corrigido; validar na suíte final |
| M9-ADV | Antigravity | adversariais M9 + testes ClamAV real | Adversarial/M9, Scanning/Real | rodar com ClamAV real | COMPLETED | ClamAV real 5/5 |
| M9-BKP | Codex Backend | backup/restore isolado | scripts/backup, docs/OPERATIONS_M9.md | restore com dados | REVIEW | rodou com banco vazio; repetir com seed |
| M9-SEED | Antigravity | seed sintético + backup/restore com dados | scripts/backup/seed-* | contagens e hashes iguais | QUEUED | próximo |
| M9-CI | Orquestrador | job ClamAV real no CI; docs dos testes ignorados | .github/workflows, docs | CI verde | QUEUED | |
| M9-GATE | Orquestrador | suíte 2x limpa, review do diff, commit/push, Actions | — | verde | QUEUED | |
| M10 | a definir | Angular Foundation | web/ | build+lint+testes+E2E | QUEUED | após M9-GATE |
| M11 | a definir | Final gate + FRONTEND_HANDOFF.md | docs | | QUEUED | |
