# M11 Production Security Smoke Test

`scripts/smoke/smoke.sh` executes low-volume HTTP checks for scenarios S1–S13 in `docs/M11_FINAL_GATE.md` section 2. It sends requests only to the origin passed as its single argument and writes a Markdown report with a `PASS`, `FAIL`, or `NOT RUN` result plus concise evidence for every scenario.

## Run against an owned local Staging API

For a self-contained local run against the prebuilt API in strict `ASPNETCORE_ENVIRONMENT=Staging` mode (without building or testing the `.NET` solution), use:

```bash
SMOKE_REPORT=/tmp/talentflow-smoke-local.md \
  ./scripts/smoke/run-local.sh
```

`scripts/smoke/run-local.sh` reuses the ephemeral `db-e2e` (PostgreSQL 17 on `tmpfs`), `mailpit`, and optional cached `clamav` lifecycle from `docker-compose.yml` / `scripts/e2e/run.sh`:

1. Generates fresh cryptographic runtime keys (`Jwt:SigningKey`, `Storage:Encryption:Key`, SMTP credentials, Postgres password).
2. Applies migrations via `dotnet ef migrations script --idempotent --no-build` + `psql`.
3. Starts the prebuilt `src/TalentFlow.Api/bin/Debug/net10.0/TalentFlow.Api.dll` strictly in `Staging` (`Proxy:Mode=Direct`, explicit `AllowedHosts=127.0.0.1;localhost`, empty `Cors:AllowedOrigins`, `Email:Provider=Smtp` with `StartTls=true` and `https://` `PublicBaseUrl`, `Scanner:Mode=ClamAv`, private temporary `Storage:Root`, and no `Seed:PlatformAdmin`).
4. Seeds minimal disposable fixtures through the real Staging API: 5 accounts, 2 organizations (`Org A` and `Org B`), 1 published job, 1 draft job, 1 second-tenant job + stage, 1 candidate profile, 1 clean PDF resume (scanned by ClamAV when running), and 1 application.
5. Optionally serves the prebuilt static SPA (`web/dist/talentflow-web/browser`) on loopback HTTP for static-only S12 bundle checks.
6. Runs `scripts/smoke/smoke.sh` and removes all ephemeral containers, networks, keys, and temp files on exit.

> **Local Staging SMTP note:** `Staging` intentionally enforces `Email:Smtp:StartTls=true` with OS-trusted TLS CA validation (`SmtpClient.EnableSsl=true`). Because local Mailpit does not present an OS-trusted CA certificate, `run-local.sh` confirms only its 5 disposable fixture accounts (and grants the disposable `Recruiter` membership on Org A) inside the ephemeral `db-e2e` container. In S3, registration, unconfirmed-login rejection, login, refresh rotation, replay family revocation, `logout`, and `logout-all` all execute against the real Staging API, while S3 stays honestly `NOT RUN` until real STARTTLS confirmation e-mail delivery is verified against an external/trusted-CA SMTP server.

To run `scripts/smoke/smoke.sh` directly against an already-started owned Staging API (local or deployed HTTPS):

```bash
scripts/smoke/smoke.sh http://127.0.0.1:5036
```

The script also accepts an owned Staging HTTPS origin after deployment:

```bash
SMOKE_REPORT=/tmp/talentflow-staging-smoke.md \
  scripts/smoke/smoke.sh https://staging.example.test
```

Never point it at an unrelated service. S10 sends at most eleven invalid login requests to the disposable endpoint and stops on the first `429`. No passwords, bearer tokens, response bodies, or uploaded files are written to the report.

## Scenario fixtures and honest coverage

- **S1, S8, S10, S11**: run without account fixtures and produce `PASS`/`FAIL`.
- **S2**: validates public auth routes, `/api/jobs`, unknown subroute (`401`/`404`), `/health/live`, and requires `SMOKE_PUBLISHED_JOB_ID` + `SMOKE_DRAFT_JOB_ID` to `PASS`.
- **S3**: exercises registration (`201`), unconfirmed login (`401`), valid login (`200`), refresh rotation + replay family revocation (`401/401`), fresh-family `logout` (`204`, immediate `/api/auth/me` `401` and refresh `401`), and `logout-all` (`204`, refresh `401`). Produces `PASS` only when `SMOKE_MAILPIT_URL` also confirms `#token=` via real e-mail; with `SMOKE_S3_EMAIL`/`SMOKE_S3_PASSWORD` (no trusted-CA STARTTLS mail delivery), reports `FAIL` on any auth defect or `NOT RUN` noting real STARTTLS e-mail confirmation remains external.
- **S4**: checks Recruiter `404` on admin-only routes (`archive`, `members`, `invitations`, `audit-events`) with positive control `GET /jobs` (`200`), Candidate `404`/`403` on org routes, and Admin positive control `GET /members` (`200`), noting `PlatformAdmin` seeding is forbidden in Staging.
- **S5**: checks cross-tenant Org B → Org A denials (`404` across `jobs`, `members`, `analytics`, `audit-events`, job detail, application detail, with both Org B and mismatched Org A headers, plus Org B positive control `200`) and cross-user Candidate B → Candidate A denials (`404` on resume download/delete and application).
- **S6**: checks cross-org `jobId` (`404`), missing/stale `If-Match` (`428`/`412`), member self-application (`409`), and cross-job `stageId` move (`404`).
- **S7**: checks `400`, `404`, `405` (`DELETE /api/jobs`), `412`, and `413` (`BodyLimit`), verifying `application/problem+json`, zero sensitive patterns, and absence of `traceId` in Staging.
- **S9**: validates `nosniff`, `no-referrer`, strict API CSP (`default-src 'none'; frame-ancestors 'none'`), `no-store`, and rejection of forged `X-Forwarded-Host` / `X-Forwarded-Proto` / `X-Forwarded-For` under `Proxy:Mode=Direct` (no HSTS emitted over HTTP). Stays `NOT RUN` on local HTTP because real HTTPS HSTS, `ReverseProxy` CIDR trust, and static SPA CSP host require a deployed reverse proxy.
- **S12**: fetches `index.html` and all referenced JS bundles from `SMOKE_WEB_URL`, verifies `<meta name="referrer" content="no-referrer">`, and scans for internal endpoints, secret config keys, web-storage token persistence, and `bypassSecurityTrust*`. Reports `FAIL` on any hit, or `NOT RUN` noting live browser storage and console CSP checks require browser automation.
- **S13**: tests invalid file (`400`), oversize >5 MB (`413`), clean PDF upload (`201`), cross-user download (`404`), and—when a real ClamAV daemon is available (`SMOKE_CLAMAV_READY=1`)—waits for real ClamAV `Clean` scanning, checks owner and recruiter download headers (`Content-Disposition: attachment`, `nosniff`, `CSP: sandbox`, `no-store`) and cross-tenant `404`, and uploads a runtime-assembled EICAR-in-DOCX verifying real ClamAV marks it `Infected` and quarantines owner download (`404`). Without ClamAV, reports `NOT RUN` (or `FAIL` on any executed check).

Optional variables:

| Variable | Use |
|---|---|
| `SMOKE_REPORT` | Report output path; default is a timestamped file under `/tmp`. |
| `SMOKE_ADMIN_TOKEN`, `SMOKE_RECRUITER_TOKEN`, `SMOKE_CANDIDATE_TOKEN`, `SMOKE_CANDIDATE_B_TOKEN` | Disposable bearer tokens for S4–S7 and S13. |
| `SMOKE_ORG_ID`, `SMOKE_JOB_ID`, `SMOKE_OTHER_JOB_ID`, `SMOKE_OTHER_STAGE_ID` | Disposable organization, job, and cross-job stage IDs for S4–S7 and S13. |
| `SMOKE_ORG_A_ID`, `SMOKE_ORG_B_ID`, `SMOKE_ORG_B_TOKEN` | Cross-tenant S5/S13 fixtures. |
| `SMOKE_PUBLISHED_JOB_ID`, `SMOKE_DRAFT_JOB_ID` | Published/draft job fixtures for S2, S6, S7. |
| `SMOKE_RESUME_ID`, `SMOKE_APPLICATION_ID`, `SMOKE_APPLICATION_ETAG` | Candidate resume/application fixtures for S5, S6, S13. |
| `SMOKE_MAILPIT_URL` | Mailpit HTTP API for full S3 confirmation-e-mail extraction (requires trusted STARTTLS SMTP in Staging). |
| `SMOKE_S3_EMAIL`, `SMOKE_S3_PASSWORD` | Disposable confirmed account for S3 auth/refresh/replay/logout/logout-all checks when local Mailpit lacks trusted STARTTLS. |
| `SMOKE_CLAMAV_READY` | Set to `1` when a real ClamAV daemon is healthy on `Scanner:ClamAv:Host:Port` to run full S13 Clean + EICAR quarantine checks. |
| `SMOKE_WEB_URL` | SPA origin for static HTML + JS bundle inspection in S12. |

The report is evidence for this run and is not a production release approval. External mail delivery, deployed proxy/CSP configuration, browser storage, object storage/KMS, and shared/distributed rate limiting remain separate checks as described in `docs/M11_FINAL_GATE.md` and `docs/OPERATIONS_M9.md`.
