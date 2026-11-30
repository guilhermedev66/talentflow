# ADR 0001 — Monólito modular em camadas
Status: aceito.
Contexto: projeto solo, deploy em serviços gratuitos.
Decisão: um deployable, camadas Domain/Application/Infrastructure/Api, sem microserviços e sem CQRS/mediator por padrão.
Consequência: simples de operar; fronteiras protegidas por testes de arquitetura.
