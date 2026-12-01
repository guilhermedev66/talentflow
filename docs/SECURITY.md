# M1 security notes

## Authentication and sessions

- Configure `Jwt:SigningKey` through user-secrets or `Jwt__SigningKey`; the API rejects a missing key outside `Testing` and requires at least 32 UTF-8 bytes. Use a different key outside local development. JWT validation pins HS256 and validates issuer, audience, signature, expiry, and a 20 second clock skew.
- The access token lasts 15 minutes. Every authenticated request checks the account's active state, current Identity security stamp, and an unrevoked, unexpired refresh-token family in PostgreSQL. There is no cache. `sid` identifies that family; changing the Identity security stamp immediately invalidates issued access tokens and their stored refresh family.
- Refresh credentials are 48 random bytes encoded for JSON transport; only SHA-256 hashes are stored. Rotation retains the family's original 14 day absolute expiry. The refresh transaction locks and consumes the old row before issuing its successor. A token reuse or a losing simultaneous refresh revokes the whole family. Clients must single-flight refresh calls and require login again after a collision.
- Refresh credentials are returned and accepted in JSON bodies, never cookies or URLs. Clients should keep them in memory or session storage and never log them. JavaScript-accessible storage carries an XSS theft risk; deploy a frontend with a strict content security policy and avoid persistent local storage.
- Logout revokes the authenticated `sid` family and verifies the supplied refresh token belongs to that family. Logout-all revokes every family for the user. Inactive users fail token validation immediately.

## Authorization and tenant boundaries

- Public registration grants only global `Candidate`. Global roles are `Candidate` and `PlatformAdmin`; organization authority comes from active `Membership` rows. An authenticated candidate can create an organization and receives an `OrganizationAdmin` membership only there. A creator can create at most three organizations.
- Organization routes with an organization ID require `X-Organization-Id` to match the route ID and require active membership. Listing members (`GET /members`) and organization admin mutations require an active admin membership; Recruiters receive 404 for the member listing. Missing or foreign organization access returns 404. No route in M1 gives `PlatformAdmin` implicit tenant bypass.
- Membership role changes and removal lock the organization row and count admins inside the same transaction, preserving at least one active admin under concurrent requests. `OrganizationId` comes from the route/server, not a request body. `IgnoreQueryFilters` is allowed in exactly two classes: `MembershipQueries` (the authenticated user's own memberships before a tenant is selected) and, since M3, `PublicJobQueries` (public job reads and favorites, always `AsNoTracking` with the Published / not expired / active organization predicate); the architecture test allowlist enforces this.
- **Accepted residual risk through M6:** M1 still lets an organization admin add an existing account by email without the invitee's prior consent. The `POST /members` response now returns only the membership ID, role, and submitted email, but an active membership is still created immediately and the account's existence can be inferred. M7 will replace direct addition with an invitation and explicit acceptance before membership becomes active.
- The optional PlatformAdmin bootstrap is accepted only through `Seed:PlatformAdmin:Email` and `Seed:PlatformAdmin:Password` in Development or Testing. Any configured seed is rejected in Production. An existing user is never promoted by rerunning the seed.

## Abuse controls, data, and deployment

- Native ASP.NET Core rate limits are in process memory and assume a single API instance. Login/register: 10 requests per IP per minute; anonymous refresh: 20 per IP per minute; logout/logout-all: 20 per authenticated user per minute (IP fallback), additionally capped at 60 per IP per minute; `/me`: 60 per authenticated user per minute (IP fallback), additionally capped at 120 per IP per minute; organization creation: 5 per IP per hour plus the per-user three-organization cap; membership writes: 30 per IP per minute. Multi-instance deployments need a shared limiter before horizontal scaling.
- Login failures use the same 401 response whether the email exists. Registration returns 409 for duplicates; this deliberate enumeration trade-off is rate limited.
- Refresh and audit rows retain the source IP for now. Retention and minimization remain an M8 decision. Passwords, email addresses, and tokens are not written by application audit events.
- CORS is fail-closed: an empty `Cors:AllowedOrigins` list allows no browser origins. Configure exact origins per environment; do not add wildcards or credentials.
- Configure `AllowedHosts` with explicit host names in Staging and Production. Startup rejects missing, empty, or wildcard (`*`) values outside Development and Testing; the Development configuration alone uses `*`.
- API responses set `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`; all auth responses use `Cache-Control: no-store`. TLS termination and HSTS belong at the production edge. JWT key rotation (`kid` and overlap window) remains future work; replacing the key invalidates all access tokens.
- PostgreSQL backups and restore checks are an operations responsibility and must be configured before production use. Run `dotnet ef database update` as a controlled deployment step; Testing applies migrations automatically for integration tests.

# M2 security notes — candidate profiles

Status: implemented, awaiting independent security review and QA; nothing here is a claim of PASS.

## Threat model (summary)

Assets: candidate personal data (name, phone, location, work history), resumes (documents that often contain more PII than the form fields), and the data-subject workflows (export, deletion). Threats: other candidates reading or changing each other's data (IDOR/BOLA), staff over-reach, hostile uploads (spoofed types, polyglots, zip bombs, XML entity expansion, macros, path traversal), header injection through file names, cached PII, lost updates and limit races, brute-forcing the password gate of export/deletion with a stolen access token, resource exhaustion, and stored XSS in a future frontend.

## Controls implemented

- **Ownership and roles:** every route is `/api/candidates/me/**`, resolved from the token subject only, `Candidate` role required (`PlatformAdmin` → 403). Children and resumes are queried by `(Id, CandidateProfileId)`; foreign, unknown or soft-deleted ids all give the same 404. Candidate data is global, not tenant scoped, and organisation staff gain no access to it. A global query filter hides soft-deleted resumes.
- **Upload:** 5 MB cap (request limit 5 MB + 64 KB, plus a bytes-read check); PDF and DOCX only, by content. PDF: `%PDF-1.`/`%PDF-2.` at offset 0 and `%%EOF` in the last 1024 bytes. DOCX: ≤200 entries, ≤25 MB uncompressed measured by reading the streams (declared sizes are not trusted), compression ratio ≤100:1, no `..`/absolute/backslash entry names, `word/vbaProject.bin` rejected, `word/document.xml` required, the strict non-macro DOCX content type required in `[Content_Types].xml`, parsed with DTD processing prohibited and no resolver. Client content type and extension are ignored. Rejections are generic; exception text from ZIP/XML/IO is never returned or logged.
- **DOCX structure:** the validator parses the ZIP itself instead of trusting `ZipArchive`: single-disk end record only, unique entry names (case-insensitive), no control or bidi characters in names, only Stored/Deflate, no encryption or Zip64, local headers must match the central directory (flags, method, name, and sizes/CRC unless a data descriptor is used), entry ranges must not overlap or reach the central directory, every entry is inflated with a counted stream and its real size and CRC-32 must match the central directory, and `[Content_Types].xml` may not declare any macro-enabled or VBA content type. This reduces parser-differential and zip-bomb risk; it is not malware scanning.
- **Storage:** `IFileStorage` with a local disk implementation. Keys are server-generated GUIDs unrelated to the uploaded name; resolved paths must stay inside the configured root, symbolic links are rejected, and `Storage:Root` must be configured explicitly in every environment except Development and Testing (Production and Staging included) and be outside static-file folders. There is no public URL. Bytes are written only after validation; a failed transaction triggers best-effort cleanup, and deleting a resume removes the binary after commit.
- **Download:** owner only, fixed name `resume-{id}.pdf|docx`, `attachment`, `nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`, `no-store`. `Cache-Control: no-store` applies to all `/api/candidates/**` responses.
- **Concurrency:** profile edits use `ETag`/`If-Match` backed by PostgreSQL `xmin` (428 when missing on an existing profile, 412 when stale). Collection limits, the 5-resume cap and `set-current` run under a `SELECT ... FOR UPDATE` lock of the profile row; unique indexes back the per-user profile, case-insensitive skill/language names, one current resume, and one pending deletion request.
- **Validation:** explicit DTOs (no mass assignment), field length caps, control/bidi character rejection, http/https-only links without user info, date coherence. Errors never echo submitted values. Free text is plain text; **the frontend must escape it** and never render it as raw HTML. The server never fetches submitted URLs (no SSRF surface).
- **Data subject requests:** export and deletion-request require the password, checked with `CheckPasswordSignInAsync(lockoutOnFailure: true)`, so brute force through a stolen token triggers account lockout; failures return a generic 401 and are audited without secrets. The export is an explicit allow-list DTO.
- **Abuse limits:** per-user plus chained per-IP ceilings selected by endpoint policy metadata (see `API_CONTRACTS.md`): upload 10/h (IP 30/h), export 3/h (10/h), deletion 3/day (10/day), download 60/h (180/h), profile and collection writes 120/min (360/min).
- **Audit and logging:** `AuditEvent` rows for resume upload/removal/set-current, export, and deletion request (including failed password attempts). They contain the actor, action and target ids only: no names, phone numbers, content, original file names or passwords.

## Explicit limitations

- **No antivirus or content disarm (CDR).** Validation checks type and structure; it does not prove a file is safe, and the API must not describe files as scanned or safe. In M2 only the uploader can download a file. **A malware scanner with quarantine (or CDR) is a prerequisite before M4 lets recruiters download candidate resumes.**
- **Local storage is for development and single-instance use:** no encryption at rest, no retention policy, no replication. Private object storage, encryption at rest and retention belong to M8/production. Resumes frequently contain data the candidate typed freely (identifiers, address, photo); treat the storage volume as sensitive and include it in backups.
- **Deletion is only recorded.** `POST /deletion-request` creates a `Pending` request scheduled 14 days ahead; it does not delete or anonymise data, remove files or revoke sessions in M2. The destructive execution is scheduled for M8, including the handling of users who are `OrganizationAdmin` or creators of organisations (those foreign keys are `Restrict`). `CandidateProfile` and `ResumeFile` are separate from the `ApplicationUser` account and are the scope of that future erasure.
- **No claim of full LGPD (or GDPR) compliance.** M2 provides access/portability (export), a deletion request workflow and minimisation of collected fields; legal bases, retention schedules, consent records and erasure execution are open items.
- Rate limits remain in process memory (single API instance).

## M3 security notes: jobs

### Anonymous surface (allow-list)

M3 adds the first intentionally anonymous data endpoints: `GET /api/jobs` and `GET /api/jobs/{id}`. The complete allow-list of anonymous code is `AuthController` (register/login/refresh), `PublicJobsController` and the health checks in `Program.cs`; an architecture test (`Anonymous_endpoints_are_allowlisted`) fails if `AllowAnonymous` appears anywhere else, and a runtime test enumerates the real anonymous endpoints from the `EndpointDataSource`. The anonymous job detail route is `GET /api/jobs/{id}` and parses the id inside the rate-limited endpoint, so a malformed id gets the same uniform `404` (with `no-store`) as an unknown job; unknown sub-routes and methods under `/api/jobs` stay under the authenticated fallback policy (`401`). Everything else keeps the authenticated fallback policy. Public responses use an explicit DTO allow-list (no `organizationId`, `createdByUserId`, internal status or user ids), a uniform `404` for anything not public, page and term limits (`pageSize` ≤50, `page × pageSize` ≤1000, term ≤100 characters with `%`, `_`, `\` escaped, ordering only by `publishedAt` or `title`, no salary ordering or salary filtering of hidden salaries), a short command timeout, per-IP rate limits chosen by endpoint metadata, and `Cache-Control: public, max-age=30` only on anonymous `200` responses (`no-store` on every management and favorites route, and on every non-200 or credentialed response under `/api/jobs`, enforced centrally in `Program.cs`). `Vary: Authorization` is appended to any existing `Vary` (CORS adds `Origin`). Because of `max-age=30`, a shared cache can keep serving a job for up to 30 seconds after it is paused, closed or its organization is deactivated. The bare English term "race" is blocked unless it is directly followed by a technical or sports word (`condition(s)`, `car(s)`, `track(s)`, `engineer(s)`, `bike(s)`, `day`, `weekend`), so "race condition" is accepted; this is a deliberate, narrow false-positive exemption, and a discriminatory sentence that happens to use one of those phrases would not be caught (the check stays a heuristic). "racial" and "raça" remain blocked. Job titles, descriptions and requirements are checked against the sensitive-attribute list after Unicode compatibility folding (invisible format characters removed); it remains a heuristic. Per-user limits also consume from the chained per-IP ceiling, so a noisy user can use up the shared IP allowance faster behind a NAT.

### Tenant isolation and the single bypass

`Job`, `JobRequirement` and `JobStatusHistory` are `ITenantEntity`: global query filter and `ValidateTenantWrites` apply. The only code allowed to read jobs outside a tenant is `PublicJobQueries`, the **single new entry in the `IgnoreQueryFilters` allow-list** (next to `MembershipQueries`), enforced by `LayerDependencyTests`. Every query there is `AsNoTracking` and applies the public predicate: `Status == Published`, `ClosesAt` null or in the future, and the organization `IsActive` (joined from `Organizations`). Favorites go through the same class, so a favorited job that stops being public disappears from the response.

### Management authorization

Management routes use declarative policies `OrganizationRouteMember` and `OrganizationRouteAdmin` (`OrganizationRouteHandler`): route `orgId` must equal the tenant resolved from `X-Organization-Id`, the organization must be active and the caller an active member (admin for archive). `OrganizationNotFoundResultHandler` turns any denial into the same `404` Problem Details, so there is no existence or role oracle (a Recruiter archiving gets `404`); unauthenticated callers still receive `401`. Mutations re-check organization and membership inside the row-locked transaction. `PlatformAdmin` has no special access. There is no job delete.

### Sensitive-attribute term list (heuristic)

Job `description` and requirement `text` are checked against a documented list of terms about age, sex/gender, race/colour/ethnicity, marital status, religion, photo/appearance, disability, pregnancy, sexual orientation and nationality/origin, in Portuguese and English (diacritics ignored, word-boundary matching; see `SensitiveAttributeRules`). A match is rejected with `400` without echoing the text. **This is a heuristic, not a guarantee**: it can miss phrasing and can reject legitimate wording, human review remains necessary, and the platform makes no automated decision from it.

### Audit and logs

`AuditEvent` rows for create, edit, publish, pause, resume, close, archive and requirement changes carry actor, organization, action and job id only; job text is never written to logs or audit.

### M3 limitations

- Rate limits are in process memory per API instance and keyed by the connection IP; `ForwardedHeaders` is not configured, so behind a proxy all clients may share one IP until it is set up.
- Public data can be scraped within the rate limits; the API does not try to prevent scraping of published jobs.
- Search uses simple `ILIKE` on title/description/location without a text-search index; the page cap, term cap and command timeout bound the cost, but a dedicated index is future work.
- Account deletion and the `Restrict` foreign keys that reference users (`Job.CreatedByUserId`, `JobStatusHistory.ByUserId`, `JobFavorite.CandidateUserId`) are handled in M8.

## M4 security notes: applications

### Snapshot, consent and visibility

- The application stores an immutable snapshot generated on the server in three parts: **Core** (name, headline, location, cover letter; always visible to the owning organization), **Details** (summary, education, experience, certifications, skills, languages, links) and **Contact** (phone, e-mail). Details are stored only if the candidate sent `shareProfileDetails=true` and the profile was `VisibleToApplied` at that moment (a `Private` profile gets `400`); Contact only with `shareContactInfo=true`. The consent and its text version (`m4-consent-v1`) are recorded with the application.
- The visibility rule is applied **at read time**: Details and contact are hidden from the recruiter when the application is `Withdrawn` or the profile later becomes `Private`. The stored history is not rewritten, and the global profile is never read "live" to fill content; only its `Visibility` flag is consulted.
- Recruiter responses never contain `CandidateUserId`; the identifier is `applicationId`.
- `ApplicationEvent` is append-only: the `DbContext` rejects updates and deletes. The event's `ByUserId` is never returned.

### Authorization and data access

- `CandidateApplicationQueries` is the new entry in the `IgnoreQueryFilters` allowlist (with `MembershipQueries` and `PublicJobQueries`; `LayerDependencyTests` enforces it). It exists because a candidate's own applications live in many organizations and cannot be read through a single tenant filter; every candidate query is filtered by `CandidateUserId == sub`, and the retained resume lookup is tied to one application that the tenant filter has already scoped. Recruiter reads use the normal tenant filter.
- Lock order for applying is advisory(user) → Job (`FOR SHARE`) → ResumeFile (`FOR SHARE`) → Application. Applying first takes a transaction-scoped `pg_advisory_xact_lock` derived from the candidate id (two deterministic int32 keys), which serializes that candidate's applies so the 30-per-day cap cannot be exceeded by simultaneous requests to different jobs. It is deliberately NOT a row lock on `AspNetUsers`: that would deadlock with job transitions (foreign keys take `FOR KEY SHARE` on the user row) and would block refresh/logout. Favorites use the same mechanism with another scope. The resume read is `FOR SHARE` and deleting a resume takes `FOR UPDATE` on it, re-checks retention under that lock, and only then removes the binary after commit; so a resume referenced by an application being created is never purged. An exact replay of the caller's own `Idempotency-Key` is resolved before the job must be open (it only reads and returns the caller's own application, so a retry after a timeout still works after the job closed). Withdrawing locks only the application row, so no cycle is possible. The unique index `(JobId, CandidateUserId)` decides races.
- An active membership in the job's organization (any role) blocks applying (`409 self_application`), checked in the same transaction.
- Applying requires an open job, a profile with a name and a current resume that is not `Infected`. Limit of 30 applications per candidate per 24 hours.

### Malware scanning of resumes

- `IMalwareScanner` (Application layer) with a ClamAV adapter that speaks `INSTREAM` over TCP. The host and port come **only** from configuration (`Scanner:Mode`, `Scanner:ClamAv:Host`, `Scanner:ClamAv:Port`), never from user input; timeout 10 s; size limited to the upload limit.
- States: `Pending → Clean | Infected | Error` (up to 3 attempts, `Error` is treated as not clean) and `Skipped`. A background service scans `Pending` files; `Infected` files are quarantined (nobody can download them, they are no longer the current resume and cannot be used to apply). The scan records the SHA-256 of the scanned bytes and the recruiter download re-checks the served bytes against it.
- **Environment policy (fail closed):** `Scanner:Mode=Skipped` is allowed only in Development and Testing. Any other environment (Production, Staging, any unknown name) must configure `Scanner:Mode=ClamAv` with a valid `Scanner:ClamAv:Host`/`Port`; otherwise the application refuses to start with a clear message. Recruiters download only `Clean` files (or `Skipped` in Development/Testing), and a file without a recorded scanned hash is refused. The ClamAV adapter accepts only the exact reply `stream: OK` (NUL terminated) as clean; any other, empty, truncated, oversized or timed-out reply is `Error`, never `Clean`. Failed scans are retried with backoff and the pending queue has a partial index.
- ClamAV reduces risk; it does not prove that a file is safe. An optional `clamav` service is available in `docker-compose.yml` under the `scan` profile (bound to `127.0.0.1:3310`); it is not required by the tests, which use a fake scanner and a fake TCP server.

### Retention

- `RetainUntil` is NULL (retained) while the job is open (Published or Paused) and is set to the date the job was closed or archived + `Retention:ApplicationMonths` (default 12) only on that transition. A resume referenced by an application is never physically deleted: the candidate's `DELETE` only sets `DeletedAt` and the binary stays while an application references it inside the retention period. Physical purge and snapshot anonymisation happen in M8. This is not a claim of full LGPD compliance.

### Decisions and limitations

- No ranking, score or automated decision; a cover letter and any free text are plain text, shown as sent, and the frontend must escape them. Human review of free text remains necessary.
- No application content, cover letter, snapshot or file name goes to logs, audit rows or error messages; `AuditEvent` holds actor, organization, action and ids.
- Limitations: rate limits are in process memory per instance; the scan queue is the database state (no persistent queue with sophisticated retry/backoff); account deletion and the `Restrict` foreign keys that reference users are handled in M8.

## M5 security notes: recruitment pipeline

### Authorization and data access
- Every pipeline route uses the declarative organization policies; the tenant comes from `X-Organization-Id` (validated by the tenant middleware) and every query goes through the normal tenant filter. Resolution is always organization → job → application → child with `(child.Id == id && child.ApplicationId == application.Id && application.JobId == jobId)`; mixed ids, other organizations, stages of another job, an inactive organization and Recruiter on Admin-only routes (`hire`, `reopen`, `PUT stages/order` is job-scoped) all answer the same `404`. No PlatformAdmin shortcut. The actor's membership (and Admin role where required) and the organization status are **re-checked inside the transaction**.
- Candidate reads still go only through `CandidateApplicationQueries` with an explicit projection (never an entity): external status `Active`/`Withdrawn`/`Hired`/`Closed`, visible stage names only, timeline limited to visible destinations. The `IgnoreQueryFilters` allowlist is unchanged.
- `RevealTo` stays the single decision point for Details and contact in every recruiter response, now including the Kanban: `Active` and `Hired` show them (with consent and a `VisibleToApplied` profile), `Rejected` and `Withdrawn` hide them.

### Lock order and concurrency
- **Global order: advisory(user) → Job → Application → ResumeFile.** Move, reject, hire and reopen take `Job FOR SHARE` then `Application FOR UPDATE`; evaluations and notes take `Job FOR SHARE` then `Application FOR SHARE`; stage configuration takes `Job FOR UPDATE`; applying keeps `advisory(user) → Job FOR SHARE → ResumeFile FOR SHARE → Application insert`. **`AspNetUsers` is never locked `FOR UPDATE`** outside `AuthService` (deadlock with the `FOR KEY SHARE` taken by foreign keys such as `ByUserId`). The candidate's withdrawal locks only the application row, so no cycle exists.
- Concurrent moves of the same application with the same `If-Match`: one wins, the other gets `412`/`409`. Moving versus stage configuration serializes on the job lock. Duplicate concurrent evaluations: the unique `(ApplicationId, StageId, EvaluatorUserId)` index gives one `201` and one `409`, never `500`.
- Stage reordering updates `Order` in two phases inside one transaction because of the unique `(JobId, Order)` index; stage names are unique per job case-insensitively (index on `lower("Name")`); `Application`, `Offer` and `Hired` are each unique per job through partial unique indexes.

### History, privacy and audit
- `ApplicationMovement` (rich: reason code, internal note, actor, from/to stage and status) and `ApplicationEvent` (candidate-safe: type, time, destination stage; no note, no reason) are **append-only**: the `DbContext` throws on any update or delete of either. Each transition writes both in the same transaction as the state change.
- Audit events carry only ids and action codes (`application.stage_changed`, `application.rejected`, `application.hired`, `application.reopened`, evaluation and note actions); never a note, comment, evaluation text or `Note` of a movement. Logs and error bodies follow the same rule.
- Notes, evaluations and `ApplicationMovement.Note` are free text written by people: they are plain text (the frontend escapes), limited in size and stripped of control and bidi characters, and there is **no automatic sensitive-attribute heuristic** on them; the rejection reason is a closed list. They are never visible to the candidate.
- **No ranking and no automated decision:** nothing is ordered, scored, rejected or moved automatically; the Kanban sorts only by application date or stage-entry date; recommendation counts are shown under the anti-anchoring rule and are never an aggregate. Human review is mandatory.

### Fixes to M4 behavior
- `JobApplication.Withdraw` now applies only to `Active` applications (`Rejected` and `Hired` are `409 not_withdrawable`); the public `CanShowContact` was removed so that `RevealTo` is the only way to decide what a recruiter sees.

### M5 limitations
- Rate limiting is in memory and per instance (like M1-M4); there are no notifications until M7; the content of notes, evaluations and `ApplicationMovement.Note` is not purged or anonymized until M8 (deletion requests recorded in M2 do not touch it yet); the Kanban runs a constant number of queries per request (stages, one aggregated count query and at most one card query per stage, so at most 14), not one per card; the sensitive-term heuristic is not applied to human-written feedback text.



## M6 security notes: assessments

### Candidate without a tenant (the 4th `IgnoreQueryFilters` entry)
- A candidate has no tenant, so every candidate read, lock and write of assessment data lives in **one** class, `CandidateAssessmentQueries` (allowlist now: `MembershipQueries`, `PublicJobQueries`, `CandidateApplicationQueries`, `CandidateAssessmentQueries`; enforced by `LayerDependencyTests`). Every query goes `Assignment -> Application.CandidateUserId == sub`, returns a record projection (never an entity) and never trusts an organization id from the client: the `OrganizationId` of every write is copied from the locked application (`tenant.OrganizationId = application.OrganizationId`). Candidate routes ignore `X-Organization-Id`.
- The background expiry (`AssessmentExpiryService`, every minute, not registered in `Testing`) is a method of the same class: one `UPDATE ... WHERE (state and due date) ... FOR UPDATE SKIP LOCKED`, so a concurrent submit always wins and `Expired` can never overwrite `Submitted`. It is also run lazily on candidate reads.

### Lock order
- **Global order is now: advisory(user) -> Job -> Application -> Questionnaire -> Version -> Assignment.** `AspNetUsers` is never locked. Candidate start/draft/submit: advisory(user) -> Job FOR SHARE -> Application FOR UPDATE -> Assignment FOR UPDATE. Assign: Job FOR SHARE -> Application FOR UPDATE -> Questionnaire FOR SHARE -> Version FOR SHARE -> insert. Cancel: Job -> Application -> Assignment. Publish/retire/replace/discard a version: Questionnaire FOR SHARE -> Version FOR UPDATE; creating a Draft: Questionnaire FOR UPDATE (contiguous numbers). `Reject`/`Hire` (inside `PipelineService`) and `Withdraw` call `AssessmentLifecycle.CancelOpenAssignmentsAsync` after the Application lock, as a state-conditioned `UPDATE` (only `Pending`/`InProgress` rows). Withdraw takes no Job lock (as in M4); it only takes the Application lock first, so there is no cycle.
- Races covered by tests: duplicate concurrent assignment (one `201`, the rest `409`), duplicate concurrent submit with different keys (one `200`, the rest `409`, one result row, one set of answers), expiry versus submit.

### Data model guarantees
- Every foreign key is `Restrict`. Composite foreign keys keep data inside its parent: option -> question `(QuestionId, VersionId)`, answer -> question `(QuestionId, VersionId)`, chosen option -> answer `(AnswerId, QuestionId)` and -> option `(OptionId, QuestionId)`, so an option of another question cannot be stored. Partial unique indexes: one Draft per questionnaire, one active assignment per `(application, version)`. Unique `(VersionId, Order)`, `(QuestionId, Order)`, `(AssignmentId, QuestionId)`, `(QuestionnaireId, Number)`, and `lower(Title)` per organization among non-archived questionnaires (functional index created in the migration SQL).
- Immutability in `ApplicationDbContext.EnsureAssessmentImmutability`: `Question`, `QuestionOption`, `AssessmentAnswer`, `AssessmentAnswerOption` and `AssessmentResult` can never be updated or deleted through the change tracker; a Draft's content and a candidate's draft answers are replaced with set-based statements under the version/assignment lock; a Published version is frozen except for the single transition to `Retired`; only a Draft can be deleted.

### Privacy and leakage
- The candidate DTOs have no field for the answer key, points, score, organization id or version id; before the start there are no questions at all. The recruiter reads answers/score only in `GET .../assessments/{id}` under the `RevealTo` matrix and the anti-anchoring rule (see `DOMAIN_RULES.md` M6). A member who is taking a version themself cannot read or clone it.
- Audit rows hold actor, organization, action and ids only (`assessment.questionnaire.created`, `assessment.version.created|updated|discarded|published|retired`, `assessment.questionnaire.archived`, `assessment.assigned|started|submitted|cancelled`, `assessment.answers.read`); prompts, options, answers, notes and scores are never written to audit, logs or error bodies. There is no proctoring and no IP or user-agent in the answer rows.

### M6 limitations
- Rate limits are in process memory per instance (like M1-M5). The candidate list also runs a bounded, state-conditioned expiry pass (50 rows) on every call. Answers, results and drafts are not purged or anonymized until M8 (the draft is deleted on expiry/cancellation only); the notice text shown to the candidate belongs to the frontend (only its version is stored). Multi-instance expiry is safe (`SKIP LOCKED`) but unmeasured. The sensitive-attribute check on prompts is a heuristic; a human must still review questionnaires. No notifications until M7: a candidate only learns about an assignment by listing.
