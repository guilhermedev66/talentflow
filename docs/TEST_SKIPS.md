# Testes ignorados (Skip): análise individual

Regra do CI: todo `Skip` precisa de motivo explícito; o job `real-services` falha se um teste de serviço real for ignorado.

| # | Teste | Motivo | Quando roda | Estado |
|---|---|---|---|---|
| 1 | `UnitTests.Candidates.LocalFileStorageTests.Symbolic_link_inside_root_is_not_read` | `SymlinkFact` sonda o suporte a symlink; o Windows sem privilégio/modo desenvolvedor não cria links | Roda no CI Linux (job `build-test`); ignorado só no Windows local | Cobertura real no CI |
| 2 | `UnitTests.Candidates.LocalFileStorageTests.Symbolic_link_root_is_rejected` | idem | idem | idem |
| 3 | `Adversarial.M8Round2...Nested_period_subtraction_90d_minus_30d_must_not_reconstruct_single_candidate_cohort` | RISCO ACEITO M8-ADV-002: subtração entre janelas aninhadas; documentado em docs/SECURITY.md | Nunca (decisão de risco); reabrir se o produto passar a expor analytics a quem não vê candidaturas | Aceito, com dono (orquestrador) e revisão no M11 |
| 4 | `Adversarial.M8Round2...Overview_minus_single_job_funnel_must_not_reconstruct_suppressed_job` | RISCO ACEITO M8-ADV-003: `overview − funil` | idem | idem |
| 5 | `IntegrationTests.Email.MailpitDeliveryTests.The_real_smtp_transport_delivers_to_mailpit` | exige `MAILPIT_URL` (container Mailpit) | Job `real-services` do CI; local com `docker compose --profile mail up -d mailpit` e `MAILPIT_URL=http://127.0.0.1:8025` (PASSOU localmente em 2026-12-02) | Coberto |
| 6–10 | `IntegrationTests.Scanning.Real.ClamAvRealDaemonTests` (Clean, EICAR/Infected, porta fechada/Unavailable, timeout/Unavailable, resposta inválida/Error) | exigem `CLAMAV_HOST` (daemon real) | Job `real-services` do CI; local com `docker compose --profile scan up -d clamav` e `CLAMAV_HOST=127.0.0.1 CLAMAV_PORT=3310` (5/5 PASSARAM localmente em 2026-12-02) | Coberto |

Sem `MAILPIT_URL`/`CLAMAV_HOST` a suíte padrão mostra 8 ignorados de integração + 2 unitários; são os itens acima, nenhum silencioso.
