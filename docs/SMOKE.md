# M11 Production Security Smoke Test

`scripts/smoke/smoke.sh` executes low-volume HTTP checks for scenarios S1–S13 in `docs/M11_FINAL_GATE.md` section 2. It sends requests only to the origin passed as its single argument and writes a Markdown report with a `PASS`, `FAIL`, or `NOT RUN` result plus concise evidence for every scenario.

## Run against an owned local Staging API

For a self-contained local run against the prebuilt API in strict `ASPNETCORE_ENVIRONMENT=Staging` mode (without building or testing the `.NET` solution), use:

```bash
SMOKE_REPORT=/tmp/talentflow-smoke-local.md \
  ./scripts/smoke/run-local.sh
```

`scripts/smoke/run-local.sh` reuses the ephemeral `db-e2e` (PostgreSQL 17 on `tmpfs`) and `mailpit` lifecycle from `scripts/e2e/run.sh`, generates fresh cryptographic runtime keys (`Jwt:SigningKey`, `Storage:Encryption:Key`, SMTP credentials, Postgres password), applies migrations via `dotnet ef migrations script --idempotent --no-build` + `psql`, starts the prebuilt `src/TalentFlow.Api/bin/Debug/net10.0/TalentFlow.Api.dll` in `Staging` (`Proxy:Mode=Direct`, explicit `AllowedHosts=127.0.0.1;localhost`, empty `Cors:AllowedOrigins`, `Email:Provider=Smtp` with `StartTls=true` and `https://` `PublicBaseUrl`, `Scanner:Mode=ClamAv`, private temporary `Storage:Root`, and no `Seed:PlatformAdmin`), seeds minimal disposable fixtures (4 accounts, 2 organizations, 1 published job, 1 draft job, 1 second-tenant job), executes `scripts/smoke/smoke.sh`, and removes all ephemeral containers, networks, keys, and temp files on exit.

> **Local Staging SMTP note:** `Staging` intentionally enforces `Email:Smtp:StartTls=true` with OS-trusted TLS CA validation (`SmtpClient.EnableSsl=true`). Because local Mailpit does not present an OS-trusted CA certificate, `run-local.sh` confirms only its 4 disposable fixture users (and grants the disposable `Recruiter` membership on Org A) inside the ephemeral `db-e2e` container so S2/S4/S5/S6 can run against real Staging endpoints, while keeping S3 honest as `NOT RUN` (external/STARTTLS SMTP validation remains separate).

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

S1, S8, S10, and S11 run without account fixtures. S2 also checks the anonymous auth routes, but requires published and draft job IDs to pass the complete public-jobs scenario. S3 creates a uniquely named disposable account, extracts its confirmation token from Mailpit, and checks invalid login, refresh-token reuse revocation, logout, and logout-all. It requires `SMOKE_MAILPIT_URL`; use an isolated Staging database so this disposable account is discarded with the environment. S4–S6 require disposable account/organization/job identifiers through the `SMOKE_*` variables checked by each scenario. Missing prerequisites produce `NOT RUN`, rather than an inferred pass. Partial role/resource checks remain `NOT RUN` and state exactly which assertions ran. S7 checks representative 400/404/wrong-method errors and marks the scenario `NOT RUN` until 412/413/controlled-exception cases are exercised. S9 marks `NOT RUN` because the API-only HTTP check cannot cover trusted reverse-proxy behavior or the static SPA CSP host. S12 checks the optional SPA root for obvious internal endpoint strings but reports `NOT RUN` for browser storage and CSP-console checks. S13 reports `NOT RUN` until disposable confirmed candidate/recruiter fixtures and a real clean scanner/upload lifecycle are available; it never sends EICAR implicitly.

Optional variables:

| Variable | Use |
|---|---|
| `SMOKE_REPORT` | Report output path; default is a timestamped file under `/tmp`. |
| `SMOKE_RECRUITER_TOKEN`, `SMOKE_CANDIDATE_TOKEN` | Disposable bearer tokens for S4/S6. |
| `SMOKE_ORG_ID`, `SMOKE_JOB_ID`, `SMOKE_OTHER_JOB_ID` | IDs for disposable organization/job fixtures. |
| `SMOKE_ORG_A_ID`, `SMOKE_ORG_B_ID`, `SMOKE_ORG_B_TOKEN` | Cross-tenant S5 fixtures. |
| `SMOKE_MAILPIT_URL` | Mailpit HTTP API for S3 confirmation-message extraction. The script generates the account/password itself and does not print them. |
| `SMOKE_WEB_URL` | SPA origin for the limited S12 static-root check. |
| `SMOKE_PUBLISHED_JOB_ID`, `SMOKE_DRAFT_JOB_ID` | Public published/draft job fixtures required for S2 to pass. |

The report is evidence for this run and is not a production release approval. External mail delivery, deployed proxy/CSP configuration, browser storage, object storage/KMS, and shared/distributed rate limiting remain separate checks as described in `docs/M11_FINAL_GATE.md` and `docs/OPERATIONS_M9.md`.
