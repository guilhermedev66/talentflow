# M1 — Identity & Organizations: spec de design

Escopo: ASP.NET Core Identity, registro/login, JWT + refresh rotation, revogação, organizações, memberships, roles/permissões, tenant context, isolamento, migrations PostgreSQL.

## Modelo
- `ApplicationUser : IdentityUser<Guid>` (Email único, DisplayName, CreatedAt, IsActive). Vive em Infrastructure (Identity); Domain não referencia Identity.
- `Organization` (Id, Name, Slug único, CreatedAt, IsActive). Domain.
- `Membership` (Id, UserId, OrganizationId, Role: Recruiter | OrganizationAdmin, CreatedAt, RemovedAt?). Índice único (UserId, OrganizationId) onde RemovedAt is null.
- Roles globais (Identity roles): `Candidate`, `Recruiter`, `OrganizationAdmin`, `PlatformAdmin`. Recruiter/OrganizationAdmin são *por organização* (Membership); a claim global só distingue Candidate vs staff vs PlatformAdmin.
- `RefreshToken` (Id, UserId, TokenHash SHA-256, FamilyId, CreatedAt, ExpiresAt, UsedAt?, RevokedAt?, ReplacedById?, CreatedByIp?).

## Regras de segurança (obrigatórias)
1. **Registro público** (`POST /api/auth/register`): cria SOMENTE Candidate. O DTO não tem campo de role/org. Nenhum caminho público cria Recruiter/OrganizationAdmin/PlatformAdmin.
2. **Criação de organização** (`POST /api/organizations`): usuário autenticado cria a org e vira OrganizationAdmin dela (Membership). Isso NÃO concede nenhum privilégio em outras orgs nem PlatformAdmin.
3. **Convites/gestão de equipe**: OrganizationAdmin adiciona membro existente por email com role Recruiter ou OrganizationAdmin, só na própria org. Não pode rebaixar/remover o último OrganizationAdmin.
4. **PlatformAdmin**: nunca por API pública. Seed apenas via configuração/comando explícito de desenvolvimento (`Seed:PlatformAdmin` por variável de ambiente; desabilitado por padrão; recusado se `ASPNETCORE_ENVIRONMENT=Production` sem flag explícita).
5. **JWT**: access token curto (15 min), HS256 com chave ≥ 32 bytes vinda de configuração (`Jwt:SigningKey`), sem default no repositório; app falha ao iniciar se ausente fora de Testing/Development-com-user-secrets. Validar issuer, audience, lifetime, assinatura, `ClockSkew` ≤ 30s. Claims: sub, jti, email, role global, `sid` (id da sessão/família). **Organização NUNCA vem de claim confiável do cliente**: o tenant ativo é resolvido por header `X-Organization-Id` e validado no servidor contra Memberships ativos do usuário a cada request.
6. **Refresh token**: opaco aleatório (≥ 32 bytes CSPRNG), armazenado só como hash. Rotação a cada uso. Reuso de token já usado/revogado = replay → revogar TODA a família e retornar 401. Expiração absoluta 14 dias. Logout revoga a família. `POST /api/auth/logout-all` revoga todas as sessões do usuário. Trocar senha/desativar usuário revoga tudo. Rotação deve ser atômica (concorrência: dois refresh simultâneos com o mesmo token → no máximo um sucesso).
7. **Senhas**: política Identity (mín. 10, sem exigir símbolos arbitrários), lockout (5 falhas, 15 min), mensagens de erro de login genéricas (sem enumeração de usuário), registro com email duplicado retorna 409 (enumeração via registro é aceita e documentada no ADR, mitigada por rate limiting). Security QA deve opinar sobre essa decisão.
8. **Rate limiting**: limiter por IP em `/api/auth/*` (ex.: 10/min login e register, 20/min refresh), 429 com Problem Details.
9. **Tenant isolation**: toda entidade com `OrganizationId` implementa `ITenantEntity`; `DbContext` aplica query filter global usando `ICurrentTenant`; acesso a recurso de outra org retorna **404** (não 403, para não vazar existência). Operações administrativas ignoram o filtro apenas via método explícito e auditado. `OrganizationId` nunca é aceito do body para decidir tenant.
10. **Autorização**: policies baseadas em requirement + recurso (`OrganizationMemberRequirement`, `OrganizationAdminRequirement`) avaliadas contra Membership no banco, nunca contra claim de role de org. `[Authorize]` por padrão (fallback policy exige usuário autenticado); endpoints anônimos são allow-list explícita (register, login, refresh, health).
11. **Erros**: Problem Details sem stack trace em produção; logs sem email/senha/tokens (mascarar).
12. **Auditoria mínima**: tabela `AuditEvent` (Id, At, ActorUserId?, OrganizationId?, Action, TargetType, TargetId, Ip) para login ok/fail, refresh replay, criação de org, mudanças de membership/role.
13. CORS: allow-list configurável (sem `*` com credenciais). Headers: `X-Content-Type-Options`, `Referrer-Policy`, `Cache-Control: no-store` em respostas de auth.

## Endpoints
- `POST /api/auth/register` · `/login` · `/refresh` · `/logout` · `/logout-all` · `GET /api/auth/me`
- `POST /api/organizations` · `GET /api/organizations` (as minhas) · `GET /api/organizations/{id}`
- `GET/POST /api/organizations/{id}/members` · `PATCH .../members/{membershipId}` (role) · `DELETE .../members/{membershipId}`
- `GET /health/live`, `/health/ready` (anônimos, sem detalhes)

## Critérios de aceitação (todos com testes reais em PostgreSQL via Testcontainers)
- Registro cria só Candidate; payload com `role`/`organizationId`/`isAdmin` é ignorado (teste adversarial).
- Candidate não acessa nenhum endpoint de org; Recruiter não gerencia membros; OrganizationAdmin só na própria org.
- Cross-tenant: admin da org A recebe 404 para GET/PATCH/DELETE em recursos da org B; header `X-Organization-Id` de org alheia → 403/404 sem dados.
- Token expirado → 401; assinatura inválida → 401; token de usuário desativado → 401 na próxima request.
- Refresh: rotação funciona; replay do token antigo revoga a família (o token novo também falha); refresh concorrente → um único sucesso; logout/logout-all invalidam; refresh expirado → 401.
- Rate limit: N+1ª tentativa de login → 429.
- Login errado e usuário inexistente retornam a mesma resposta.
- Último OrganizationAdmin não pode ser removido/rebaixado.
- Migration inicial aplica em Postgres limpo; `dotnet ef migrations` reproduzível.
- Nenhum segredo no repositório; `Jwt:SigningKey` só por env/user-secrets.

## Papéis neste milestone
Codex Backend implementa; Security QA revisa o desenho (antes) e o código (depois); Codex QA escreve testes adversariais independentes (não o implementador); Shell roda build/test/migrations; Orchestrator integra e valida.

## Decisões pós-revisão de segurança (docs/security/M1_DESIGN_REVIEW.md) — VINCULANTES
- **B1**: qualquer usuário autenticado pode chamar `POST /api/organizations` (onboarding de empresa); é a ÚNICA rota de org permitida sem Membership. Máx. 3 organizações criadas por usuário; rate limit próprio. A role global continua `Candidate`; autoridade de staff vem SOMENTE de Membership (Recruiter/OrganizationAdmin). Roles globais efetivas: `Candidate` (padrão) e `PlatformAdmin`. Critério "Candidate não acessa endpoint de org" passa a ser: sem Membership, nenhum endpoint de org além de criar/listar as próprias.
- **I1**: a cada request autenticado validar no banco que a sessão (`sid` → família do refresh token) não está revogada e que o usuário está ativo (consulta curta; sem cache nesta fase). Logout/logout-all/troca de senha/desativação têm efeito imediato.
- **I2**: semântica ESTRITA. Consumo atômico (`UPDATE ... WHERE UsedAt IS NULL AND RevokedAt IS NULL`, checando linhas afetadas). Quem perde a corrida recebe 401 e a família é revogada (cliente deve fazer single-flight). Documentar em ADR.
- **I3**: policies exigem `routeOrgId == tenant resolvido` e Membership ativa; `OrganizationId` é atribuído no servidor em gravações; `IgnoreQueryFilters` proibido fora de uma classe única e auditada (teste de arquitetura/grep garante).
- **I4**: remoção/rebaixamento de admin em transação com lock da linha da organização (`SELECT ... FOR UPDATE`), recontando admins ativos dentro da transação.
- **I5**: não existe seed de PlatformAdmin em Production (recusa total). Em Development/Testing, só via `Seed:PlatformAdmin:*` por env/user-secrets. PlatformAdmin NÃO ignora tenant implicitamente; sem rotas de PlatformAdmin no M1.
- **I6**: single-instance, rate limiter em memória; documentar a limitação em docs/SECURITY.md. Limites também em criação de org e mudanças de membership.
- **I7**: refresh token trafega no corpo JSON (sem cookie ⇒ sem CSRF ambient); cliente guarda em memória/sessionStorage; nunca em URL nem em logs. Trade-off de XSS documentado em docs/SECURITY.md.
- **O1**: 409 no registro aceito. **O2**: IP guardado só em AuditEvent/RefreshToken; retenção a definir no M8. **O3**: CORS fail-closed (lista vazia = nenhuma origem). **O4**: validador com allow-list explícita HS256; rotação de chave documentada como pendência futura.
