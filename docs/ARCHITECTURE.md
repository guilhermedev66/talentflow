# Arquitetura
Monólito modular em camadas: Domain ← Application ← Infrastructure ← Api. Módulos (Identity, Organizations, Candidates, Recruitment, Applications, Assessments, Interviews, Notifications, Analytics, Auditing) viverão como pastas/namespaces dentro das camadas. Regras de dependência verificadas em `tests/TalentFlow.ArchitectureTests`.
