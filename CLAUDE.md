# TalentFlow — instruções persistentes do Orchestrator

Ler ANTES de trabalhar: `docs/ORCHESTRATION_PROTOCOL.md` (autonomia, failover, gestão de agentes), `docs/MEMORY.md` (lições caras), `docs/ROADMAP.md` (milestone atual) e `docs/TASKS.md` (tarefas e estados).

- Autonomia até o M11; sem deploy de produção; M12 só com autorização. Pedir ajuda ao dono apenas nos casos do protocolo (credenciais, pagamento, destrutivo, produção).
- Estratégia: Maestro = backend completo + fundação funcional Angular; Orca = identidade visual definitiva.
- Gate por milestone: spec → design review independente → implementação → testes adversariais independentes → code review → correção por TDD → reverificação → suíte completa 2x sem build concorrente → commit/push → CI.
- Repositório: https://github.com/guilhermedev66/talentflow (público). `.env` é local e gitignored.
- Validações externas não executadas ficam NOT RUN (provedor de e-mail real, KMS/object storage, backend de rate limit distribuído).
