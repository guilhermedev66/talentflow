# M1 API contracts

All error responses use `application/problem+json`. Endpoints require a valid bearer access token unless marked public. Organization routes also require `X-Organization-Id: <organization-guid>` matching the route ID and an active membership.

## Authentication

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/auth/register` (public) | `{ email, password, displayName }` | `201` user profile | Creates only a global Candidate. Duplicate email returns `409`; password minimum is 10 characters. Unknown fields such as role/org are ignored. |
| `POST /api/auth/login` (public) | `{ email, password }` | `200 { tokens: { accessToken, refreshToken, accessTokenExpiresAt }, user }` | Invalid email/password or inactive account returns generic `401`. |
| `POST /api/auth/refresh` (public) | `{ refreshToken }` | `200` same token envelope | Rotation returns a new refresh token. Invalid, expired, used, or revoked token returns `401`; replay revokes the family. |
| `POST /api/auth/logout` | `{ refreshToken }` | `204` | Revokes the caller's `sid` family. |
| `POST /api/auth/logout-all` | empty body | `204` | Revokes all sessions for the caller. |
| `GET /api/auth/me` | — | `200` user profile | Returns id, email, display name, and global role. |

## Organizations and memberships

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/organizations` | `{ name, slug }` | `201` organization | Any authenticated user can onboard an organization and becomes its OrganizationAdmin. Maximum three created by that user. |
| `GET /api/organizations` | — | `200` array | Lists only the caller's active memberships. |
| `GET /api/organizations/{id}` | — | `200` organization | Requires matching tenant header and active membership; otherwise `404`. |
| `GET /api/organizations/{id}/members` | — | `200` member array | OrganizationAdmin only; Recruiter receives `404`. |
| `POST /api/organizations/{id}/members` | `{ email, role }` | `201 { membershipId, role, email }` | Admin only; email must identify an active existing user; role is Recruiter or OrganizationAdmin. The response echoes the submitted email and does not include the target's user ID or display name. |
| `PATCH /api/organizations/{id}/members/{membershipId}` | `{ role }` | `200 { id, role }` | Admin only; cannot demote the last active admin (`409`). |
| `DELETE /api/organizations/{id}/members/{membershipId}` | — | `204` | Admin only; cannot remove the last active admin (`409`). |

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

