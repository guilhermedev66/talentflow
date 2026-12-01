# M7 — Revisão independente de desenho de segurança (Interviews, Notifications & Invitations)

**Escopo:** revisão somente leitura de `docs/M7_SPEC.md` (rascunho de outro agente), confrontada com `docs/M6_SPEC.md`, `docs/security/M6_DESIGN_REVIEW.md`, `docs/SECURITY.md` (ordem global de locks), `docs/DOMAIN_RULES.md` (M2–M6), `docs/API_CONTRACTS.md` (M1–M6) e o código existente (`AuthService`, `OrganizationsController`, `MembershipQueries`, `CandidateAssessmentQueries`, `ApplicationService`, `PipelineService`, `JobStageService`, `ApplicationDbContext`, `Program.cs`, `LayerDependencyTests` e a suíte de testes que consome `/members`). Nenhum arquivo de `src/` ou `tests/` foi alterado; `dotnet` não foi executado. Os itens abaixo são lacunas, conflitos e riscos de **desenho**, anteriores à implementação.

## Resumo por severidade

- **BLOCKER:** 4
  - **B1** — Fronteira de tenant, `IgnoreQueryFilters`, `ValidateTenantWrites` e `no-store`: quatro fluxos globais/cross-tenant (entrevistas do candidato, leitura/marcação de notificações, aceite de convite sem membership e worker do outbox) colidem com o filtro de tenant, com `ValidateTenantWrites`, com a allowlist de `LayerDependencyTests` e com o middleware central de `Cache-Control: no-store`.
  - **B2** — Convite de membro com contradições estruturais: exigência de "e-mail verificado" inexistente no M1–M6 (`EmailConfirmed` é sempre `false`), paradoxo de entrega do token bruto vs "só o hash em banco" e `Notification.PayloadJson` (inclusive para e-mail sem conta), regra vaga de escalada para `OrganizationAdmin` e impacto não planejado da remoção de `POST /members` (17 referências diretas + 39 chamadas a `AddMemberAsync` em 15+ arquivos de teste e `API_CONTRACTS.md`).
  - **B3** — Constraint `EXCLUDE USING gist` estruturalmente inexequível no modelo proposto: `InterviewParticipant` não possui intervalo/status e `Interview` não possui `CandidateUserId`; risco de oráculo cross-tenant de agenda de candidato, dessincronização de slots em cancelamentos em lote (`Reject`/`Withdraw`/`Hire`), ausência da extensão `btree_gist` e tratamento de SQLSTATE `23P01` (`ExclusionViolation`).
  - **B4** — Ordem global de locks em conflito com `docs/SECURITY.md` e TOCTOU de remoção de participante: `advisory(user) → Organizations` contradiz `SECURITY.md:153` (`Organizations` sempre primeiro); criação de entrevista sem lock em `Organizations` não fecha o TOCTOU contra `OrganizationsController.Remove`; `Confirm`/`Decline` apenas com `Interview FOR UPDATE` permite corrida com `Reject`/`Withdraw`/`Move`.
- **IMPORTANT:** 7 — **I1** `MeetingUrl` (IPs ofuscados/SSRF indireto/IDN/phishing/coerência de `Mode`/ocultação pós-término); **I2** conflito de interesse (membro-candidato da mesma vaga), oráculo de `userId` em participantes, `Recruiter` sem acesso a `GET /members` e `JobStageService.IsReferencedAsync`; **I3** outbox transacional (escopo determinístico de `DedupeKey`, vazamento de etapas ocultas/rejeição/URLs no payload, `ReadAt` vs entrega, lease do worker e `NotificationPreference`); **I4** privacidade do candidato (`LeadDisplayName` vs M5 regra 10), máquina de estados completa da entrevista e fuso/DST (rejeitar timestamp sem offset); **I5** segurança do token de convite (normalização compatível com Identity, erro uniforme anti-enumeração, expiração preguiçosa no índice único/teto de 100 e papel do `PlatformAdmin`); **I6** rate limits faltantes/tetos por IP encadeados, paginação e anti-spam de reagendamentos; **I7** auditoria fechada, exportação LGPD (M2) e retenção de `Interview`/`OrganizationInvitation` para o M8.
- **OPTIONAL:** 4 — **O1** `ApplicationEvent` para entrevistas na linha do tempo; **O2** granularidade de `DurationMinutes` e fuso de exibição; **O3** `Idempotency-Key` em `POST /interviews`; **O4** `SensitiveAttributeRules` em `Location`.

Os `BLOCKER` exigem decisão explícita na spec antes do início da implementação. Os demais viram controles e testes vinculantes pós-revisão. Lacunas de modelo e conflitos com M1–M6 estão nas duas seções finais.

---

## BLOCKER

### B1 — Fronteira de tenant, `IgnoreQueryFilters`, `ValidateTenantWrites` e `no-store` em rotas globais e no worker

**Trechos:**
- `M7_SPEC.md:12-17`: `Interview`, `InterviewParticipant`, `Notification` e `OrganizationInvitation` são todas `ITenantEntity`.
- `M7_SPEC.md:21, 23, 24`: candidato acessa entrevistas sem `X-Organization-Id`; convidado aceita convite por token (ainda não é membro da org); usuário lê/marca como lida as próprias notificações (`RecipientUserId == sub`) em todas as orgs; worker de outbox roda em background sem tenant.
- Código: `ApplicationDbContext.cs:439-440` (`HasQueryFilter(TenantOrganizationId != null && OrganizationId == TenantOrganizationId)`), `:489-510` (`ValidateTenantWrites`), `Program.cs:214-216` (`no-store` apenas em `/api/auth`, `/api/candidates`, `/api/organizations`, `/api/jobs`), `Program.cs:237-253` (`TenantMiddleware` exige membership ativa para qualquer `X-Organization-Id` em `/api/organizations`), `LayerDependencyTests.cs:69-77` (allowlist restrita a `MembershipQueries`, `PublicJobQueries`, `CandidateApplicationQueries` e `CandidateAssessmentQueries`).

**Impacto:**
1. Sem definir exatamente a allowlist de `IgnoreQueryFilters` para M7, há quatro novos caminhos sem tenant (`Candidate` em entrevistas, `User` em notificações, `User` no aceite de convite e `OutboxWorker`) que quebrarão `LayerDependencyTests` ou induzirão bypass ad-hoc em controllers/serviços.
2. `ValidateTenantWrites` rejeita qualquer `Add`/`Update` em `ITenantEntity` cujo `OrganizationId != TenantOrganizationId`:
   - Em `POST /api/invitations/accept`, o usuário não tem tenant; se o implementador aceitar `organizationId` do cliente ou contornar `ValidateTenantWrites`, cria vetor de escrita cross-tenant.
   - Em `POST /api/candidates/me/interviews/{id}/confirm|decline`, `OrganizationId` precisa ser definido no servidor a partir da `Application` travada (igual ao M6).
   - No `OutboxWorker`, um único lote de 50 notificações atravessa **múltiplas organizações**; manter `Notification` sujeita ao ChangeTracker com `TenantOrganizationId` único fará `SaveChangesAsync` falhar em lotes multi-tenant (ou induzirá o worker a alterar `tenant.OrganizationId` de forma frágil em loop).
   - Em `PATCH /api/notifications/{id}/read`, o usuário pode ler e marcar como lidas notificações de organizações das quais **não é membro** (candidato) ou até de organizações das quais foi removido depois.
3. O middleware central de cabeçalhos em `Program.cs:214-216` **não cobre** `/api/invitations/**` nem `/api/notifications/**`; erros `401`/`404`/`429` ou respostas dessas rotas ficariam sem `Cache-Control: no-store` centralizado (violando `M7_SPEC.md:30`).

**Correção concreta:**
- Definir na spec e na allowlist de `LayerDependencyTests.cs` (e `docs/SECURITY.md`) no máximo **duas** novas classes auditadas em `TalentFlow.Infrastructure/Persistence`:
  1. `CandidateInterviewQueries` (leitura e lock das entrevistas do próprio `Application.CandidateUserId == sub`, projeções em `record`, jamais entidade).
  2. `UserInboxAndInvitationQueries` (ou `InvitationQueries` + `NotificationQueries`): leitura/marcação de notificações sempre filtrada por `RecipientUserId == sub`; busca de convite **exclusivamente por `TokenHash` exato** (nunca por `Id` sem tenant); claim e atualização de estado do outbox via SQL/`ExecuteUpdateAsync` set-based condicionado ao estado.
- Em todas as escritas cross-tenant do usuário (`confirm`/`decline` de entrevista e `accept` de convite), definir `tenant.OrganizationId` no servidor **exclusivamente** a partir da entidade travada (`application.OrganizationId` ou `invitation.OrganizationId`), nunca de parâmetro ou corpo do cliente.
- Reavaliar se `Notification` deve ser `ITenantEntity`: como pertence ao `RecipientUserId` (que pode receber notificações de N organizações, e no futuro até eventos sem organização), **ou** ela não implementa `ITenantEntity` (tendo `OrganizationId` opcional informativo e autorização estritamente por `RecipientUserId == sub`), **ou** continua `ITenantEntity` mas toda leitura/escrita cross-tenant fica encapsulada em `NotificationQueries` com `ExecuteUpdateAsync` set-based no worker e no `MarkAsRead`.
- Estender `Program.cs:214-216` para forçar `Cache-Control: no-store` em `/api/invitations` e `/api/notifications` (em qualquer status, incluindo `401`/`404`/`429`).

**Teste de regressão:** (a) `LayerDependencyTests` falha se `IgnoreQueryFilters` aparecer fora da allowlist atualizada; (b) candidato B pedindo/confirmando `interviewId` de A → 404 uniforme; (c) usuário B lendo/marcando `notificationId` de A → 404 uniforme; (d) `POST /api/invitations/accept` com `organizationId`/`role`/`userId` extras no corpo ignora esses campos; (e) respostas 200/400/404/429 em `/api/invitations/**` e `/api/notifications/**` carregam `Cache-Control: no-store`.

---

### B2 — Convite de membro: contradições estruturais (`EmailConfirmed` inexistente, entrega do token vs hash em banco, escalada para Admin e impacto da remoção do `POST /members`)

**Trechos:**
- `M7_SPEC.md:3`: *"Sem envio real de e-mail neste milestone: a entrega passa por `INotificationSender` (implementação de desenvolvimento só registra id/tipo; provedor real = M9/deploy)."*
- `M7_SPEC.md:15`: *"`Notification` (ITenantEntity) = linha do outbox: Id, OrganizationId, RecipientUserId, Type, PayloadJson (somente ids e códigos)..."*
- `M7_SPEC.md:17`: *"`OrganizationInvitation` (ITenantEntity): ... Email normalizado, Role (nunca `OrganizationAdmin` sem confirmação de Admin existente), TokenHash (token ≥ 256 bits, só o hash em banco, uso único), ExpiresAt (7 dias) ... O aceite exige usuário autenticado **com o mesmo e-mail verificado**; sem enumeração de contas (resposta idêntica exista ou não a conta); `POST /members` direto por e-mail é removido/substituído pelo convite."*
- Código: `AuthService.cs:34` cria `ApplicationUser` com `EmailConfirmed = false` (não existe verificação de e-mail em M1–M6; `Program.cs:45-56` não habilita `RequireConfirmedEmail`). `OrganizationsController.cs:83-111` implementa `POST /api/organizations/{id}/members`. Em `tests/`, há **17 referências diretas a `/members`** e **39 chamadas a `AddMemberAsync`** em 15+ arquivos de teste (M1, M3, M4, M5, M6), além do contrato em `docs/API_CONTRACTS.md:24`.

**Impacto:**
1. **Contradição bloqueante em "e-mail verificado":** hoje **nenhum** usuário registrado via `POST /api/auth/register` possui `EmailConfirmed = true`, e o M7 não envia e-mail real. Se o código exigir `user.EmailConfirmed == true`, **ninguém conseguirá aceitar convites**; se o código omitir silenciosamente a checagem sem decisão documentada, fica em aberto o risco de pré-registro de conta por terceiros com e-mail não verificado.
2. **Paradoxo entre "só o hash em banco" e entrega via outbox (`Notification`):** o worker do outbox lê somente o banco de dados. Como `OrganizationInvitation` guarda apenas `TokenHash`, o worker **não consegue recuperar o token bruto** para enviar ao convidado! Se alguém colocar o token bruto em `Notification.PayloadJson`, destrói a garantia *"só o hash em banco"* (`:17`) e *"somente ids e códigos"* (`:15`), e **vaza o segredo em `GET /api/notifications`**. Pior: quando o e-mail convidado ainda **não tem conta** na plataforma, não há `RecipientUserId` válido para a FK de `Notification`, e criar `Notification` somente quando a conta existe introduz diferença observável/timing (enumeração de contas).
3. **Regra de escalada para `OrganizationAdmin` indefinida:** criar convite já é Admin-only (`:23`). A frase *"nunca `OrganizationAdmin` sem confirmação de Admin existente"* não define o mecanismo: seria reautenticação por senha (como M2), aprovação por um **segundo** Admin (inviável em organizações com 1 único Admin), ou proibir convite direto como `OrganizationAdmin` (convidando como `Recruiter` e promovendo via `PATCH /members/{id}`)?
4. **Remoção de `POST /members` sem plano de migração de contratos e testes:** apagar `OrganizationsController.AddMember` quebra imediatamente `AdversarialHarness.AddMemberAsync` (usado por M1, M3, M4, M5 e M6) e os testes dedicados em `AuthorizationAndTenantTests`, `MembershipAdversarialTests`, `IntegrityAndConcurrencyRound2Tests`, `RbacAndRateLimitRound2Tests` e `M5CodeReviewFollowupTests`, além de invalidar `docs/API_CONTRACTS.md:24`.

**Correção concreta:**
- **Decisão vinculante sobre entrega do token (sem persistir token bruto):**
  - `OrganizationInvitation` grava **apenas `TokenHash = SHA-256(rawToken)`** (32 bytes de `RandomNumberGenerator`, Base64Url) e **nunca** grava o token em `Notification.PayloadJson`, `AuditEvent` ou logs.
  - A entrega do convite usa uma interface dedicada `IInvitationDelivery` (ou método dedicado em `INotificationSender`, ex.: `SendInvitationAsync(InvitationDeliveryMessage, ct)`) invocada **após o commit** da transação de `POST /invitations` (fora do outbox persistido; em `Development` loga somente `invitationId`, nunca `rawToken` nem `email`; em `Testing` um fake em memória captura `(email, rawToken)` para os testes). Não retornar `rawToken` na resposta HTTP de `POST /invitations` (assim, em produção/M9, a posse do token comprova entrega ao e-mail convidado; se o produto optar por "link copiável 1×", registrar explicitamente essa troca de modelo de ameaça).
  - Resposta de `POST /api/organizations/{orgId}/invitations`: `201 { id, email, role, status: "Pending", expiresAt }` **idêntica** exista ou não conta com aquele e-mail (nunca consultar `AspNetUsers` para devolver `404`!). `409` apenas para quem já é membro ativo da **própria** org (já visível ao Admin em `GET /members`), convite `Pending` não expirado duplicado para `(orgId, NormalizedEmail)` ou teto de 100 pendentes.
- **Decisão vinculante sobre `EmailConfirmed`:** no M7 (sem verificação de e-mail em M1–M6), exigir em `POST /api/invitations/accept`: usuário autenticado (`IsActive == true`) cujo `user.NormalizedEmail == invitation.NormalizedEmail` (mesmo normalizador do Identity). Registrar explicitamente em `docs/SECURITY.md` como risco residual até o M9 (quando a verificação de e-mail no registro for ligada e/ou `EmailConfirmed` exigido para o aceite).
- **Decisão vinculante sobre `OrganizationAdmin` no convite (escolher uma):**
  - **Opção A (recomendada, menor superfície):** convite cria apenas `Recruiter` (qualquer tentativa de `role = OrganizationAdmin` no convite → `400`), e a promoção a `OrganizationAdmin` ocorre apenas após o aceite, via `PATCH /api/organizations/{id}/members/{membershipId}` existente.
  - **Opção B:** permitir `role = OrganizationAdmin` no convite exigindo confirmação explícita da **senha do Admin** no corpo (`confirmPassword`, validada com `CheckPasswordSignInAsync(lockoutOnFailure: true)` como no M2), protegendo contra escalada por JWT roubado e funcionando em orgs com 1 único Admin.
- **Migração explícita do `POST /members`:** remover `POST /api/organizations/{id}/members` de `OrganizationsController` (fechando o risco aceito I4 do M1), atualizar `docs/API_CONTRACTS.md` e `docs/SECURITY.md`, atualizar `AdversarialHarness.AddMemberAsync` para criar convite → capturar token no fake `IInvitationDelivery` → aceitar como o usuário convidado, e migrar os 5 arquivos de teste que chamam `POST /members` diretamente para cobrir `POST /invitations` + `POST /api/invitations/accept` + teste explícito de que `POST /api/organizations/{id}/members` não é mais aceito.

**Teste de regressão:** `POST /api/organizations/{id}/members` → `404`/`405`; `POST /invitations` para e-mail existente vs inexistente devolve mesma resposta `201` (sem oráculo); varredura no banco (`OrganizationInvitations`, `Notifications`, `AuditEvents`) e logs confirma ausência de `rawToken`; aceite por conta com outro e-mail / token revogado / expirado / já usado → mesmo erro uniforme; corrida de dois `accept` simultâneos → 1×`200`, 1×erro, 1 `Membership`; escalada para `OrganizationAdmin` bloqueada conforme opção escolhida.

---

### B3 — Constraint `EXCLUDE USING gist` inviável no modelo proposto, oráculo cross-tenant de agenda e sincronização de slots

**Trechos:**
- `M7_SPEC.md:12-14`: `Interview` tem `ApplicationId`, `StartsAt`, `DurationMinutes`, `Status` (sem `CandidateUserId`); `InterviewParticipant` tem `InterviewId`, `UserId`, `Role` (sem `StartsAt`, `DurationMinutes`, `Status`). `:14`: *"Conflito: dois intervalos `[StartsAt, StartsAt+Duration)` de um mesmo participante em entrevistas `Proposed|Confirmed` não podem se sobrepor; conflito do **mesmo candidato** idem. Garantido por constraint `EXCLUDE USING gist` (btree_gist) sobre `tstzrange` por participante/candidato **e** checagem de domínio; a corrida de duas criações simultâneas resolve em 409 `interview_conflict`, nunca 500."*

**Impacto:**
1. **Impossibilidade no PostgreSQL:** uma constraint `EXCLUDE USING gist` só pode indexar colunas **da própria tabela**. Sem `Slot` (`tstzrange`) e estado ativo na tabela de participantes, e sem `CandidateUserId` + `Slot` em `Interview`, a constraint descrita **não pode ser criada** na migration.
2. **Oráculo cross-tenant de agenda do candidato (e de entrevistadores multi-org):**
   - Se a constraint de candidato for global `(CandidateUserId WITH =, Slot WITH &&)`, a Organização B tentando agendar entrevista às 14h recebe `409 interview_conflict` porque o candidato tem entrevista confirmada na **Organização A** às 14h — vazando informação privada sobre o processo seletivo do candidato em outra empresa (e permitindo sondagem de disponibilidade do candidato por uma org maliciosa)!
   - O mesmo ocorre se um recrutador pertencer a duas organizações e o conflito for global sem `OrganizationId`.
3. **Dessincronização silenciosa de slots (DoS lógico):** se `Slot`/`IsActive` forem desnormalizados em `InterviewParticipant` (ou tabela de slots), qualquer transição de `Interview` para `DeclinedByCandidate`/`Cancelled`/`Completed` (inclusive cancelamentos em lote por `Reject`/`Hire`/`Withdraw`) ou reagendamento (`StartsAt`/`DurationMinutes`) que esquecer de atualizar as linhas de slot deixará o participante/candidato **permanentemente travado** naquele intervalo.
4. **Extensão `btree_gist` e SQLSTATE `23P01`:**
   - `EXCLUDE USING gist` combinando `uuid`/`text` com `tstzrange` exige `CREATE EXTENSION IF NOT EXISTS btree_gist;` (requer privilégio adequado no banco de produção — precisa constar do runbook/migration).
   - O erro lançado pelo PostgreSQL em violação de constraint `EXCLUDE` é **`23P01` (`PostgresErrorCodes.ExclusionViolation`)**, não `23505` (`UniqueViolation`). Tratar apenas `UniqueViolation` deixará a corrida estourar `500`.

**Correção concreta:**
- **Desenho executável com tabela única de slots (recomendado) ou colunas sincronizadas:**
  - Adicionar `CandidateUserId` (copiado de `Application.CandidateUserId` no servidor) e `EndsAt` (`StartsAt + DurationMinutes`, com `CHECK ("EndsAt" > "StartsAt")`) em `Interview`.
  - Criar tabela dedicada `InterviewSlot` (ou desnormalizar `OrganizationId`, `Slot` `tstzrange` `'[)'`, `IsActive` bool em `InterviewParticipant` + `Interview`): com uma tabela única `InterviewScheduleSlot (InterviewId, OrganizationId, UserId, Kind {Candidate, Participant}, Slot tstzrange, IsActive bool)`, **uma única** constraint GiST cobre tanto candidato quanto entrevistadores, e **um único** `ExecuteUpdateAsync` libera ou atualiza todos os slots na mesma transação em reagendamento, cancelamento, recusa, conclusão e `CancelOpenInterviewsAsync`!
- **Decisão vinculante sobre escopo da exclusão (eliminar oráculo cross-tenant):**
  - Escopar a constraint por organização: `EXCLUDE USING gist ("OrganizationId" WITH =, "UserId" WITH =, "Slot" WITH &&) WHERE ("IsActive" = TRUE)`. Assim, a Org B nunca descobre se um candidato ou membro tem entrevista na Org A; conflitos cross-org são resolvidos pelo próprio candidato ao recusar (`DeclinedByCandidate`) o segundo convite.
- Incluir `CREATE EXTENSION IF NOT EXISTS btree_gist;` na migration e documentar como pré-requisito operacional em `docs/SECURITY.md`.
- Capturar `PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation }` (`23P01`) em criação e reagendamento, retornando `409` com código genérico `interview_conflict` (sem revelar qual participante ou qual entrevista colidiu).

**Teste de regressão:** (a) duas criações simultâneas com horários sobrepostos para o mesmo entrevistador em candidaturas diferentes → 1×`201`, 1×`409 interview_conflict`, 0×`500`; (b) duas criações simultâneas sobrepostas para o mesmo candidato em duas vagas da mesma org → 1×`201`, 1×`409 interview_conflict`; (c) entrevistas adjacentes (`10:00–11:00` e `11:00–12:00`) → ambas `201`; (d) `Cancel`, `DeclinedByCandidate`, `Completed`, `Reject`, `Withdraw` e `Hire` liberam imediatamente o slot para novo agendamento; (e) agendamento na Org B no mesmo horário de entrevista na Org A não revela conflito cross-tenant.

---

### B4 — Ordem global de locks em conflito com `SECURITY.md` e lacunas de serialização (TOCTOU de participante e corridas com pipeline)

**Trechos:**
- `M7_SPEC.md:27`: *"Ordem global estendida: `advisory(user) → Organizations → Job → Application → Questionnaire → Version → Assignment → Interview → Notification`; nunca `AspNetUsers` fora do AuthService. Criar entrevista: Job SHARE → Application UPDATE → insert (constraint de exclusão resolve a corrida entre participantes). Confirmar × cancelar × reagendar serializados por `Interview FOR UPDATE`; um vence, o outro 409/412; zero 500/40P01."*
- `M7_SPEC.md:30`: *"≤ 20 entrevistas abertas por candidatura; ≤ 500 por org; convites pendentes ≤ 100 por org."*
- `M7_SPEC.md:33`: *"participante não-membro/removido rejeitado (inclusive TOCTOU de remoção sob lock)."*
- Código e docs: `docs/SECURITY.md:153` (*"`Organizations FOR UPDATE` ... always comes first and nothing else is taken before it"*); `OrganizationsController.cs:36` (trava `AspNetUsers FOR UPDATE` fora do `AuthService`), `:137,155` (`Remove` trava `Organizations FOR UPDATE`); `ApplicationService.WithdrawAsync:124` (trava `Application FOR UPDATE` → cancelamentos em lote); `PipelineService.cs:59-72` (`Job FOR SHARE → Application FOR UPDATE`).

**Impacto:**
1. **Conflito de ordem global:** colocar `advisory(user) → Organizations` contradiz `SECURITY.md:153` (`Organizations` sempre primeiro). Se um fluxo futuro adquirir `Organizations` após `advisory(user)` enquanto outro adquirir `advisory(user)` após `Organizations`, cria ciclo. Além disso, `OrganizationsController.Create:36` já trava `AspNetUsers FOR UPDATE` (documentar a exceção exata junto a `AuthService`).
2. **TOCTOU de remoção de participante não fechado pelo plano atual:** `OrganizationsController.Remove` trava `Organizations FOR UPDATE`, mas a spec propõe criar entrevista com apenas `Job FOR SHARE → Application FOR UPDATE`. Sem nenhum lock em `Organizations`, `Remove(participant)` e `CreateInterview` rodam em paralelo: `CreateInterview` lê `Membership.RemovedAt == null`, `Remove` comita `RemovedAt = now`, e `CreateInterview` comita um ex-membro como entrevistador!
3. **Corrida `Confirm`/`Decline` × `Reject`/`Withdraw`/`Hire`/`Move`:** se `Confirm`/`Decline` travar apenas `Interview FOR UPDATE` (sem `Job FOR SHARE → Application FOR UPDATE`), entra em corrida direta com `Reject`/`Hire`/`Withdraw` (que travam `Application FOR UPDATE` → `UPDATE Interviews`) e com `Move` (que move a candidatura para fora da etapa `Interview`), podendo gerar deadlock ou deixar entrevista `Confirmed` em candidatura `Rejected`/`Withdrawn`/`Hired` ou fora da etapa `Interview`!
4. **Teto de 500 entrevistas abertas por org sem lock serializador:** tentar travar `Organizations FOR UPDATE` depois de `Job`/`Application` causaria deadlock; travar `Organizations FOR UPDATE` antes de `Job` em toda criação de entrevista criaria contenção global desnecessária. A decisão (exato vs best-effort sob `Organizations FOR SHARE`, igual ao teto de 200 atribuições abertas do M6) precisa ser explícita.

**Correção concreta:**
- Fixar a ordem global única em `docs/SECURITY.md` e `M7_SPEC.md`:
  **`Organizations` → `advisory(user)` → `Job` → `Application` → `Questionnaire` → `Version` → `Assignment` → `Interview` → `InterviewSlot` → `Notification`** (com `AspNetUsers` travada `FOR UPDATE` exclusivamente em `AuthService` e `OrganizationsController.Create`, que nunca tocam `Organizations` existentes — grafo comprovadamente acíclico).
- **Criar / reagendar entrevista (recrutador):** `Organizations FOR SHARE` (permite paralelismo entre entrevistas da mesma org, mas serializa contra `OrganizationsController.Remove`/`ChangeRole` que usam `Organizations FOR UPDATE`, fechando o TOCTOU de remoção de participante e desativação da org!) → `Job FOR SHARE` → `Application FOR UPDATE` → (`Interview FOR UPDATE` no reagendamento) → revalidar ator e **todos** os participantes em `Memberships (RemovedAt == null)` → checar teto de 20 abertas na candidatura (exato) e 500 abertas na org (best-effort documentado, igual M6) → gravar `Interview` + slots + `Notification`.
- **Confirmar / recusar entrevista (candidato):** `advisory(InterviewScope, user)` → `Job FOR SHARE` → `Application FOR UPDATE` → `Interview FOR UPDATE` → validar `Application.Status == Active`, etapa atual `Kind == Interview`, vaga não `Archived`, `If-Match`, `Interview.Status == Proposed`, `now < StartsAt` → atualizar `Interview` + slots + `Notification`.
- **Cancelar / completar entrevista (recrutador):** `Job FOR SHARE` → `Application FOR UPDATE` → `Interview FOR UPDATE` → atualizar `Interview` + slots + `Notification`.
- **`Reject` / `Hire` / `Withdraw`:** chamam `InterviewLifecycle.CancelOpenInterviewsAsync(db, app.Id, now, ct)` dentro da mesma transação após `Application FOR UPDATE` (atualizando `Interview` + `InterviewSlot.IsActive = false` + inserindo `Notification` de cancelamento).
- **Convites:** `CreateInvitation` trava `Organizations FOR UPDATE` (teto exato de 100 pendentes + revalidação de Admin + expiração preguiçosa); `AcceptInvitation` trava `Organizations FOR UPDATE` → `OrganizationInvitation FOR UPDATE` → insere `Membership` + marca `Accepted`; `RevokeInvitation` trava `Organizations FOR SHARE` (ou `FOR UPDATE`) → `OrganizationInvitation FOR UPDATE`.

**Teste de regressão:** TOCTOU real com conexão paralela travando `Organizations` durante `Remove(participant)` × `POST /interviews` → participante removido rejeitado; corridas determinísticas `confirm×cancel`, `confirm×reschedule`, `confirm×reject`, `confirm×withdraw`, `confirm×move_out_of_stage`, `accept×revoke`, `accept×accept`, `create_invitation×100_cap` → zero `500`/`40P01` e invariantes preservadas.

---

## IMPORTANT

### I1 — `MeetingUrl` (IPs ofuscados, SSRF indireto, phishing/IDN, coerência de `Mode` e vazamento pós-término)

**Trechos:** `M7_SPEC.md:12` (*"`MeetingUrl?` (https apenas, ≤ 500, sem credenciais embutidas, host sem IP literal/localhost)"*), `:21` (*"local/URL somente enquanto `Proposed|Confirmed`"*), `:35`.

**Lacunas e impacto:**
- Bloquear apenas `localhost` e `IPAddress.TryParse` direto falha contra IPs ofuscados (`https://2130706433`, `https://0177.0.0.1`, `https://0x7f000001`, `https://127.1`, `https://[::ffff:127.0.0.1]`), link-local/metadata (`169.254.169.254`, `fe80::/10`, `fd00::/8`), hostnames sem ponto (`https://intranet/meet`), sufixos locais (`.localhost`, `.local`, `.internal`, `.localdomain`, `.arpa`), portas não padrão (`:8443`) e homógrafos IDN (`xn--`).
- A spec não proíbe explicitamente que o backend faça `HTTP HEAD`/preview/resolução DNS da `MeetingUrl` (regra anti-SSRF obrigatória como no M2).
- Falta regra de coerência entre `Mode`, `Location` e `MeetingUrl` (ex.: `Online` exige `MeetingUrl` e proíbe `Location` ou torna-o opcional; `OnSite` exige `Location` e **proíbe** `MeetingUrl`).
- Falta explicitar que `MeetingUrl` e `Location` **nunca** entram em `Notification.PayloadJson` (senão ficam expostas na caixa de notificações mesmo após `Cancelled`/`DeclinedByCandidate`/`Completed`).

**Correção concreta:**
- Validador `MeetingUrlRules` no `Domain`: `Uri.TryCreate(..., UriKind.Absolute)`, esquema `https` estrito, ≤ 500 chars, sem whitespace/controles/bidi (`TextRules`), `UserInfo` vazio, porta padrão (443 ou implícita), `HostNameType == UriHostNameType.Dns`, host ASCII com ao menos um `.`, sem rótulos `xn--` (ou política explícita), rejeitando `localhost`, `*.localhost`, `*.local`, `*.internal`, `*.localdomain`, `*.arpa` e qualquer host que após normalização do `Uri` vire IP literal.
- Coerência: `Online` → `MeetingUrl` obrigatório (`Location` nulo); `OnSite` → `Location` obrigatório (`MeetingUrl` nulo).
- Proibição explícita: **o servidor nunca efetua requisições de rede sobre `MeetingUrl`**; `MeetingUrl` nunca entra em `Notification.PayloadJson`, `AuditEvent`, logs ou erros; para o candidato, `MeetingUrl` e `Location` são `null` fora de `Proposed|Confirmed`.

**Teste de regressão:** matriz adversarial (`javascript:`, `data:`, `http://`, `user:pass@`, `127.0.0.1`, `127.1`, `2130706433`, `0x7f000001`, `0177.0.0.1`, `[::1]`, `[::ffff:127.0.0.1]`, `169.254.169.254`, `localhost`, `foo.localhost`, `foo.internal`, `intranet`, `:8443`, `xn--`, bidi/controle) → `400` sem eco; `OnSite` com `MeetingUrl` → `400`; `MeetingUrl` ausente após `Cancelled`/`DeclinedByCandidate`/`Completed` e ausente em `Notifications`/`AuditEvents`/logs.

---

### I2 — Conflito de interesse (membro-candidato na mesma vaga), oráculo de `userId`, `Recruiter` × `GET /members` e `JobStageService`

**Trechos:** `M7_SPEC.md:6, 13, 20, 33`. Código: `OrganizationsController.cs:71-81` (`GET /members` é Admin-only; `Recruiter → 404`), `JobStageService.cs:99-104` (`IsReferencedAsync`), `DOMAIN_RULES.md` M5 regra 12.

**Lacunas e impacto:**
1. **Conflito de interesse incompleto vs M5 regra 12:** proibir apenas *"o candidato da candidatura"* permite que um membro que também é **candidato concorrente na mesma vaga** seja adicionado como `Lead`/`Panel` na entrevista de seus concorrentes ou agende/cancele as entrevistas deles!
2. **Incompatibilidade de descoberta de entrevistadores para `Recruiter`:** `Recruiter` pode criar entrevistas (`:20`) informando `participants: [{ userId, role }]`, mas `GET /api/organizations/{id}/members` é **Admin-only** (`API_CONTRACTS.md:23`, testado em `AuthorizationAndTenantTests.cs:94`). Sem um endpoint mínimo de diretório de entrevistadores (ou especificação explícita), um `Recruiter` não consegue descobrir os `userId`s dos colegas (e tentar abrir `GET /members` quebraria o contrato de segurança do M1!).
3. **Oráculo de `userId` em `participants`:** diferenciar `404` (usuário não existe) vs `400` (não é membro da org) vs `409` (removido) cria oráculo de enumeração de `userId` global.
4. **Remoção de etapa `Interview` em uso:** `JobStageService.IsReferencedAsync` ainda não checa `db.Interviews.AnyAsync(i => i.StageId == stageId, ct)`; remover uma etapa `Interview` já referenciada por entrevista estouraria `500` na FK `Restrict` em vez de `409 stage_in_use`.

**Correção concreta:**
- Estender conflito de interesse: (a) candidato da candidatura → `404` em todas as rotas de recrutador sobre ela e proibido em `participants`; (b) membro com **qualquer** candidatura na mesma vaga → `409 conflict_of_interest` ao criar/reagendar/cancelar/completar entrevistas de outras candidaturas da mesma vaga e proibido como participante (alinhado ao M5 regra 12).
- Responder `400` uniforme (`participants_invalid`) para qualquer `userId` inexistente, de outra org, removido, inativo, duplicado ou dono da candidatura (zero oráculo).
- Preservar `GET /api/organizations/{id}/members` como **Admin-only** (`Recruiter → 404`); se `Recruiter` precisar escolher colegas entrevistadores, adicionar endpoint dedicado e mínimo `GET /api/organizations/{orgId}/interviewers` (`OrganizationRouteMember`, `interviews-read`) retornando **apenas** `{ userId, displayName }` de membros ativos (sem `email`, sem `role`, sem `membershipId`, paginado).
- Adicionar `|| await db.Interviews.AnyAsync(i => i.StageId == stageId, ct)` em `JobStageService.IsReferencedAsync`.
- Fixar ordem `404 → 428/412 → 409 → 400` e uso obrigatório de `JobApiSupport.TryParseNamedEnum` em todos os novos enums (`InterviewMode`, `ParticipantRole`, `NotificationType`, `InvitationRole`).

**Teste de regressão:** membro-candidato da mesma vaga como participante ou agendando entrevista de concorrente → rejeitado; participante outsider / outra org / removido / inativo / dono da candidatura → mesmo `400` uniforme; `GET /members` continua `404` para `Recruiter`; `DELETE /stages/{interviewStage}` referenciada por entrevista → `409 stage_in_use`; enum com `+`/`1`/vírgula → `400`.

---

### I3 — Outbox transacional (`Notification`): `DedupeKey`, vazamento de etapas ocultas/rejeição, `ReadAt`, worker e `NotificationPreference`

**Trechos:** `M7_SPEC.md:3, 9, 15, 16, 24, 27, 36`.

**Lacunas e impacto:**
1. **`DedupeKey` sem formato definido:** sem vínculo ao ID do evento/versão (ex.: `stage:{movementId}`, `interview.proposed:{interviewId}:v{version}`), eventos legítimos repetíveis (voltar de etapa, reagendar entrevista 2×, atribuir nova versão de assessment) colidem na unicidade e **derrubam a transação principal** com `UniqueViolation`, ou então perdem a deduplicação.
2. **Vazamento de sigilo via notificações:**
   - Gerar notificação em `PipelineService.MoveAsync` quando `targetStage.VisibleToCandidate == false` vaza ao candidato a existência de etapa oculta (violando `DOMAIN_RULES.md` M5 regra 10).
   - Incluir `ReasonCode`, `Note`, `MeetingUrl`, `Location` ou nomes de entrevistadores em `PayloadJson` viola `M7_SPEC.md:9,15` e M5 regra 10.
3. **Mistura entre fila de entrega externa e caixa de entrada (`ReadAt` ausente):** `Notification` não possui `ReadAt?`, não define se itens `Pending`/`Failed`/`Dead` aparecem em `GET /api/notifications`, nem se desligar uma `NotificationPreference` suprime a gravação da linha ou apenas o envio externo por `INotificationSender`.
4. **Lock longo e reentrega duplicada no worker:** chamar `await sender.SendAsync(...)` mantendo `FOR UPDATE SKIP LOCKED` aberto segura conexão do pool durante I/O externo. Sem estado intermediário `Processing` + lease (`LockedUntil`), dois workers (ou crash) podem duplicar envios ou travar o pool. E `HostedService` rodando no ambiente `Testing` cria flakiness (no M6, `AssessmentExpiryService` é desabilitado em `Testing` em `Program.cs:129` e invocado diretamente pelos testes).
5. **Matriz destinatário × evento ausente:** não está especificado quem recebe cada `NotificationType` (ex.: `InterviewConfirmed`/`Declined` vai aos participantes; `InterviewProposed`/`Rescheduled`/`Cancelled` vai ao candidato e participantes; `AssessmentAssigned`/`StageChanged`/`ApplicationClosed` vai ao candidato).

**Correção concreta:**
- Fechar tabela de `NotificationType`, destinatário, gatilho, `DedupeKey` determinística (baseada em `movementId`/`assignmentId`/`interviewId` + `version` de reagendamento) e `PayloadJson` com allowlist estrita de campos (somente IDs e códigos; **nunca** texto livre, `MeetingUrl`, `Location`, `ReasonCode`, `Note`, nome de etapa oculta ou token).
- Regra vinculante: `MoveAsync` só grava notificação quando `targetStage.VisibleToCandidate == true`; `RejectAsync` grava notificação neutra (`ApplicationClosed`) sem motivo; `HireAsync` grava `ApplicationHired`.
- Adicionar `ReadAt?` (leitura in-app independente de entrega externa) e estado de entrega `Pending | Processing | Sent | Failed | Dead` + `LockedUntil?` (lease de p.ex. 2 min) + índice único `(RecipientUserId, DedupeKey)`.
- Worker em duas fases curtas: (1) `UPDATE ... SET Status='Processing', LockedUntil=now+2m WHERE Id IN (SELECT ... WHERE (Status IN ('Pending','Failed') AND NextAttemptAt <= now) OR (Status='Processing' AND LockedUntil < now) ORDER BY NextAttemptAt LIMIT 50 FOR UPDATE SKIP LOCKED) RETURNING ...`; (2) fora da transação, chamar `INotificationSender.SendAsync` (com `Notification.Id`/`DedupeKey` para idempotência); (3) `UPDATE` condicionado (`WHERE Id=@id AND Status='Processing'`): sucesso → `Sent`, falha → `Failed` com backoff exponencial ou `Dead` ao atingir 5 tentativas (nunca grava stack trace/segredos; `Sent` nunca reverte). Desabilitar `HostedService` em `Testing` (como `Program.cs:129`).
- `NotificationPreference`: fechar lista de tipos opcionais (ex.: `StageChanged`) vs críticos não desligáveis (`InterviewProposed`, `InterviewRescheduled`, `InterviewCancelled`, `AssessmentAssigned`, `ApplicationClosed`); tentar desligar tipo crítico → `400`; desligar tipo opcional suprime o envio externo (ou a gravação — definir explicitamente).

**Teste de regressão:** rollback de `CreateInterview`/`Move`/`Reject` não deixa `Notification`; `Move` para etapa `VisibleToCandidate = false` gera 0 notificações; `PayloadJson` nunca contém `MeetingUrl`/`Location`/`ReasonCode`/`Note`/canários; `Sent` nunca volta a `Pending`/`Failed`; 5 falhas → `Dead`; dois lotes concorrentes não duplicam envio; tentar desligar tipo crítico → `400`.

---

### I4 — Privacidade ao candidato (`LeadDisplayName`), máquina de estados da entrevista e fuso horário/DST

**Trechos:** `M7_SPEC.md:8, 12, 20-22, 35`. Referência: `DOMAIN_RULES.md` M5 regra 10 (*"Nunca vê motivo, nota, avaliação, autor ou nome de recrutador"*).

**Lacunas e impacto:**
1. **Exceção explícita ao M5 regra 10:** expor `displayName` do `Lead` ao candidato altera o princípio do M5 de nunca mostrar nome de recrutador. Precisa ser registrado como exceção restrita a `Proposed|Confirmed` (e `null` em `DeclinedByCandidate`/`Cancelled`/`Completed`), **jamais** expondo `userId`, `email` ou os participantes `Panel`.
2. **Máquina de estados incompleta:** não define se `DeclinedByCandidate` pode ser reagendada (`→ Proposed`), se `Confirm` pode ocorrer após `StartsAt` (não deve!), se `Completed` pode ser marcada antes de `StartsAt` ou a partir de `Proposed` (deve exigir `Confirmed`), se `Decline` após `Confirmed` é permitido, e se `Confirm`/`Decline` repetidos são idempotentes (`200` sem gerar nova notificação).
3. **Fuso horário e DST na entrada:** `System.Text.Json` desserializa `2026-12-02T10:00:00` (sem offset/`Z`) assumindo o fuso local do servidor, criando bug dependente do SO e ambiguidade em transições de DST.

**Correção concreta:**
- `InterviewStateMachine` no `Domain`:
  - `Proposed → Confirmed | DeclinedByCandidate | Cancelled | Proposed (reschedule)`
  - `Confirmed → Cancelled | Completed | Proposed (reschedule)` (e decidir explicitamente se `Confirmed → DeclinedByCandidate` antes de `StartsAt` é permitido)
  - `DeclinedByCandidate → Cancelled | Proposed (reschedule)`
  - `Cancelled` e `Completed`: **terminais** (`409` em qualquer mutação).
  - `Confirm` exige `now < StartsAt` (senão `409 interview_past`); repetir `Confirm` em `Confirmed` ou `Decline` em `DeclinedByCandidate` retorna `200` idempotente sem gravar nova notificação; `Completed` exige `Confirmed` (e `Application` não `Withdrawn`).
  - `Reschedule` exige `Active`, etapa atual `Kind = Interview`, vaga `Published|Paused|Closed`, antecedência `[now + 1h, now + 90d]`, `If-Match`, incrementa contador/versão da entrevista (para `DedupeKey`) e retorna a `Proposed`.
- Validar string ISO-8601 de `startsAt` exigindo designador explícito de fuso (`Z` ou `±HH:MM`, rejeitando sem offset com `400`), convertendo imediatamente para UTC (`ToUniversalTime()`).
- Atualizar `DOMAIN_RULES.md` registrando `LeadDisplayName` (apenas em `Proposed|Confirmed`) como exceção restrita ao M5 regra 10.

**Teste de regressão:** `startsAt` sem offset → `400`; `startsAt` com `-03:00` e em fronteira DST salvo em UTC exato; `confirm` após `StartsAt` → `409`; `confirm` duplicado → `200` sem 2ª notificação; `Completed` a partir de `Proposed` → `409`; resposta do candidato em `Cancelled`/`Completed`/`DeclinedByCandidate` não contém `leadDisplayName`, `meetingUrl`, `location`, `email` nem `userId`.

---

### I5 — Segurança do convite: normalização de e-mail, expiração preguiçosa, uniformidade de erros e `PlatformAdmin`

**Trechos:** `M7_SPEC.md:17, 23, 30, 37`.

**Lacunas e impacto:**
1. **Normalização divergente do Identity:** `AspNetUsers.NormalizedEmail` usa `ToUpperInvariant()`. Usar `ToLowerInvariant()` sem o mesmo normalizador ou sem rejeitar controles/bidi cria falhas de correspondência ou duplicatas.
2. **Convite expirado travando o índice único e o teto de 100:** um convite `Pending` com `ExpiresAt < now` continuaria bloqueando novo convite para o mesmo e-mail e consumindo o teto de 100 pendentes se não houver expiração preguiçosa antes da checagem.
3. **Oráculo de token no aceite:** retornar `404` para token inexistente vs `410`/`409` para expirado/revogado/usado vs `403` para e-mail divergente permite sondar se um token existe ou a quem pertence.
4. **Escopo de `PlatformAdmin`:** `POST /api/invitations/accept` e `/api/notifications/**` são rotas autenticadas globais; definir explicitamente que `PlatformAdmin` não tem privilégio sobre notificações/convites de terceiros e se `PlatformAdmin` pode ou não aceitar convites organizacionais.
5. **Tamanho do token na entrada:** aceitar token arbitrariamente grande em `POST /api/invitations/accept` permite CPU DoS no SHA-256 antes da consulta.

**Correção concreta:**
- Armazenar `Email` (validado ≤ 256, `TextRules`, `EmailAddressAttribute`) e `NormalizedEmail` (`email.Trim().ToUpperInvariant()`), com índice único parcial `(OrganizationId, NormalizedEmail) WHERE Status = 'Pending'`.
- Em `CreateInvitationAsync` (sob `Organizations FOR UPDATE`), expirar previamente os convites vencidos da org (`UPDATE ... SET Status='Expired' WHERE OrganizationId=@orgId AND Status='Pending' AND ExpiresAt < @now`) antes de contar pendentes (`< 100`) e checar duplicidade.
- Em `POST /api/invitations/accept`: validar tamanho/formato do token (≤ 128 chars, sem controles); responder **o mesmo `404` uniforme** (`invitation_invalid`) para token inexistente, expirado, revogado, já aceito, organização inativa ou `user.NormalizedEmail != invitation.NormalizedEmail` (nunca expor estado do token a terceiros!).
- `GET /api/organizations/{orgId}/invitations` e `POST .../invitations/{id}/revoke`: `OrganizationRouteAdmin` (`Recruiter → 404`), sem `TokenHash` nos DTOs; revogar `Accepted` → `409`; revogar `Revoked` → `200`/`204` idempotente. Nunca criar rota `GET` que receba o token na URL/query.

**Teste de regressão:** convite expirado libera novo convite e sai do teto de 100; token inexistente, revogado, expirado, já usado e de outro e-mail devolvem resposta idêntica byte a byte; token > 128 chars → `400`; `GET /invitations` e `POST /revoke` para `Recruiter` → `404`; `TokenHash` nunca retornado.

---

### I6 — Rate limits incompletos, paginação e limites anti-amplificação

**Trechos:** `M7_SPEC.md:30`. Código: `Program.cs:158-196` (`AddUserOrIpPolicy` + `GlobalLimiter`).

**Lacunas e impacto:**
- Faltam políticas para escrita em notificações (`PATCH /notifications/{id}/read`, `PUT /notifications/preferences`) e listagem/revogação de convites; 4 das 6 políticas citadas omitem o teto por IP encadeado.
- Faltam tetos de paginação (`pageSize ≤ 50`, `page * pageSize ≤ 1000`), `SetCommandTimeout(5s)` e `RequestSizeLimit` (ex.: 32 KB) nas rotas de escrita.
- Falta teto de **reagendamentos por entrevista** (ou total de entrevistas criadas por candidatura, ex.: ≤ 50 além de ≤ 20 abertas) para impedir spam de notificações a um candidato por cancelamentos/reagendamentos em loop.

**Correção concreta:**
- Registrar todas as políticas via `AddUserOrIpPolicy` + `GlobalLimiter` em `Program.cs` (seleção por metadata `EnableRateLimiting`, nunca por path, `429` `ProblemDetails` + `Retry-After` + `no-store`):
  - `interviews-write`: 60/min user + 180/min IP
  - `interviews-read`: 120/min user + 360/min IP
  - `candidate-interview-respond`: 30/min user + 90/min IP
  - `invitations-manage` (create/revoke): 20/min user + 60/min IP
  - `invitations-read`: 60/min user + 180/min IP
  - `invitations-accept`: 10/min user + 30/min IP
  - `notifications-read`: 120/min user + 360/min IP
  - `notifications-write` (read-mark/preferences): 60/min user + 180/min IP
- Paginação padrão (`page >= 1`, `pageSize` 1..50, `page * pageSize ≤ 1000`, `SetCommandTimeout(5s)`) e teto de reagendamentos (ex.: ≤ 10 por entrevista) e total de entrevistas por candidatura (≤ 50).

**Teste de regressão:** 429 + `Retry-After` + `no-store` em todas as políticas inclusive sob variações de path (`/`, caixa, `;x=1`, `%2F`); paginação > limite → `400`; exceder tetos → `409 limit_reached`.

---

### I7 — Auditoria fechada, exportação LGPD (M2) e retenção (M4/M8)

**Trechos:** `M7_SPEC.md:9, 30`. Referência: `CandidateDataRightsController.cs:36-79`, `DOMAIN_RULES.md` M2 regra 8 / M4 regra 9 / M6 regra 10.

**Lacunas e impacto:**
- Falta lista fechada de ações de `AuditEvent` (`interview.created`, `interview.rescheduled`, `interview.cancelled`, `interview.completed`, `interview.confirmed`, `interview.declined`, `invitation.created`, `invitation.revoked`, `invitation.accepted`, `notification.preferences.updated`).
- `POST /api/candidates/me/data-export` (M2) já exporta perfil, currículos e respostas do M6, mas a spec do M7 não inclui o histórico de entrevistas do candidato no export LGPD.
- Retenção definida apenas para `Notification` (90 dias); `Interview`/`InterviewParticipant` precisam acompanhar `Application.RetainUntil` e `OrganizationInvitation` (que armazena `Email`, dado pessoal) precisa de política de retenção/expurgo no M8 (ex.: 90 dias após estado terminal). Todas as FKs para `AspNetUsers` devem ser `Restrict` e listadas no plano do M8.

**Correção concreta:**
- Fixar lista de ações de `AuditEvent` (somente IDs e códigos; nunca `MeetingUrl`, `Location`, `Email`, `rawToken` ou `PayloadJson`).
- Incluir `interviews` no `ExportResponse` de `CandidateDataRightsController` via `CandidateInterviewQueries.ExportOwnAsync` (apenas `Id, JobTitle, OrganizationName, StartsAt, DurationMinutes, Mode, Status` — nunca lista de participantes nem `MeetingUrl` de entrevistas encerradas).
- Documentar retenção em `DOMAIN_RULES.md`: `Interview` segue `Application.RetainUntil`; `Notification` e `OrganizationInvitation` têm retenção de 90 dias após término (expurgo M8).

**Teste de regressão:** canários em `MeetingUrl`, `Location`, `Email` convidado e `rawToken` ausentes em `AuditEvents`, logs e `ProblemDetails`; export M2 contém entrevistas do titular sem dados proibidos.

---

## OPTIONAL

- **O1 — `ApplicationEvent` na linha do tempo do candidato:** decidir se eventos de entrevista entram em `ApplicationEvent` (só tipo + data, sem link/local/entrevistadores) ou se ficam apenas em `AuditEvent` + `/api/candidates/me/interviews` (padrão do M6 O2 — recomendado por menor acoplamento e menor superfície de vazamento).
- **O2 — Granularidade de `DurationMinutes` e fuso de exibição:** deixar explícito se `DurationMinutes` (15–240) aceita qualquer inteiro ou apenas múltiplos de 5/15, e que formatação no fuso do usuário é responsabilidade exclusiva do frontend.
- **O3 — `Idempotency-Key` opcional em `POST /interviews`:** além da constraint `EXCLUDE` (que impediria duplicata retornando `409`), aceitar `Idempotency-Key` opcional (24 h, hash do corpo, `422` se corpo divergir, padrão M4/M6) evita que um retry de rede após timeout receba `409 interview_conflict`.
- **O4 — `SensitiveAttributeRules` em `Location`:** não aplicar a heurística de atributos sensíveis em `Location` (evita falsos positivos em nomes de logradouros/bairros), mantendo `TextRules` (texto puro, sem controles/bidi, frontend escapa) e documentando a decisão como no M5.

---

## Lacunas de modelo (FKs, índices, estados)

| Entidade | Lacuna | Recomendação |
|---|---|---|
| `Interview` | Faltam `CandidateUserId`, `EndsAt`, `RescheduleCount`/`Version` (para `DedupeKey` e teto), `UpdatedAt`, `CancelledAt`, `CompletedAt`, `RespondedAt` | Copiar `CandidateUserId`, `JobId`, `OrganizationId` da `Application` travada; calcular `EndsAt = StartsAt + DurationMinutes` em UTC (`CHECK ("EndsAt" > "StartsAt")`, `DurationMinutes` 15–240); `Status` como string; FKs `Restrict` para `Organization`, `Job`, `Application`, `JobStage`, `AspNetUsers` (`CreatedBy`, `CandidateUserId`); índices `(ApplicationId, Status)` e `(OrganizationId, Status, StartsAt)` |
| `InterviewParticipant` | Não suporta `EXCLUDE USING gist` sem intervalo/estado (B3); falta garantia de exatamente 1 `Lead` no banco | Índice único `(InterviewId, UserId)` e único parcial `(InterviewId) WHERE "Role" = 'Lead'`; FKs `Restrict` para `Interview`, `Organization`, `AspNetUsers`; parear com tabela `InterviewScheduleSlot` (abaixo) |
| `InterviewScheduleSlot` *(nova)* | Ausente na spec; necessária para viabilizar `EXCLUDE USING gist` único para candidato + participantes sem oráculo cross-org (B3) | Colunas `InterviewId`, `OrganizationId`, `UserId`, `Kind` (`Candidate`/`Participant`), `Slot` (`tstzrange` `'[)'`), `IsActive` (`bool`); `EXCLUDE USING gist ("OrganizationId" WITH =, "UserId" WITH =, "Slot" WITH &&) WHERE ("IsActive" = TRUE)` + `CREATE EXTENSION IF NOT EXISTS btree_gist`; atualizada na mesma transação em reagendar/cancelar/recusar/completar/`CancelOpenInterviewsAsync` |
| `Notification` | Falta `ReadAt?`, estado `Processing` + `LockedUntil?` para lease do worker, definição se é `ITenantEntity` e nulabilidade de `OrganizationId` (B1, I3) | `DeliveryStatus` (`Pending`, `Processing`, `Sent`, `Failed`, `Dead`), `Attempts` (0..5), `NextAttemptAt`, `LockedUntil?`, `SentAt?`, `ReadAt?`, `PayloadJson` (`jsonb`, apenas IDs/códigos); único `(RecipientUserId, DedupeKey)`; índice parcial para o worker `("NextAttemptAt") WHERE "DeliveryStatus" IN ('Pending', 'Failed')` e índice de inbox `("RecipientUserId", "CreatedAt" DESC)`; FK `Restrict` para `AspNetUsers` |
| `NotificationPreference` | Chave, colunas e tipos configuráveis não definidos (I3) | Tabela global por usuário (não `ITenantEntity`): PK composta `(UserId, Type)` + `Enabled` (`bool`) + `UpdatedAt`; FK `Restrict` para `AspNetUsers`; tipos críticos rejeitados em validação de domínio |
| `OrganizationInvitation` | Falta `NormalizedEmail` compatível com Identity, `AcceptedAt?`, `AcceptedByUserId?`, `RevokedAt?`, `RevokedByUserId?`, `RowVersion` (`xmin`) e índices únicos (B2, I5) | `TokenHash` (`char(64)` SHA-256 hex, índice **único**); `NormalizedEmail` (`ToUpperInvariant()`, ≤ 256); único parcial `(OrganizationId, NormalizedEmail) WHERE "Status" = 'Pending'`; índice `(OrganizationId, Status, ExpiresAt)`; FKs `Restrict` para `Organization` e `AspNetUsers`; `Status` em string (`Pending`, `Accepted`, `Revoked`, `Expired`) |
| Todas | `OnDelete` e imutabilidade no `DbContext` | `Restrict` em todas as FKs (padrão M5/M6); guarda no `DbContext` impedindo alteração de `TokenHash` após criação e impedindo reverter `Notification` de `Sent` para outro estado |

---

## Conflitos com M1–M6

1. **M1 `AuthService` (`EmailConfirmed = false`) × M7 aceite "e-mail verificado" (B2):** nenhum usuário possui `EmailConfirmed = true` em M1–M6 e M7 não envia e-mail real.
2. **M1 `POST /api/organizations/{id}/members` × remoção no M7 (B2):** 17 referências diretas a `/members` + 39 chamadas a `AddMemberAsync` em 15+ arquivos de teste (M1, M3, M4, M5, M6) e contrato em `docs/API_CONTRACTS.md:24` exigem migração coordenada.
3. **M1 `GET /api/organizations/{id}/members` (Admin-only) × `Recruiter` criando entrevistas (I2):** `Recruiter` recebe `404` em `GET /members` (`OrganizationsController.cs:74`), mas precisa informar `userId`s de participantes em `POST /interviews`.
4. **M1–M6 allowlist de `IgnoreQueryFilters` (`LayerDependencyTests.cs:69-77`) e `ValidateTenantWrites` × 4 fluxos globais/cross-tenant do M7 (B1):** entrevistas do candidato, notificações do usuário, aceite de convite e worker do outbox exigem entradas explícitas na allowlist e decisão sobre `Notification` como `ITenantEntity`.
5. **M1–M6 `Program.cs:214-216` (`Cache-Control: no-store`) × novas rotas `/api/invitations` e `/api/notifications` (B1):** o middleware central atual não cobre esses prefixos.
6. **M5/M6 ordem global de locks (`docs/SECURITY.md:153`) × `M7_SPEC.md:27` (B4):** `advisory(user) → Organizations` inverte `Organizations` primeiro; `OrganizationsController.Create:36` também trava `AspNetUsers FOR UPDATE`; criar entrevista precisa de `Organizations FOR SHARE` para fechar o TOCTOU com `OrganizationsController.Remove`.
7. **M5 regra 10 (candidato nunca vê nome de recrutador) × `LeadDisplayName` (I4):** exceção deliberada que precisa ser limitada a `Proposed|Confirmed` e registrada em `docs/DOMAIN_RULES.md`.
8. **M5 regra 12 (conflito de interesse na mesma vaga) × M7 participantes (I2):** proibir apenas o candidato da própria candidatura permite que um membro-candidato da mesma vaga entreviste concorrentes.
9. **M5 `JobStageService.IsReferencedAsync` × `Interview.StageId` (I2):** sem checar `Interviews`, remover etapa `Interview` referenciada causaria `500` na FK `Restrict` em vez de `409 stage_in_use`.
10. **M2 exportação LGPD e M4/M6 retenção (`RetainUntil`) × M7 (I7):** entrevistas e convites precisam constar da política de exportação e retenção do M8, não apenas as notificações de 90 dias.

---

## Tabela resumo de testes adversariais mínimos (`Adversarial/M7`)

`Adversarial/M7` deve cobrir, no mínimo: matriz IDOR cross-tenant/cross-job/cross-candidate/cross-user em entrevistas, convites e notificações (B1); `LayerDependencyTests` com allowlist exata de `IgnoreQueryFilters` e `AllowAnonymous` (B1); remoção de `POST /members`, não-enumeração de contas em `POST /invitations`, token de uso único/expirado/revogado/e-mail divergente com erro uniforme, ausência de `rawToken` em banco/logs e escalada de `OrganizationAdmin` (B2, I5); conflito de horário sobreposto, adjacente, corrida simultânea (`23P01 → 409`, 0×`500`), liberação de slot em `Cancel`/`Decline`/`Complete`/`Reject`/`Withdraw`/`Hire` e ausência de oráculo cross-org (B3); TOCTOU de remoção de participante sob lock de `Organizations` e corridas `confirm×cancel|reschedule|reject|withdraw|move`, `accept×revoke|accept`, `100_invitations_cap` (B4); matriz adversarial de `MeetingUrl`/`Location` e ocultação após término (I1); membro-candidato da mesma vaga, `GET /members` preservado para Admin e `DELETE /stages/{interview}` em uso → `409 stage_in_use` (I2); atomicidade/rollback do outbox, 0 notificações para etapa oculta, `PayloadJson` sem texto livre/URL/motivo, `Sent` imutável, 5 falhas → `Dead`, worker concorrente e recusa ao desligar tipo crítico (I3); `startsAt` sem offset → `400`, conversão UTC/DST, `confirm` após `StartsAt` → `409`, privacidade do candidato (I4); rate limits com sondagens de path e `no-store` central (I6); canários em `AuditEvents`/logs/erros e export M2 (I7).
