# M1 API contracts

All error responses use `application/problem+json`. Endpoints require a valid bearer access token unless marked public. Organization routes also require `X-Organization-Id: <organization-guid>` matching the route ID and an active membership.

## Authentication

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/auth/register` (public) | `{ email, password, displayName }` | `201` user profile | Creates only a global Candidate. Duplicate email returns `409` (kept on purpose, see "Registration and enumeration" below); password minimum is 10 characters. Unknown fields such as role/org are ignored. With e-mail confirmation required (always in Staging/Production) the account is created **unconfirmed** and cannot sign in until the address is confirmed; the confirmation message is queued in a durable outbox in the same transaction and sent afterwards. |
| `POST /api/auth/login` (public) | `{ email, password }` | `200 { tokens: { accessToken, refreshToken, accessTokenExpiresAt }, user }` | Invalid email/password, inactive account or (when confirmation is required) an **unconfirmed address** returns the same generic `401`; the confirmation state is checked only AFTER the password, so it is not an oracle. |
| `POST /api/auth/confirm-email` (public) | `{ token }` (body only) | `200 { confirmed: true }` | One-time token (32 random bytes, 43 Base64Url characters, 24 h, only its SHA-256 stored). Malformed, unknown, expired, used, revoked, address-changed or inactive-account tokens all return the **same** `400` validation problem. A query-string token is ignored. `Cache-Control: no-store`; 10/minute per IP (`auth-email-confirm`). |
| `POST /api/auth/resend-confirmation` (public) | `{ email }` | `202 { accepted: true }` | **Always** the same `202`, whether or not the address has an account, is already confirmed, or was throttled by the 60 s per-account cooldown. Queues a durable outbox row; the worker revokes older pending tokens and sends a new one. 3/hour per IP (`auth-email-resend`). |
| `POST /api/auth/refresh` (public) | `{ refreshToken }` | `200` same token envelope | Rotation returns a new refresh token. Invalid, expired, used, or revoked token returns `401`; replay revokes the family. |
| `POST /api/auth/logout` | `{ refreshToken }` | `204` | Revokes the caller's `sid` family. |
| `POST /api/auth/logout-all` | empty body | `204` | Revokes all sessions for the caller. |
| `GET /api/auth/me` | — | `200` user profile | Returns id, email, display name, and global role. |

### E-mail confirmation (M9 Onda 2)

- Confirmation links are `{Email:PublicBaseUrl}/confirm-email#token=...` (account) and `{Email:PublicBaseUrl}/accept-invitation#token=...` (invitation). The origin is configuration, never the request `Host`; the token is in the **fragment** so it reaches no server log or `Referer`, and the page POSTs it in a JSON body.
- `Email:RequireConfirmation` is forced to `true` in Staging/Production. In Development/Testing it defaults to `false` and accounts are created already confirmed (so M1-M8 flows are unchanged); set it to `true` to exercise the real flow.
- `POST /api/invitations/accept` additionally requires the caller's address to be confirmed (when confirmation is required); failure is the same `404 invitation_invalid` as every other failure.
- **Registration and enumeration.** `POST /api/auth/register` keeps the `409` of the M1 contract. A uniform `202` would hide duplicates but break the contract, the M1 tests and the sign-up UX (the person must know the address is taken), and it would not remove the oracle (the confirmation e-mail and the login flow still differ for the address owner). It is rate-limited (10/minute per IP) and recorded as an accepted risk in `docs/SECURITY.md`. Every other new flow (login, confirm, resend, accept) is strictly uniform.
- `AuditAllowlist` (M9 O3, documentation only, no behavior change): the admin audit view returns only the closed list of organizational actions in `AuditAllowlist.cs`; `auth.*` (including the new `auth.email.confirmed`) is never returned. The list currently does NOT contain `job.*`, `interview.cancelled|completed` or `assessment.version.published|retired`. Whether that omission is intentional is an open product decision (recorded in `docs/SECURITY.md`); nothing was changed here.

## Organizations and memberships

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/organizations` | `{ name, slug }` | `201` organization | Any authenticated user can onboard an organization and becomes its OrganizationAdmin. Maximum three created by that user. |
| `GET /api/organizations` | — | `200` array | Lists only the caller's active memberships. |
| `GET /api/organizations/{id}` | — | `200` organization | Requires matching tenant header and active membership; otherwise `404`. |
| `GET /api/organizations/{id}/members` | — | `200` member array `[{ id, userId, email, displayName, role, createdAt }]` | OrganizationAdmin only (declarative `OrganizationRouteAdmin`; any denial is the uniform `404`). Only ACTIVE memberships of ACTIVE users, ordered by display name, at most 500 rows, 5 s timeout, `no-store`. Rate limit `members-read` 60/min user + 120/min IP. |
| `POST /api/organizations/{id}/members` | — | **removed (M7)** | Members are added only through an invitation the invitee accepts (see "M7 API contracts"). The route no longer exists (`405`/`404`). |
| `PATCH /api/organizations/{id}/members/{membershipId}` | `{ role }` | `200 { id, role }` | Admin only; cannot demote the last active admin (`409`). Lock order: `Organizations FOR UPDATE` first, then the actor's admin role is re-checked under the lock. Audited as `admin.member.role_changed`. Rate limit `membership-write` 20/min user + 60/min IP. |
| `DELETE /api/organizations/{id}/members/{membershipId}` | — | `204` | Admin only. Soft deactivation (`RemovedAt`), never deletes the account; already removed or foreign id → `404`. Cannot remove the last active admin (`409`); two concurrent removals serialize on `Organizations FOR UPDATE` (one wins, the loser gets `404`/`409`). Audited as `admin.member.deactivated` (renamed from `membership.removed`). Same `membership-write` limit. |
| `GET /api/organizations/{id}/audit-events?from&to&cursor&pageSize` | — | `200 { from, to, items: [{ at, action, targetType, targetId, actorUserId }], nextCursor }` | OrganizationAdmin only (Recruiter, other org, inactive org → `404`). `from`/`to` are ISO-8601 with an EXPLICIT offset (`Z`/`±HH:MM`, else `400`); default window = the last 90 days ending now; `from <= to`; window ≤ 90 days. `pageSize` 1-50 (default 25). Newest first, keyset `(at, id)`; `cursor` is opaque, signed (HMAC bound to organization and window) and ≤ 128 chars: malformed, tampered or reused with another organization/window → `400`. Any other query parameter → `400`. Only allowlisted ORGANIZATIONAL actions of this organization are returned (never `auth.*`, `candidate.*`, `retention.*`, `storage.*` or candidate-side events), never an IP or free text, and never events about the caller's own application. Each successful request writes ONE `admin.audit.read` (target = the organization, never the cursor). `no-store`; rate limit `audit-read` 60/min user + 120/min IP; 5 s timeout. |

## Health and throttling

- `GET /health/live` is an anonymous process liveness check.
- `GET /health/ready` is an anonymous PostgreSQL readiness check and returns no component details.
- Rate-limit rejection is `429` Problem Details with a generic message.

# M2 API contracts — candidate profiles

Status: implemented, awaiting security review and QA (not PASS). Field names are camelCase JSON.

## Cross-cutting rules for `/api/candidates/**`

- **Who:** authenticated users with the global `Candidate` role only. `PlatformAdmin` has no `Candidate` role and receives `403`; there is no staff or admin access to candidate data. No token → `401`.
- **Ownership:** every route is under `/api/candidates/me/...` and resolves the profile only from the token subject. No route accepts a `candidateId`, `userId` or `profileId`; such fields in a body are ignored (explicit DTOs). A child resource id or resume id that belongs to another candidate, is unknown, or (for resumes) is soft-deleted returns the same uniform `404` `application/problem+json`.
- **No profile yet:** `GET /profile` and every child/resume route return `404` until the caller creates the profile with `PUT /profile`.
- **Caching:** every response under `/api/candidates/**` carries `Cache-Control: no-store`, plus the global `X-Content-Type-Options: nosniff`.
- **Errors:** `application/problem+json`. Validation failures are `400` `ValidationProblemDetails` listing field names and generic messages; submitted values (including `password`) are never echoed. Storage, ZIP, XML and database exception text never appears in responses.
- **Plain text only:** free-text fields are stored as plain text (no HTML sanitising or stripping server-side). Control characters (except `\n \r \t` in multiline fields) and bidirectional override characters are rejected. **Clients must escape on output and must never render these values as raw HTML** (for example no `[innerHTML]`).
- **Links:** only absolute `http`/`https` URLs, at most 2048 characters, no user info, no whitespace or control characters. The server never requests these URLs.
- **Dates:** `YYYY-MM-DD`. Start dates and end dates cannot be in the future and an end date cannot precede its start date; a null end date means "in progress/current".

## Profile

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `GET /api/candidates/me/profile` | — | `200` profile + `ETag: "<version>"` | `404` if not created yet. |
| `PUT /api/candidates/me/profile` | `{ fullName, headline?, summary?, phone?, city?, state?, country?, visibility }` | `201` (created) or `200` (updated), both with the new `ETag` | No profile yet: creates it, `If-Match` not required (a creation race returns `409`). Profile exists: `If-Match` is **required** — missing → `428`; stale or malformed → `412`. Of two simultaneous edits with the same `If-Match`, one gets `200` and the other `412`. |

Profile fields and limits: `fullName` required, ≤200; `headline` ≤200; `summary` ≤3000 (multiline); `phone` ≤30 (digits, `+ - ( ) .` and spaces); `city`, `state`, `country` ≤100; `visibility` is `Private` (default) or `VisibleToApplied`. In M2 visibility is only stored and shown to the owner; recruiter-facing enforcement is an M4 rule (see `DOMAIN_RULES.md`). Date of birth, gender, race, photo, marital status, disability and religion are deliberately not collected.

## Child collections

Each collection offers `GET .../{collection}` (`200` array), `POST` (`201` item), `PUT .../{id}` (`200` item) and `DELETE .../{id}` (`204`). Without a profile or for a foreign/unknown id → `404`. Limits are enforced inside a transaction that locks the profile row; exceeding one returns `409` (Problem Details) and concurrent requests cannot exceed it.

| Route | Fields (required marked `*`) | Max items |
|---|---|---|
| `/api/candidates/me/education` | `institution*` ≤200, `degree*` ≤200, `fieldOfStudy` ≤200, `startDate*`, `endDate?`, `description` ≤2000 | 20 |
| `/api/candidates/me/experiences` | `company*` ≤200, `title*` ≤200, `location` ≤100, `startDate*`, `endDate?` (null = current), `description` ≤2000 | 30 |
| `/api/candidates/me/certifications` | `name*` ≤200, `issuer*` ≤200, `issuedOn*`, `expiresOn?` (not before `issuedOn`), `credentialUrl?` (http/https) | 30 |
| `/api/candidates/me/skills` | `name*` ≤80; unique per profile ignoring case and repeated whitespace (duplicate → `409`) | 50 |
| `/api/candidates/me/languages` | `language*` ≤80 (unique per profile, case-insensitive), `level*` = `Basic｜Intermediate｜Advanced｜Fluent｜Native` | 15 |
| `/api/candidates/me/links` | `type*` = `LinkedIn｜GitHub｜Portfolio｜Website｜Other`, `url*` | 10 |

Responses include the item `id`. Clients cannot set `id`, `candidateProfileId` or any server field.

## Resumes

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/candidates/me/resumes` | `multipart/form-data` with one file part | `201 { id, originalFileName, contentType, sizeBytes, sha256, uploadedAt, isCurrent }` | Max 5 MB file (request limit 5 MB + 64 KB; larger → `413`; invalid content → `400`; empty → `400`). Allowed: PDF and DOCX only, detected by content (magic bytes and structure); the uploaded `Content-Type` and extension are ignored. Max 5 active resumes → `409`. The first resume becomes current. No profile → `404`. |
| `GET /api/candidates/me/resumes` | — | `200` array of the same metadata | Active resumes only; never includes the storage key. |
| `GET /api/candidates/me/resumes/{id}/download` | — | `200` file bytes | Owner only. Headers: `Content-Type: application/pdf` or `application/vnd.openxmlformats-officedocument.wordprocessingml.document` (from detected content), `Content-Disposition: attachment; filename="resume-{id}.pdf｜docx"` (fixed name, never the original), `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`, `Cache-Control: no-store`. |
| `DELETE /api/candidates/me/resumes/{id}` | — | `204` | Soft-deletes (`DeletedAt`) and removes the binary after commit. A second delete, download or set-current → `404`. |
| `POST /api/candidates/me/resumes/{id}/set-current` | empty | `200` metadata | Exactly one current resume per profile (database-enforced); serialised with the profile lock. |

`originalFileName` is display-only: separators, control and bidi characters removed, ≤100 characters. Uploaded files are not malware scanned (see `SECURITY.md`).

## Privacy: export and deletion

Both routes require the account `password` in the body and validate it with lockout enabled; a wrong password counts toward account lockout.

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/candidates/me/data-export` | `{ password }` | `200` JSON (`no-store`) | Allow-list DTO with the caller's profile, active children and metadata of active resumes only (no bytes, storage keys, removed resumes, hashes of credentials or other users' data). Wrong/missing password → generic `401`, nothing recorded as exported. Audited. |
| `POST /api/candidates/me/deletion-request` | `{ password }` | `201 { id, status: "Pending", requestedAt, scheduledFor }` first time; `200` same body when a pending request already exists | Idempotent: at most one pending deletion request per user (database-enforced). `scheduledFor` = now + 14 days. Wrong password → generic `401`, no request is created. M2 **does not delete or anonymise anything and does not revoke sessions**; the profile stays editable. Execution is planned for M8. |
| `DELETE /api/candidates/me/deletion-request` | — | `204` | Cancels the pending request; `404` if there is none. |

## M2 rate limits

Per-user limits plus a chained per-IP ceiling, selected by endpoint policy metadata (so trailing slashes or path casing cannot bypass them). Exceeding any limit returns `429` `application/problem+json` with `Retry-After`. In-process and single-instance, like M1.

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `candidate-upload` | `POST /resumes` | 10/hour | 30/hour |
| `candidate-export` | `POST /data-export` | 3/hour | 10/hour |
| `candidate-deletion` | `POST` deletion-request | 3/day | 10/day |
| `candidate-deletion-cancel` | `DELETE` deletion-request (cancel). Separate counter with the same limits, so cancelling a request never consumes the quota of creating one | 3/day | 10/day |
| `candidate-download` | `GET /resumes/{id}/download` | 60/hour | 180/hour |
| `candidate-write` | profile `PUT`, child `POST/PUT/DELETE`, resume `DELETE`, `set-current` | 120/minute | 360/minute |

M1 authentication limits are unchanged.

# M3 API contracts: jobs

## Job management: `/api/organizations/{orgId}/jobs`

Requires a bearer token, `X-Organization-Id` equal to `{orgId}`, an **active organization** and an **active membership**. Authorization is declarative (`OrganizationRouteMember`; `OrganizationRouteAdmin` for archive). Any denial returns the same `404` Problem Details: not a member, other organization, header missing or different from the route, inactive organization, and a Recruiter calling `/archive`. All management responses carry `Cache-Control: no-store`. Request bodies are explicit DTOs: `organizationId`, `createdByUserId`, `status` and system dates are never read from the body.

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `GET /jobs` | query `page`, `pageSize` (≤50), `status` | `200 { items, page, pageSize, total }` | Organization's jobs only. |
| `POST /jobs` | `{ title, description, location, workMode, employmentType, seniority, salaryMin?, salaryMax?, currency?, showSalary, closesAt? }` | `201` job + `ETag` | Creates a `Draft`. At most **200 non-archived jobs per organization** (`409`, serialised under the organization lock). |
| `GET /jobs/{id}` | — | `200` job + requirements + `ETag` | Other organization's id → `404`. |
| `PUT /jobs/{id}` | job body | `200` job + new `ETag` | Requires `If-Match`. `Draft`/`Paused`: all fields. `Published`: only `description` and `closesAt` (a different structural value → `409`). `Closed`/`Archived` → `409`. |
| `POST /jobs/{id}/publish` | `{ reason? }` | `200` job | `Draft`/`Paused` → `Published`. Needs title, description, location, ≥1 requirement and a future `closesAt` if set (else `400`). |
| `POST /jobs/{id}/resume` | `{ reason? }` | `200` job | Alias of publish for a `Paused` job (same checks). |
| `POST /jobs/{id}/pause` | `{ reason? }` | `200` job | `Published` → `Paused`. |
| `POST /jobs/{id}/close` | `{ reason? }` | `200` job | `Published`/`Paused` → `Closed`. |
| `POST /jobs/{id}/archive` | `{ reason? }` | `200` job | `Draft`/`Closed` → `Archived` (terminal). **OrganizationAdmin only**; a Recruiter receives `404` and nothing changes. |
| `GET /jobs/{id}/history` | query `page`, `pageSize` (≤50) | `200` paged `{ from, to, byUserId, at, reason }` | History is never deleted. |
| `GET /jobs/{id}/requirements` | — | `200` array | |
| `POST /jobs/{id}/requirements` | `{ kind, text, isRequired, minYears? }` | `201` requirement | At most 30 per job; only while the job is `Draft` or `Paused` (else `409`). |
| `PUT /jobs/{id}/requirements/{requirementId}` | same body | `200` | Same status rule. Requirement ids are always resolved together with the job id. |
| `DELETE /jobs/{id}/requirements/{requirementId}` | — | `204` | Same status rule. Publishing or resuming still needs ≥1 requirement. |

- **No `DELETE /jobs/{id}`:** jobs are never removed; the end of life is `Archived`. The route answers `404`/`405`.
- **Concurrency:** every mutation (edit, requirement change, transition) requires `If-Match` with the job `ETag` (database `xmin`): missing → `428`, stale or malformed → `412`. Each mutation runs in a transaction with `SELECT … FOR UPDATE` on the job, re-checks the active organization and the actor's active membership, and writes the status history in the same transaction. Two simultaneous transitions: one wins, the other gets `409`/`412`.
- **State machine** (single source in the Domain): `Draft → Published | Archived`; `Published → Paused | Closed`; `Paused → Published | Closed`; `Closed → Archived`; `Archived` terminal. Any other transition → `409`.
- **Limits:** `title` ≤120, `description` ≤10 000, `location` ≤120, requirement `text` ≤300, `reason` ≤300, requirements ≤30, `minYears` 0–60. Enums are accepted by name only (`workMode`: OnSite|Hybrid|Remote; `employmentType`: FullTime|PartTime|Contract|Temporary|Internship|Freelance; `seniority`: Intern|Junior|Mid|Senior|Lead|Director; `kind`: Skill|Experience|Education|Language|Other).
- **Salary:** `salaryMin`/`salaryMax` ≥0, ≤10 000 000, min ≤ max; `currency` required with an amount and one of `BRL USD EUR GBP CAD AUD MXN ARS CLP COP CHF JPY`; `showSalary=true` requires a range. The salary is hidden publicly unless `showSalary`.
- **Text rules:** plain text, no control or bidi characters. `description` and requirement `text` are rejected with `400` (no echo of the text) when they match the sensitive-attribute term list (see `SECURITY.md`).
- Validation errors are `400` with field names and generic messages only.

## Public jobs (anonymous)

Anonymous on purpose: only these two routes. Only jobs that are `Published`, not expired (`closesAt` null or in the future) and whose organization is active are visible. Anything else (draft, paused, closed, archived, expired, inactive organization, unknown id) gives the same `404`.

| Method and route | Success | Notes |
|---|---|---|
| `GET /api/jobs` | `200 { items, page, pageSize, total }` | Query: `page` (default 1), `pageSize` (default 20, ≤50, and `page × pageSize ≤ 1000` else `400`), `q` (≤100 chars, matches title/description), `location`, `workMode`, `employmentType`, `seniority`, `salaryMin`, `salaryMax`, `organizationSlug`, `sort` (`publishedAt` default, or `title`), `dir` (`asc`/`desc`). There is no salary sort. Salary filters only consider jobs with `showSalary=true`. `%`, `_` and `\` in text are escaped. |
| `GET /api/jobs/{id}` | `200` job detail | Includes requirements. A malformed id returns the same uniform `404` as an unknown job (`no-store`). |

- **Public DTO (allow-list):** `id, title, location, workMode, employmentType, seniority, publishedAt, closesAt, organization { name, slug }`, `description` and `requirements` on detail, and `salary { min, max, currency }`, which is `null` unless `showSalary` is true (there is no `salaryVisible` field). Never `organizationId`, `createdByUserId`, internal `status`, history or user ids.
- **Cache:** `Cache-Control: public, max-age=30` only on anonymous `200` responses; requests carrying credentials and every non-200 get `no-store`.
- **Rate limits** (per IP, selected by endpoint policy metadata, not by path): list `job-public-search` 60/minute, detail `job-public-detail` 120/minute; `429` `application/problem+json` with `Retry-After`.

## Favorites: `/api/candidates/me/favorites`

Role `Candidate`; owner resolved from the token only; `Cache-Control: no-store`.

| Method and route | Success | Notes |
|---|---|---|
| `GET /api/candidates/me/favorites` | `200` array | Currently public jobs as public list items plus `favoritedAt`; favorites whose job is no longer public return only `{ jobId, available: false }` (no title or data). |
| `PUT /api/candidates/me/favorites/{jobId}` | `204` | Idempotent. A job that is not currently public → `404`. Maximum **200** favorites per candidate (`409`), serialised under the user's row lock. |
| `DELETE /api/candidates/me/favorites/{jobId}` | `204` | Idempotent, also when the job no longer exists or was never favorited. |

## M3 rate limits

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `job-public-search` | `GET /api/jobs` | — | 60/minute |
| `job-public-detail` | `GET /api/jobs/{id}` | — | 120/minute |
| `job-write` | management mutations | 120/minute | 360/minute |
| `favorites-write` | favorites `PUT`/`DELETE` | 60/minute | 180/minute |

In-process and single-instance, like M1 and M2. M1 and M2 limits are unchanged.

# M4 API contracts: applications

All M4 responses are private: `Cache-Control: no-store`. Failures use `application/problem+json` without echoing submitted text (cover letter, names, file names).

## Candidate: apply

Role `Candidate`; the applicant is resolved from the token only. Nothing about the snapshot, organization, status or candidate id is read from the body.

| Method and route | Success | Notes |
|---|---|---|
| `POST /api/jobs/{jobId}/applications` | `201` application + `ETag`; `200` on an idempotent replay | Body `{ coverLetter?, shareContactInfo, shareProfileDetails }`. `coverLetter` is plain text, at most **2000** characters, no control characters. Authentication is required (this route is not part of the anonymous `/api/jobs` surface). |

Header `Idempotency-Key` (optional, at most **64** characters): scope is **(user, job, key)** and is valid for **24 hours**; the server stores a hash of the normalised body. Same key and same body → the same application (`200`, no new row, no new event). Same key with a different body → `422`. A key never matches another user's request.

Errors:

| Status | Meaning |
|---|---|
| `404` | The job is not open (Draft, Paused, Closed, Archived, expired, organization inactive, unknown): one uniform body. |
| `409` + `code` | `self_application` (the caller has any active membership in the job's organization), `application_already_exists`, `application_withdrawn` (one application per job and candidate forever; no re-applying after withdrawing), `profile_required`, `resume_required` (a current resume that is not `Infected` is mandatory). |
| `400` | Validation, including `shareProfileDetails=true` while the profile `Visibility` is `Private`. |
| `422` | `Idempotency-Key` reused with a different body. |
| `429` | More than **30** applications by the candidate in 24 hours, or a rate limit (see below). |

The job is verified inside the transaction under a shared row lock (`FOR SHARE`); the unique index `(JobId, CandidateUserId)` guarantees a single application when two requests race (one `201`, the other `200` replay or `409`).

## Candidate: read and withdraw

| Method and route | Success | Notes |
|---|---|---|
| `GET /api/candidates/me/applications` | `200 { items, page, pageSize, hasMore }` | Query: `page`, `pageSize` (≤ 50), `page × pageSize ≤ 1000`, `status` (`Active`/`Withdrawn`). Items show the job title and organization name **as snapshotted at apply time**, never internal job or organization data. |
| `GET /api/candidates/me/applications/{id}` | `200` detail + `ETag` | The owner's complete snapshot and `events` (type and time; `ByUserId` is never returned). Another candidate's id → `404`. |
| `POST /api/candidates/me/applications/{id}/withdraw` | `200` application + new `ETag` | Body `{ reason? }` (≤ 300). Requires `If-Match`. Order of checks: `404` (not the owner) → `428` (no `If-Match`) / `412` (stale) → state. Repeating on an already withdrawn application returns `200` without a new event (send the current `ETag`). There is no deletion of an application. |

## Recruiter: `/api/organizations/{orgId}/jobs/{jobId}/applications`

Policy `OrganizationRouteMember`; `X-Organization-Id` must equal the route organization. The job is resolved through the tenant and every child by `(application.Id == id && application.JobId == jobId)`. Anything outside the caller's organization, a non-member, an inactive organization or an unknown id → one uniform `404`.

| Method and route | Success | Notes |
|---|---|---|
| `GET .../applications` | `200 { items, page, pageSize, hasMore }` | Filters: `status`, `from`, `to` (application date). `pageSize` ≤ 50, `page × pageSize ≤ 1000`. No ranking, score or automatic ordering other than date. |
| `GET .../applications/{id}` | `200` detail | Identified by `applicationId`; never `CandidateUserId`. **Core** (name, headline, city/state/country, cover letter, resume reference) is always present. **Details** only while the application is `Active`, the candidate consented (`shareProfileDetails`) **and** the profile is currently `VisibleToApplied`. **Contact** (phone, e-mail) only while `Active`, `shareContactInfo` was given **and** the profile is currently `VisibleToApplied` (the same single rule as Details). For a `Withdrawn` application or a `Private` profile the Details and contact are omitted. |
| `GET .../applications/{id}/resume` | `200` file | Only if the resume scan status is `Clean` (or `Skipped` in Development/Testing running with `Scanner:Mode=Skipped`), a scanned hash is recorded, the application is inside `RetainUntil` (`null` while the job is open), and the SHA-256 of the served bytes matches both the snapshot and the scanned hash (the registered size is also enforced). `Content-Disposition: attachment` with a fixed name, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`, `Cache-Control: no-store`. `Pending`, `Infected`, `Error` or retention expired → `409`/`404` with no content. The download is audited (actor and application id only). |

## M4 rate limits

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `application-apply` | `POST /api/jobs/{jobId}/applications` | 30/hour | 90/hour |
| `application-withdraw` | `POST .../withdraw` | 30/hour | 90/hour |
| `application-read-candidate` | candidate `GET` routes | 120/minute | 360/minute |
| `application-read-recruiter` | recruiter list and detail | 120/minute | 360/minute |
| `application-resume-download` | recruiter resume download | 60/hour | 180/hour |

Selected by endpoint policy metadata, never by path; `429` is `application/problem+json` with `Retry-After`. In-process and single-instance, like M1-M3.

## M5 API contracts: recruitment pipeline

Base: `/api/organizations/{orgId}/jobs/{jobId}/...` (recruiter routes) with `X-Organization-Id` equal to the route organization and policy `OrganizationRouteMember` (`OrganizationRouteAdmin` where noted). The job is resolved through the tenant and every child by `(child.Id == id && child.ApplicationId == application.Id && application.JobId == jobId)`. Every response is `Cache-Control: no-store`. Another organization, another job, a stage of another job, a Recruiter calling an Admin-only route, an inactive organization or a removed membership all return the same `404` Problem Details.

**Order of answers (all mutations on an application):** `404` (hierarchy, membership, role) → `428` (no `If-Match`) / `412` (stale or malformed `If-Match`) → state (`409`). The `If-Match` is the application's `ETag` (xmin); the job's `ETag` is used for stage configuration.

### State machine (single source: Domain)

| Action | Who | Rule | Errors |
|---|---|---|---|
| `POST .../applications/{id}/move` `{ targetStageId, reasonCode?, note? }` | Recruiter, OrganizationAdmin | Only an `Active` application. Forward by one stage: no reason needed. Skipping stages: `reasonCode: FastTrack`. Going back: exactly one stage and `reasonCode: Correction`. Same stage: `200`, idempotent, nothing recorded. The destination stage must belong to the same job. | `409` going back more than one stage, destination of kind `Hired` (use `hire`), application not `Active`; `400` missing/invalid reason; `404` stage of another job or organization |
| `POST .../applications/{id}/reject` `{ reasonCode, note? }` | Recruiter, OrganizationAdmin | `Active` → `Rejected` from any stage. `reasonCode` is required and from the closed list `RequirementsNotMet`, `PositionFilled`, `CandidateDeclined`, `OtherJobRelated`. | `400` missing/invalid reason; `409` not `Active` |
| `POST .../applications/{id}/hire` | OrganizationAdmin only (Recruiter → `404`) | Only an `Active` application whose current stage is of kind `Offer`; it moves to the `Hired` stage and becomes `Hired` (terminal). | `409` not `Active` or not at `Offer` |
| `POST .../applications/{id}/reopen` `{ reasonCode, note? }` | OrganizationAdmin only | Only a `Rejected` application, back to the stage it was in. `reasonCode`: `Reconsidered` or `ErrorCorrection`. At most 2 reopens per application. Never on an `Archived` job. | `409` not `Rejected`, limit reached; `400` invalid reason |

- `Withdrawn` is terminal and cannot be moved, rejected, hired or reopened by the organization (`409`).
- Any action on a job in `Archived` status → `409` with `code: job_archived`. Moves, rejections, hirings and reopenings are allowed while the job is `Published`, `Paused` or `Closed`.
- Success returns the updated application summary with the new `ETag`. Every transition writes, in the same transaction, one internal `ApplicationMovement` (reason, note, actor) and one candidate-safe `ApplicationEvent` (`StageChanged`, `Rejected`, `Hired`, `Reopened`) with no note or reason.
- **Candidate withdrawal (changed from M4):** `POST /api/candidates/me/applications/{id}/withdraw` only works for `Active` applications: an already `Withdrawn` one returns `200` without a new event; a `Rejected` or `Hired` one returns `409` with `code: not_withdrawable`.
- **Visibility to the organization (`RevealTo`):** `Active` and `Hired` applications show **Details** and **contact** if the candidate consented and the profile is currently `VisibleToApplied`; `Rejected` and `Withdrawn` hide both. Core and status always remain.

### Stages: `.../jobs/{jobId}/stages`

Every job is created with the default 7 stages (Application, Resume Screening, Assessment, HR Interview, Technical Interview, Offer, Hired) in the same transaction, and a migration backfill gave the same template to jobs that already existed (their applications start at the Application stage).

| Method and route | Success | Notes |
|---|---|---|
| `GET .../stages` | `200` ordered list | `{ id, name, order, kind, visibleToCandidate }` plus the application count per stage. |
| `POST .../stages` | `201` stage | `{ name, kind (Custom, ResumeScreening, Assessment or Interview), visibleToCandidate, position }` (1-based, between the Application stage and the Hired stage; the new stage is inserted before the stage currently at that position). Only with the job `Draft` or `Paused`; requires the job `If-Match`. Inserting keeps the relative order of the existing stages. |
| `PUT .../stages/{stageId}` | `200` stage | Rename and `visibleToCandidate`; the kind never changes. Same conditions. |
| `DELETE .../stages/{stageId}` | `204` | Only a custom/intermediate stage with no candidates. `409` + `code: stage_in_use` if any application's current stage OR any movement references it; `409` for the fixed kinds (Application, Offer, Hired). |
| `PUT .../stages/order` | `200` ordered list | `{ stageIds: [...] }`. Only while the job has **zero** applications (`409` otherwise). Updated in two phases inside one transaction because of the unique `(JobId, Order)` index. |

Invariants (checked on every change, `400` on violation): 3 to 12 stages; exactly one `Application`, one `Offer` and one `Hired`; the first is `Application`, the last is `Hired`, `Offer` comes before `Hired`; contiguous order; names ≤ 60 characters, unique per job (case-insensitive). Configuration requires the job `FOR UPDATE` lock and `If-Match` of the job (`428`/`412`); allowed only in `Draft` or `Paused` (`409` otherwise).

### Kanban: `GET .../pipeline`

`200 { stages: [ { id, name, order, kind, count, cards: [ ... ], hasMore } ] }`. Query: `status`, `from`, `to` (application date, allow-listed), `page`, `pageSize` ≤ 50 per stage with `page × pageSize ≤ 1000`; counts are capped at 1000. Cards carry only Core data (name, headline, city/state/country), `applicationId`, `status`, `appliedAt` and `stageEnteredAt`; never `CandidateUserId`, e-mail or phone without consent (`RevealTo` applies). The only orderings are `appliedAt` and `stageEnteredAt`; there is no ranking, score or automatic ordering. The request runs a constant number of aggregated queries (no N+1).

### Evaluations: `.../applications/{id}/evaluations`

| Method and route | Success | Notes |
|---|---|---|
| `GET .../evaluations` | `200` list | **Anti-anchoring:** a Recruiter sees other evaluators' evaluations of a stage only after submitting their own for that stage; an OrganizationAdmin sees all. Recommendation counts follow the same rule and are never an aggregate score. Evaluators are shown as `displayName` only to members of the same organization. |
| `POST .../evaluations` | `201` + `ETag` | `{ stageId, recommendation (StrongNo, No, Yes, StrongYes), criteriaScores? [{ criterion ≤ 60, score 1-5 }] (≤ 10, unique), comment? ≤ 2000 }`. One per `(application, stage, evaluator)`: a concurrent duplicate gives `409`, never `500`. |
| `PUT .../evaluations/{evaluationId}` | `200` + `ETag` | Only the evaluator, with `If-Match` (`428`/`412`). |

There is no `DELETE`. Create and edit only for an `Active` application on a job that is not `Archived` (`409` for `Withdrawn`, `Rejected`, `Hired`: read-only). A user who is also a candidate of the same job cannot evaluate it (`409`). Never visible to the candidate.

### Notes: `.../applications/{id}/notes`

| Method and route | Success | Notes |
|---|---|---|
| `GET .../notes` | `200` list | `Team` notes for any member of the organization; `Author` notes only for their author (omitted for everyone else, including the OrganizationAdmin). |
| `POST .../notes` | `201` + `ETag` | `{ text ≤ 2000, visibility: Author or Team }`. |
| `PUT .../notes/{noteId}` | `200` + `ETag` | Only the author, with `If-Match`. `Author` → `Team` is allowed; `Team` → `Author` is not (`409`). |
| `DELETE .../notes/{noteId}` | `204` | Only the author, with `If-Match`. An `Author` note of someone else is `404` by id. |

Allowed for `Active`, `Rejected` and `Hired` applications; `409` for `Withdrawn` or an `Archived` job. A user who is also a candidate of the same job gets `409`. Never visible to the candidate.

### Candidate view (existing routes)

`GET /api/candidates/me/applications` and `GET .../{id}` are projections: `status` is one of `Active`, `Withdrawn`, `Hired`, `Closed` (a rejection is shown as `Closed`, without a reason); `currentStage` is the current stage name if it is visible to the candidate, otherwise the most recent visible stage the application has been in (or `null`); the timeline contains `Applied`, `Withdrawn`, `Hired`, `Closed` and `StageChanged` only for visible destination stages. Never returned: `ReasonCode`, notes, evaluations, `ByUserId`, actor names, hidden stage names.

### M5 rate limits

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `pipeline-stage-config` | stage create, rename, delete, reorder | 30/minute | 90/minute |
| `pipeline-move` | move, reject, hire, reopen | 120/minute | 360/minute |
| `pipeline-feedback` | evaluations and notes (writes) | 60/minute | 180/minute |
| `pipeline-read` | stages, pipeline, evaluations and notes (reads) | 120/minute | 360/minute |

Selected by endpoint policy metadata, never by path (no bypass with a trailing slash, casing, `;` or `%2F`); `429` is `application/problem+json` with `Retry-After`. In-process and single-instance, like M1-M4.



## M6 API contracts: assessments

Answers always follow **404 → 428/412 → 409 → 400**. Every response is `no-store`. `409` bodies carry a stable `code`. Nothing in M6 moves, rejects, orders, filters or ranks an application: the objective score is informative and exists only in one recruiter route.

### Questionnaires (organization scope): `/api/organizations/{orgId}/questionnaires`

Roles: Recruiter and OrganizationAdmin draft, clone, discard, assign and cancel; **publish, retire and archive are OrganizationAdmin only** (Recruiter → uniform `404`). Mutations of a version need its `If-Match` (`428`/`412`) and answer a new `ETag`.

| Method and route | Success | Notes |
|---|---|---|
| `POST /questionnaires` | `201` + `ETag` | `{ title ≤ 120, timeLimitMinutes? 5-240, questions? [...] }` creates the questionnaire and its Draft v1. `title` is unique per organization among non-archived ones (case-insensitive, `409 conflict`). Max 100 non-archived (`409 limit_reached`). |
| `GET /questionnaires` | `200` page | `includeArchived`, `page`, `pageSize ≤ 50` (`page × pageSize ≤ 1000`). `{ id, title, versionCount, latestVersion, latestStatus }`: never content. |
| `GET /questionnaires/{id}` | `200` | The questionnaire and its version summaries (no content, no key). |
| `POST /questionnaires/{id}/archive` | `200` | Admin only, idempotent. No new versions and no new assignments; existing assignments stay readable. |
| `POST /questionnaires/{id}/versions` `{ copyFromVersionId? }` | `201` + `ETag` | A new **Draft** copied from the given (default: latest) version, with a new contiguous number. `409` `draft_exists` (one Draft at a time) or `limit_reached` (20 versions). `404` if the caller is taking the source version. |
| `GET /questionnaires/{id}/versions/{versionId}` | `200` + `ETag` | Full content **with the answer key and points** (recruiter side only). `404` for a member who is taking this very version. |
| `PUT /questionnaires/{id}/versions/{versionId}` | `200` + `ETag` | Replaces title, time limit and the **whole** content of a Draft: `questions: [{ kind: SingleChoice, MultiChoice, ShortText or LongText; prompt ≤ 1000; required; points? 0-100 (choice only); options? ≤ 10 [{ text ≤ 200, isCorrect }] }]`, ≤ 30 questions. Every id is generated by the server. Body ≤ 256 KB. `409 version_not_draft`. |
| `DELETE /questionnaires/{id}/versions/{versionId}` | `204` | Discards a Draft only (`409 version_not_draft`). |
| `POST /questionnaires/{id}/versions/{versionId}/publish` | `200` + `ETag` | Admin only. `400` + `code: version_invalid` unless: ≥ 1 question; choice questions have 2-10 distinct options; `SingleChoice` exactly one correct, `MultiChoice` at least one; total points ≤ 1000; no sensitive-attribute term (the M3 heuristic list) in prompts or options. A Published version is **immutable** (API and change tracker). |
| `POST /questionnaires/{id}/versions/{versionId}/retire` | `200` + `ETag` | Admin only; `409 version_not_published`. A Retired version cannot be assigned but stays readable by existing assignments. |

### Assignments (recruiter): `.../jobs/{jobId}/applications/{applicationId}/assessments`

| Method and route | Success | Notes |
|---|---|---|
| `POST .../assessments` `{ versionId, dueInDays 1-30 }` | `201` + `ETag` | Needs: application `Active`, current stage of kind **`Assessment`**, job `Published`/`Paused`/`Closed`, questionnaire not archived, version `Published`. `404` for a version of another organization or an unknown one (never `400`). `409` codes: `stage_not_assessment`, `application_not_active`, `job_archived`, `job_not_open`, `version_not_published`, `questionnaire_archived`, `already_assigned` (an active or submitted one exists), `reassign_not_allowed` (a started attempt needs a NEW version), `limit_reached` (5 per application, 200 open per organization). `DueAt` is computed by the server. |
| `GET .../assessments` | `200` list | Neutral data only: `{ id, versionId, title, versionNumber, status, assignedAt, dueAt, startedAt, submittedAt, cancelledAt, expiredAt }`. Never answers or score. |
| `GET .../assessments/{assignmentId}` | `200` + `ETag` | `{ assignment, reveal, answers?, result? }`. `reveal`: `NotSubmitted`, `Hidden` (application `Rejected` or `Withdrawn`: answers, text and score are omitted), `PendingOwnEvaluation` (a Recruiter sees them only after submitting their OWN evaluation for the assignment's stage; an OrganizationAdmin sees them at once) or `Visible` (`answers` and `result: { objectiveScore, objectiveMax }`). Drafts are never visible. A revealed read is audited as `assessment.answers.read`. |
| `POST .../assessments/{assignmentId}/cancel` | `200` + `ETag` | `If-Match` required. Only `Pending`/`InProgress` (`409` otherwise). The saved draft is deleted. |

The candidate of the application (a member added later) gets `404` on every route here. Rejecting, withdrawing or hiring an application cancels its open assignments in the same transaction; moving it out of the `Assessment` stage does not cancel them but blocks `start`/`PUT`/`submit` (`409 stage_not_assessment`); reopening never resurrects a cancelled one.

### Candidate: `/api/candidates/me/assessments`

Role `Candidate` only, ownership resolved from the token through the application; any other id is a uniform `404`; `X-Organization-Id` is ignored. **The candidate never receives the answer key, points, a score, `isCorrect`, an organization id or a version id.**

| Method and route | Success | Notes |
|---|---|---|
| `GET /assessments` | `200` page | `page`, `pageSize ≤ 50`. `{ id, applicationId, jobTitle, organizationName, title, status, assignedAt, dueAt, startedAt, expiresAt, submittedAt, timeLimitMinutes, questionCount }`. |
| `GET /assessments/{id}` | `200` + `ETag` | `Pending`, `Expired`, `Cancelled`: metadata and the notice version only (`questions: null`). `InProgress`: the questions (`id, order, kind, prompt, required, options [{ id, order, text }]`) and the saved draft. `Submitted`: only the candidate's own answers. |
| `POST /assessments/{id}/start` `{ acceptNotice: true }` | `200` + `ETag` | Starts the clock on the server (idempotent: a repeat never moves `startedAt`/`expiresAt`). Requires accepting the notice (`400`), `Pending`, now ≤ `DueAt`, application `Active` and at an `Assessment` stage, job not `Archived`. `expiresAt = min(DueAt, startedAt + timeLimit)`. |
| `PUT /assessments/{id}/answers` `{ answers: [{ questionId, selectedOptionIds?, text? }] }` | `200` + `ETag` | Saves the draft (replaces all saved answers). `If-Match` required. Body ≤ 256 KB. |
| `POST /assessments/{id}/submit` `{ answers? }` + optional `Idempotency-Key` | `200` `{ status: "Submitted", submittedAt }` | Single submission; without a body the saved draft is used. All required questions must be answered. Same key and same body within 24 h replays the original answer; same key, different body `422 idempotency_key_reused`; another or no key after submission `409 assessment_already_submitted`. |

Time rules (server clock only): `start` after `DueAt`, and `PUT`/`submit` after the hard deadline give `409 assessment_expired` and persist `Expired` (the draft is deleted). The hard deadline is `min(DueAt, expiresAt + 30 s)` when the time limit ends it and `DueAt` otherwise: **the 30 s tolerance never extends `DueAt`**. `submit`/`PUT` before the start: `409 assessment_not_started`. Invalid answers (unknown question, option of another question, duplicates, too many options, wrong text length, text on a choice question, control or bidi characters, missing required answer) are all the same generic `400` on field `answers`: no oracle. Text: `ShortText` ≤ 500 (single line), `LongText` ≤ 4000 (newlines allowed), plain text.

Scoring (server, once, inside the submit transaction, from the frozen version only): `SingleChoice` = points if the chosen option is the correct one; `MultiChoice` = all-or-nothing on the exact set; text is never scored; `null` score/max when no question has points. Never returned to the candidate.

The data export (`POST /api/candidates/me/data-export`) now includes `assessments`: the candidate's own submitted answers (question text, chosen option texts, text), without key or score.

### M6 rate limits

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `assessment-manage` | questionnaire create, version create/replace/discard, publish, retire, archive | 30/minute | 90/minute |
| `assessment-read` | questionnaire/version reads, recruiter assignment reads, candidate list and detail | 120/minute | 360/minute |
| `assessment-assign` | assign, cancel | 60/minute | 180/minute |
| `assessment-candidate` | start, draft `PUT`, submit | 30/minute | 90/minute |


## M7 API contracts: invitations, interviews, notifications

Answers follow **404 → 428/412 → 409 → 400**. Every response (including `401`/`404`/`429`) of the new routes is `no-store`, also the global ones (`/api/invitations`, `/api/notifications`, `/api/candidates/me/interviews`).

### Invitations (replace `POST .../members`)

| Method and route | Success | Notes |
|---|---|---|
| `POST /api/organizations/{orgId}/invitations` `{ email, role: "Recruiter" }` | `201 { id, email, role, status: "Pending", expiresAt, createdAt }` | OrganizationAdmin only (Recruiter → `404`). **Only `Recruiter`** (`OrganizationAdmin` or anything else → `400`); promotion to Admin is a later `PATCH .../members/{id}`. The answer is identical whether or not an account with that e-mail exists and **never carries the token** (it goes to the invitation delivery after the commit). `409` codes: `invitation_pending` (one pending per e-mail), `already_member` (of THIS organization), `limit_reached` (100 pending; overdue ones are expired first and do not count). Valid for 7 days. |
| `GET /api/organizations/{orgId}/invitations` | `200` page | Admin only. `page`, `pageSize ≤ 50`. Never the token or its hash. |
| `POST /api/organizations/{orgId}/invitations/{id}/revoke` | `200` | Admin only. Idempotent for a revoked one; `409 invitation_accepted` for an accepted one. |
| `POST /api/invitations/accept` `{ token }` | `200 { accepted: true }` | Any authenticated, active user whose e-mail matches (`PlatformAdmin` has no special power). The token travels only in this body (≤ 128 characters, letters/digits/`-`/`_`, else `400`). Unknown, used, revoked, expired token, other e-mail, inactive organization: **the same `404` `invitation_invalid`**. Extra body fields are ignored. Creates the membership as `Recruiter`. |

Invitations are available only in `Development` and `Testing` until a real delivery provider exists (M9); elsewhere `Invitations:Enabled` must stay `false` (the application refuses to start otherwise) and the two create/accept routes answer `404`.

### Interviews (recruiter): `.../jobs/{jobId}/applications/{applicationId}/interviews`

Recruiter and OrganizationAdmin. The candidate of the application gets `404` on every route; a member who is a competing candidate of the same job gets `409 conflict_of_interest` on create/reschedule/cancel/complete and cannot be a participant.

| Method and route | Success | Notes |
|---|---|---|
| `POST .../interviews` `{ startsAt, durationMinutes 15-240, mode: Online or OnSite, location?, meetingUrl?, participants: [{ userId, role: Lead or Panel }] }` | `201` + `ETag` | `startsAt` is an ISO-8601 string with an **explicit offset** (`Z` or `±HH:MM`; without it `400`), stored in UTC, between 1 hour and 90 days ahead. `Online` requires `meetingUrl` and forbids `location`; `OnSite` the opposite. `meetingUrl`: `https` only, no credentials, default port, a real DNS name (no IP in any notation, no `localhost`, `.local`, `.internal`…, no single-label host, no `xn--`), ≤ 500; the server never calls it. 1-6 participants, exactly one `Lead`, all ACTIVE members of the organization, none the candidate or competing for the same job: **any** bad participant is the same `400` on `participants`. Needs the application `Active`, at a stage of kind `Interview`, job `Published`/`Paused`/`Closed`. `409` codes: `interview_conflict` (overlap, see below), `stage_not_interview`, `application_not_active`, `job_archived`, `limit_reached` (20 open and 50 total per application, 500 open per organization), `conflict_of_interest`. |
| `GET .../interviews`, `GET .../interviews/{id}` | `200` (+ `ETag`) | With participants `{ userId, displayName, role }` (no e-mail). |
| `POST .../interviews/{id}/reschedule` (same body without participants) | `200` + `ETag` | `If-Match`. Back to `Proposed` and needs a new confirmation; version +1 (max 10 reschedules, `409 limit_reached`). Participants are re-validated (`400` if one left the organization). |
| `POST .../interviews/{id}/cancel` | `200` | `If-Match`. Not for `Cancelled`/`Completed` (`409 invalid_transition`). |
| `POST .../interviews/{id}/complete` | `200` | `If-Match`. Only `Confirmed` and only after the start (`409 interview_not_started`). |
| `GET /api/organizations/{orgId}/interviewers` | `200` page | Recruiter and Admin. Only `{ userId, displayName }` of active members (a Recruiter cannot list `/members`). |

State machine: `Proposed → Confirmed | DeclinedByCandidate | Cancelled | Proposed (reschedule)`; `Confirmed → DeclinedByCandidate (before the start) | Cancelled | Completed | Proposed`; `DeclinedByCandidate → Cancelled | Proposed`; `Cancelled` and `Completed` are terminal. **Overlaps:** two active intervals `[start, end)` of the same person (interviewer or candidate) in the SAME organization cannot overlap (adjacent is fine); enforced by a GiST exclusion constraint, a lost race is `409 interview_conflict` (never `500`), and the answer never says who or what collided. Another organization's commitments are invisible. Cancel, decline, completion, reschedule, rejection, withdrawal and hiring release or move the slots in the same transaction. Reject, Withdraw and Hire cancel the open interviews of the application; moving out of the Interview stage cancels nothing but blocks confirm/decline.

### Interviews (candidate): `/api/candidates/me/interviews`

Role `Candidate`; the owner is resolved from the token through the application; `X-Organization-Id` is ignored; a foreign id is a uniform `404`.

| Method and route | Success | Notes |
|---|---|---|
| `GET /api/candidates/me/interviews` (`page`, `pageSize ≤ 50`), `GET .../{id}` (+ `ETag`) | `200` | `{ id, applicationId, jobTitle, organizationName, startsAt, durationMinutes, mode, status, location, meetingUrl, leadDisplayName, rowVersion }`. `location`, `meetingUrl` and `leadDisplayName` exist **only while `Proposed` or `Confirmed`** (an exception to "never a recruiter's name", limited to the Lead's display name). Never a user id, e-mail, the panel, notes or evaluations. |
| `POST .../{id}/confirm`, `POST .../{id}/decline` | `200` | `If-Match` required. Idempotent (a repeat writes no new notification). `409 interview_past` once started, `409` if the application is not `Active`, not at an Interview stage or the job is archived. A refusal never rejects the application. |

### Notifications: `/api/notifications`

Authenticated users only see their own (`RecipientUserId == sub`; a foreign id is the same `404` as an unknown one; no special access for `PlatformAdmin`).

| Method and route | Success | Notes |
|---|---|---|
| `GET /api/notifications` (`unread`, `page`, `pageSize ≤ 50`) | `200` page | `{ id, type, payload, createdAt, readAt }`. The payload holds ids and codes only (never a link, location, name, reason, note or hidden-stage name). Independent of the external delivery state. |
| `PATCH /api/notifications/{id}/read` | `204` | Idempotent. |
| `GET /api/notifications/preferences`, `PUT /api/notifications/preferences` `{ preferences: [{ type, enabled }] }` | `200` | Only `StageChanged` can be switched off (it is then not even written); every other type is critical: `enabled: false` → `400`. |

Types and recipients: `StageChanged` (candidate, only when the destination stage is visible to the candidate), `ApplicationClosed` (candidate, neutral, no reason), `ApplicationHired`, `AssessmentAssigned` (candidate), `InterviewProposed`, `InterviewRescheduled`, `InterviewCancelled` (candidate and interviewers), `InterviewConfirmed`, `InterviewDeclined` (interviewers). Rows are written in the same transaction as the event (a rollback leaves nothing) with a deterministic dedupe key per event and version.

### M7 rate limits

| Policy | Applies to | Per user | Per IP |
|---|---|---|---|
| `interviews-write` | create, reschedule, cancel, complete | 60/minute | 180/minute |
| `interviews-read` | recruiter and candidate reads, interviewer directory | 120/minute | 360/minute |
| `candidate-interview-respond` | confirm, decline | 30/minute | 90/minute |
| `invitations-manage` | create, revoke | 20/minute | 60/minute |
| `invitations-read` | invitation list | 60/minute | 180/minute |
| `invitations-accept` | accept | 10/minute | 30/minute |
| `notifications-read` | inbox, preferences read | 120/minute | 360/minute |
| `notifications-write` | mark read, preferences write | 60/minute | 180/minute |


### M8 audit action names (organizational allowlist for `GET /audit-events`)

`organization.created`, `admin.member.role_changed`, `admin.member.deactivated`, `admin.audit.read`, `invitation.created|revoked|accepted`, `interview.created|rescheduled`, `application.resume.downloaded`, `assessment.questionnaire.created|archived`, `assessment.version.created|updated|discarded`, `assessment.assigned|cancelled|answers.read`, `evaluation.created|updated`, `note.created|updated|deleted`. The earlier names `membership.role_changed` / `membership.removed` were renamed to `admin.member.*` (events already stored under the old names are not readable through the endpoint).
