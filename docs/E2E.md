# TalentFlow browser E2E

These Playwright tests run the real Angular SPA, the prebuilt .NET API, a disposable PostgreSQL 17 database and Mailpit. Backend requests are not mocked. The suite covers anonymous authorization/404 behavior, account registration and SMTP confirmation, profile/resume creation and application, recruiter job creation/publication, Kanban access and moving an application, plus basic labels and landmarks.

## Prerequisites

- Docker Engine with Compose v2 and permission to bind loopback ports `55432`, `1025`, and `8025`.
- .NET 10 SDK and EF CLI installed. The existing API binary must already exist at `src/TalentFlow.Api/bin/Debug/net10.0/TalentFlow.Api.dll`; the runner does not build or test the .NET solution.
- Node/npm dependencies installed for the same platform that will run Angular/Playwright. In the WSL + Windows .NET setup, run `npm ci` in a Windows terminal from `web/` so Windows Node has its native optional packages.
- Chromium installed for Playwright with the same Node platform: `npx playwright install chromium` from `web/` (Windows terminal for WSL + Windows .NET).
- Ports `4200` and `5026` free.

## Run

From the repository root:

```bash
./scripts/e2e/run.sh
```

The script generates disposable credentials and keys at runtime. EF Core produces an idempotent SQL script with `dotnet ef migrations script --idempotent --no-build`; the runner strips the Windows UTF-8 BOM/CRLF, copies the SQL into `db-e2e` with `docker.exe cp`, and applies it there with `psql -v ON_ERROR_STOP=1`. It then starts the prebuilt API with `dotnet run --no-build` in Development and Angular/Playwright with Windows Node when `dotnet` is Windows .NET. This keeps the API, the published Postgres port and the browser on the Windows loopback, avoiding WSL-to-Windows firewall routing. Development explicitly enables confirmation mail, SMTP to Mailpit, the local CORS origin, temporary private storage and `Scanner:Mode=Skipped`. No .NET build or test command is run. On Linux, the runner uses the native `dotnet`, `node` and `npm` commands.

Compose starts only `db-e2e` and the existing `mailpit` service. `db-e2e` uses `postgres:17-alpine`, a separate Docker network, a loopback-only port mapping and a tmpfs `PGDATA`; it has no persistent volume. The default `db` service and its `pgdata` volume are not selected or modified. A pre-existing `db-e2e` container, E2E network or process already bound to the API, web or E2E database port makes the runner abort rather than reuse it.

An EXIT/INT/TERM trap terminates both server process groups, removes the `db-e2e` container and its isolated network (destroying its tmpfs data), stops Mailpit if this run started it, and removes temporary storage, keys, credentials, traces and logs. A Mailpit instance that was already running before the command is left running. On a failed run, the script prints the final API and Angular log lines before removing the temporary directory.

## CI

The `e2e` job in `.github/workflows/ci.yml` runs the same `scripts/e2e/run.sh` on `ubuntu-latest` with native Linux tooling: it builds the API in Debug (`dotnet build src/TalentFlow.Api -c Debug`, which produces the `bin/Debug/net10.0` output the runner expects), installs `dotnet-ef`, runs `npm ci` and `npx playwright install --with-deps chromium`, then invokes the script. The script uses `docker` when `docker.exe` is absent and sets `COMPOSE_PROJECT_NAME=talentflow` so the E2E network name does not depend on the checkout directory. `E2E_OUTPUT_DIR` makes Playwright write traces/screenshots outside the runner's temporary directory; the job uploads them as the `playwright-results` artifact (7 days) only when it fails. The job has only `contents: read`.

Use `cd web && npm run e2e` only when API, Angular and Mailpit are already running with the same environment variables. The supported clean lifecycle, migrations and teardown are provided by `scripts/e2e/run.sh`.

## Confirmation link contract

The API sends confirmation links as `/confirm-email#token=...` (`EmailConfirmationService.Path`). The Angular route accepts that path and preserves the token in the fragment; Playwright follows the link read from the actual Mailpit message, confirms the page, and verifies that login succeeds afterward.

The runner creates the disposable organization through the real API setup using a runtime-seeded OrganizationAdmin. The recruiter then creates and publishes the job through the Angular UI.
