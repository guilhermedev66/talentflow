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
