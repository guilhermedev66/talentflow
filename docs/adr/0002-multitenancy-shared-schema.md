# ADR 0002 — Multi-tenancy por OrganizationId (schema compartilhado)
Status: aceito.
Decisão: toda entidade de empresa carrega OrganizationId; filtro global no EF mais checagem de autorização por recurso no backend. O perfil de candidato é global.
Consequência: testes adversariais cross-tenant são obrigatórios a cada milestone que toque dados.
