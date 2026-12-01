# M7 — Interviews & Notifications: spec de design (rascunho para revisão de segurança)

Escopo: (1) entrevistas agendadas para uma candidatura, com participantes (entrevistadores da org) e detecção de conflito de horário; confirmação/recusa pelo candidato; (2) notificações por **outbox transacional** (mudança de etapa, entrevista, avaliação atribuída, rejeição neutra); (3) **convite de membro com aceite explícito** (fecha o risco aceito I4 do M1). Analytics = M8; expurgo = M8. Sem envio real de e-mail neste milestone: a entrega passa por `INotificationSender` (implementação de desenvolvimento só registra id/tipo; provedor real = M9/deploy).

## Princípios (herdados de M1–M6)
- Tenant/IDOR: rotas de recrutador em `/api/organizations/{orgId}/...` com policies declarativas e 404 uniforme; rotas do candidato por `CandidateAssessmentQueries`-style (consulta por `Application.CandidateUserId == sub`, projeção em records, sem `X-Organization-Id`); candidatura própria de quem virou membro → 404 em toda rota de recrutador (`IsOwnedBy`), inclusive como entrevistador.
- Nenhum efeito automático por dado de entrevista/avaliação (sem mover, rejeitar ou ordenar).
- Candidato nunca vê: nomes/e-mails de entrevistadores além do `displayName` autorizado, notas internas, avaliações, motivo de rejeição, etapas ocultas (`VisibleToCandidate=false`), outros candidatos.
- Corpo de notificação e logs: ids e códigos; nenhum conteúdo livre (notas, links de reunião) em log/AuditEvent.

## Modelo
- `Interview` (ITenantEntity): Id, OrganizationId, JobId, ApplicationId, StageId (etapa `Interview`), StartsAt (UTC), DurationMinutes (15–240), Mode {Online, OnSite}, Location? (≤ 200, texto puro), MeetingUrl? (https apenas, ≤ 500, sem credenciais embutidas, host sem IP literal/localhost), Status {Proposed, Confirmed, DeclinedByCandidate, Cancelled, Completed}, CreatedBy, CreatedAt, xmin. Antecedência mínima 1 h e máxima 90 dias no servidor; só com candidatura `Active` e etapa atual `Kind = Interview`, vaga Published/Paused/Closed.
- `InterviewParticipant` (ITenantEntity): InterviewId, UserId (membro ativo da org; nunca o candidato da candidatura), Role {Lead, Panel}. Único por (InterviewId, UserId); 1 `Lead`; ≤ 6 participantes.
- Conflito: dois intervalos `[StartsAt, StartsAt+Duration)` de um mesmo participante em entrevistas `Proposed|Confirmed` não podem se sobrepor; conflito do **mesmo candidato** idem. Garantido por constraint `EXCLUDE USING gist` (btree_gist) sobre `tstzrange` por participante/candidato **e** checagem de domínio; a corrida de duas criações simultâneas resolve em 409 `interview_conflict`, nunca 500.
- `Notification` (ITenantEntity) = linha do **outbox**: Id, OrganizationId, RecipientUserId, Type (enum fechado), PayloadJson (somente ids e códigos), Status {Pending, Sent, Failed, Dead}, Attempts, NextAttemptAt, CreatedAt, SentAt?, DedupeKey (único por destinatário+evento). Gravada **na mesma transação** do evento de domínio. Worker de background idempotente (lote com `FOR UPDATE SKIP LOCKED`, backoff, máx. 5 tentativas → `Dead`).
- `NotificationPreference` do usuário: tipos opcionais ligáveis/desligáveis; tipos transacionais críticos (entrevista marcada/cancelada, convite) não desligáveis.
- `OrganizationInvitation` (ITenantEntity): Id, OrganizationId, Email normalizado, Role (nunca `OrganizationAdmin` sem confirmação de Admin existente), TokenHash (token ≥ 256 bits, só o hash em banco, uso único), ExpiresAt (7 dias), Status {Pending, Accepted, Revoked, Expired}, InvitedBy. O aceite exige usuário autenticado **com o mesmo e-mail verificado**; sem enumeração de contas (resposta idêntica exista ou não a conta); `POST /members` direto por e-mail é removido/substituído pelo convite.

## Fluxos e autorização
- Recruiter e OrganizationAdmin criam/reagendam/cancelam entrevistas e marcam `Completed`; reagendar = novo `Proposed` (If-Match) e nova confirmação. Participantes devem ser membros ativos; revalidação da membership e da org dentro da transação.
- Candidato: lista as próprias entrevistas (data, duração, modo, local/URL somente enquanto `Proposed|Confirmed`, nome da vaga/organização) e **confirma ou recusa** (`If-Match`, idempotente); recusa não rejeita a candidatura; sem lista de entrevistadores além de `displayName` do Lead.
- Cancelamento, Reject, Withdraw e Hire cancelam entrevistas abertas dentro da transação do movimento (como `CancelOpenAssignmentsAsync` no M6). Mover para fora da etapa `Interview` não cancela, mas bloqueia confirmar/ criar novas.
- Convites: criar/revogar = OrganizationAdmin; aceitar = usuário convidado; token só por POST no corpo, nunca em URL/log; rate limit agressivo e resposta uniforme.
- Notificações: usuário lê/marca como lida apenas as próprias (`RecipientUserId == sub`); lista paginada; nenhum PlatformAdmin especial.

## Locks e concorrência
Ordem global estendida: `advisory(user) → Organizations → Job → Application → Questionnaire → Version → Assignment → Interview → Notification`; nunca `AspNetUsers` fora do AuthService. Criar entrevista: Job SHARE → Application UPDATE → insert (constraint de exclusão resolve a corrida entre participantes). Confirmar × cancelar × reagendar serializados por `Interview FOR UPDATE`; um vence, o outro 409/412; zero 500/40P01. Outbox: `SKIP LOCKED`, condição de estado no UPDATE (`Sent` nunca volta a `Pending`).

## Limites e rate limits
≤ 20 entrevistas abertas por candidatura; ≤ 500 por org; convites pendentes ≤ 100 por org; notificações: retenção 90 dias (expurgo M8). Políticas por metadata (nunca path literal) com teto por IP encadeado: interviews-write 60/min, interviews-read 120/min, candidate-interview-respond 30/min, invitations-create 20/min + 60/min IP, invitations-accept 10/min + 30/min IP, notifications-read 120/min. `no-store` em tudo.

## Critérios de aceitação (PostgreSQL real)
- IDOR cross-tenant/cross-job/cross-candidate em todas as rotas; membro-candidato → 404; participante não-membro/removido rejeitado (inclusive TOCTOU de remoção sob lock).
- Conflito de horário: sobreposição parcial, adjacente (permitida), mesmo candidato, corrida de criação (1×201, 1×409).
- `MeetingUrl`/`Location` adversariais (javascript:, http, credenciais, IP/localhost, bidi/controle); fuso/DST sempre UTC.
- Outbox: atomicidade (rollback do evento não deixa notificação), dedupe, `Sent` imutável, reentrega sem duplicar, conteúdo sem texto livre.
- Convite: token de uso único/expirado/revogado, e-mail divergente, sem enumeração, escalada de role (Admin só por Admin), hash apenas em banco.
- Nenhum efeito automático por entrevista/avaliação; candidato nunca vê nota/avaliação/entrevistadores além do permitido.

---

## Decisões vinculantes pós-revisão (docs/security/M7_DESIGN_REVIEW.md; em conflito com o texto acima, ESTA seção vence)

**Aceitos integralmente: B1–B4, I1–I7, O1–O4 e as seções "Lacunas de modelo" e "Conflitos com M1–M6" da revisão** (cada "Correção concreta" e "Teste de regressão" da revisão é requisito). Decisões que a revisão deixou ao dono:

1. **Convite — role:** Opção A. O convite cria apenas `Recruiter` (`role = OrganizationAdmin` → 400); promoção a Admin só depois do aceite, via `PATCH .../members/{id}` existente.
2. **Convite — entrega do token:** `OrganizationInvitation` guarda só `TokenHash = SHA-256(token 32 bytes, Base64Url)`. Entrega por `IInvitationDelivery` chamada APÓS o commit, fora do outbox persistido; o token bruto NUNCA vai em `Notification`, `AuditEvent`, log nem resposta HTTP. `Testing`: fake em memória captura `(email, rawToken)`. `Development`: grava o link de aceite no console APENAS quando o ambiente é `Development` (allowlist, como o scanner do M4), para permitir teste manual; `Staging/Production` sem provedor real configurado => o app não inicia com convites habilitados (fail-closed) até o M9.
3. **Aceite:** usuário autenticado e ativo cujo `NormalizedEmail` == `invitation.NormalizedEmail` (não existe `EmailConfirmed` em M1–M6; risco residual registrado em SECURITY.md até o M9). Resposta de criação idêntica exista ou não conta; erros do aceite uniformes.
4. **`POST /members` removido** (fecha o risco I4 do M1). Migrar `AdversarialHarness.AddMemberAsync` e os testes que o chamam para convite + aceite via fake, mais teste explícito de que a rota antiga não é mais aceita; atualizar API_CONTRACTS.md e SECURITY.md.
5. **Conflito de horário (B3):** tabela `InterviewSlot` (InterviewId, OrganizationId, UserId, Kind {Candidate, Participant}, Slot tstzrange `[)`, IsActive) com `EXCLUDE USING gist ("OrganizationId" WITH =, "UserId" WITH =, "Slot" WITH &&) WHERE ("IsActive")`; escopo POR ORGANIZAÇÃO (sem oráculo cross-tenant); `btree_gist` na migration; SQLSTATE `23P01` => 409 `interview_conflict` genérico; todo cancelamento/recusa/conclusão/reagendamento libera os slots na mesma transação.
6. **Ordem global de locks (B4):** `Organizations → advisory(user) → Job → Application → Questionnaire → Version → Assignment → Interview → InterviewSlot → Notification`; criar/reagendar entrevista: `Organizations FOR SHARE` primeiro; confirmar/recusar: Job SHARE → Application UPDATE → Interview UPDATE; Reject/Hire/Withdraw chamam `CancelOpenInterviewsAsync` na mesma transação. Atualizar SECURITY.md (inclusive a exceção exata de `AspNetUsers`).
7. **Tenant (B1):** 5ª entrada da allowlist de `IgnoreQueryFilters`: uma única classe `CandidateInterviewQueries` (entrevistas do candidato + notificações do próprio usuário + job de expiração/outbox set-based) com teste em `LayerDependencyTests`; aceite de convite por método próprio sem tenant, em classe dedicada também na allowlist; `Cache-Control: no-store` estendido às novas rotas globais (`/api/invitations`, `/api/notifications`, `/api/candidates/me/interviews`).
