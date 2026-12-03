#!/usr/bin/env bash
set -Eeuo pipefail
set -m
umask 077

# Local Staging runner for scripts/smoke/smoke.sh (M11-SMOKE-RUN / M11-SMOKE-2).
# Reuses the isolated ephemeral db-e2e + Mailpit (+ optional ClamAV) lifecycle from scripts/e2e/run.sh,
# starts the prebuilt API strictly in ASPNETCORE_ENVIRONMENT=Staging (no .NET build/test),
# seeds minimal disposable fixtures through the real API, optionally serves the prebuilt static SPA
# bundle for static-only S12 checks, executes smoke.sh, and tears down all ephemeral resources.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
RUN_ID="$(python3 -c 'import secrets; print(secrets.token_hex(6))')"
TMP_DIR="$(mktemp -d "$ROOT_DIR/.smoke-run-${RUN_ID}.XXXXXX")"
SMOKE_API_PORT="${SMOKE_API_PORT:-5036}"
SMOKE_WEB_PORT="${SMOKE_WEB_PORT:-4299}"
SMOKE_BASE_URL="http://127.0.0.1:${SMOKE_API_PORT}"
SMOKE_REPORT_OUT="${SMOKE_REPORT:-${TMPDIR:-/tmp}/talentflow-smoke-local-$(date -u +%Y%m%dT%H%M%SZ).md}"

to_windows_path() {
  python3 - "$1" <<'PY'
import re, sys
m = re.match(r'^/mnt/([a-zA-Z])/(.*)$', sys.argv[1])
if not m:
    raise SystemExit('Smoke local runner: Windows tools require files under /mnt/<drive>')
print(m.group(1).upper() + ':\\' + m.group(2).replace('/', '\\'))
PY
}

DOTNET_COMMAND="${DOTNET_COMMAND:-dotnet}"
if [[ -z "${DOCKER_COMMAND:-}" ]]; then
  if command -v docker.exe >/dev/null 2>&1; then DOCKER_COMMAND=docker.exe; else DOCKER_COMMAND=docker; fi
fi
export COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-talentflow}"

API_PID=""
WEB_PID=""
DB_STARTED=0
MAILPIT_STARTED=0
CLAMAV_STARTED=0
E2E_NETWORK_STARTED=0
API_LOG="$TMP_DIR/api.log"
WEB_LOG="$TMP_DIR/web.log"
DB_CONTAINER=""

RUN_SECRETS="$(python3 - <<'PY'
import base64, secrets
print(' '.join((
    secrets.token_hex(32),                                # E2E_POSTGRES_PASSWORD
    secrets.token_hex(48),                                # SMOKE_JWT_SIGNING_KEY (96 bytes, high variety)
    base64.b64encode(secrets.token_bytes(32)).decode(),   # SMOKE_STORAGE_KEY (256-bit AES-GCM)
    'smoke-' + secrets.token_hex(6),                      # SMOKE_STORAGE_KEY_ID
    'smoke-smtp-' + secrets.token_hex(4),                 # SMOKE_SMTP_USER
    secrets.token_urlsafe(24),                            # SMOKE_SMTP_PASS
)))
PY
)"
read -r E2E_POSTGRES_PASSWORD SMOKE_JWT_SIGNING_KEY SMOKE_STORAGE_KEY SMOKE_STORAGE_KEY_ID SMOKE_SMTP_USER SMOKE_SMTP_PASS <<<"$RUN_SECRETS"
unset RUN_SECRETS

DB_CONNECTION="Host=127.0.0.1;Port=55432;Database=talentflow_e2e;Username=talentflow_e2e;Password=${E2E_POSTGRES_PASSWORD};Include Error Detail=false"
export E2E_POSTGRES_PASSWORD
export POSTGRES_PASSWORD="${POSTGRES_PASSWORD:-smoke-compose-parse-${RUN_ID}}"

compose() { "$DOCKER_COMMAND" compose --profile e2e --profile mail --profile scan "$@" </dev/null; }
fail() { printf 'Smoke local runner: %s\n' "$*" >&2; exit 1; }
port_open() { ( : > "/dev/tcp/127.0.0.1/$1" ) >/dev/null 2>&1; }

stop_process_group() {
  local pid="$1"
  [[ -n "$pid" ]] || return 0
  if kill -0 "$pid" 2>/dev/null; then
    kill -TERM -- "-$pid" 2>/dev/null || kill -TERM "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
}

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  stop_process_group "$WEB_PID"
  stop_process_group "$API_PID"
  if (( DB_STARTED )); then compose rm --stop --force db-e2e >/dev/null 2>&1 || true; fi
  if (( E2E_NETWORK_STARTED )); then "$DOCKER_COMMAND" network rm talentflow_e2e-database </dev/null >/dev/null 2>&1 || true; fi
  if (( MAILPIT_STARTED )); then compose stop mailpit >/dev/null 2>&1 || true; fi
  if (( CLAMAV_STARTED )); then compose stop clamav >/dev/null 2>&1 || true; fi
  if (( status != 0 )); then
    printf '\n--- Smoke Staging API log (last 80 lines) ---\n' >&2
    tail -n 80 "$API_LOG" 2>/dev/null || true
  fi
  rm -rf -- "$TMP_DIR"
  exit "$status"
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

for command in "$DOCKER_COMMAND" "$DOTNET_COMMAND" python3 curl sed grep; do
  command -v "$command" >/dev/null 2>&1 || fail "required executable not found: $command"
done

DOTNET_INFO="$("$DOTNET_COMMAND" --info </dev/null 2>&1)" || fail "dotnet --info failed"
WINDOWS_DOTNET=0
if printf '%s\n' "$DOTNET_INFO" | grep -E 'OS Name:[[:space:]]+Windows' >/dev/null; then WINDOWS_DOTNET=1; fi

API_PROJECT_LINUX="$ROOT_DIR/src/TalentFlow.Api/TalentFlow.Api.csproj"
INFRASTRUCTURE_PROJECT_LINUX="$ROOT_DIR/src/TalentFlow.Infrastructure/TalentFlow.Infrastructure.csproj"
if (( WINDOWS_DOTNET )); then
  API_PROJECT="$(to_windows_path "$API_PROJECT_LINUX")"
  INFRASTRUCTURE_PROJECT="$(to_windows_path "$INFRASTRUCTURE_PROJECT_LINUX")"
  STORAGE_ROOT="$(to_windows_path "$TMP_DIR/storage")"
  MIGRATION_SQL_ARG="$(to_windows_path "$TMP_DIR/migrations.sql")"
  CURL_HOST="$(python3 -c 'import shutil; print(shutil.which("curl.exe") or "")')"
  [[ -n "$CURL_HOST" ]] || fail "Windows curl.exe is required for local Windows endpoints"
else
  API_PROJECT="$API_PROJECT_LINUX"
  INFRASTRUCTURE_PROJECT="$INFRASTRUCTURE_PROJECT_LINUX"
  STORAGE_ROOT="$TMP_DIR/storage"
  MIGRATION_SQL_ARG="$TMP_DIR/migrations.sql"
  CURL_HOST=curl
fi

curl_host_path() {
  if (( WINDOWS_DOTNET )); then to_windows_path "$1"; else printf '%s' "$1"; fi
}

[[ -f "$ROOT_DIR/src/TalentFlow.Api/bin/Debug/net10.0/TalentFlow.Api.dll" ]] \
  || fail "prebuilt API Debug/net10.0 output is missing; runner will not build the .NET solution"

if (( WINDOWS_DOTNET )); then
  WINDOWS_ENV_NAMES="E2E_POSTGRES_PASSWORD:POSTGRES_PASSWORD:ASPNETCORE_ENVIRONMENT:DOTNET_ENVIRONMENT:ConnectionStrings__DefaultConnection:Jwt__Issuer:Jwt__Audience:Jwt__SigningKey:AllowedHosts:Proxy__Mode:Storage__Root:Storage__Encryption__KeyId:Storage__Encryption__Key:Email__Provider:Email__RequireConfirmation:Email__PublicBaseUrl:Email__From:Email__Smtp__Host:Email__Smtp__Port:Email__Smtp__Username:Email__Smtp__Password:Email__Smtp__StartTls:Scanner__Mode:Scanner__ClamAv__Host:Scanner__ClamAv__Port"
  export WSLENV="${WSLENV:+$WSLENV:}${WINDOWS_ENV_NAMES}"
fi

existing_e2e="$(compose ps --all --quiet db-e2e 2>/dev/null || true)"
[[ -z "$existing_e2e" ]] || fail "a db-e2e container already exists; refusing to reuse a container not created by this run"
if "$DOCKER_COMMAND" network inspect talentflow_e2e-database </dev/null >/dev/null 2>&1; then
  fail "the talentflow_e2e-database network already exists; refusing to reuse a network not created by this run"
fi
for port in "$SMOKE_API_PORT" 55432; do
  if (( WINDOWS_DOTNET )) && [[ "$port" != 55432 ]]; then
    if "$CURL_HOST" --silent --max-time 1 --output NUL "http://127.0.0.1:$port/" </dev/null >/dev/null 2>&1; then
      fail "127.0.0.1:$port is already in use; refusing to reuse an existing Windows service"
    fi
  elif port_open "$port"; then
    fail "127.0.0.1:$port is already in use; refusing to reuse an existing local service"
  fi
done

mailpit_before="$(compose ps --status running --quiet mailpit 2>/dev/null || true)"
if [[ -z "$mailpit_before" ]]; then MAILPIT_STARTED=1; fi
DB_STARTED=1
E2E_NETWORK_STARTED=1
compose up --detach db-e2e mailpit
DB_CONTAINER="$(compose ps --quiet db-e2e | tr -d '\r')"
[[ -n "$DB_CONTAINER" ]] || fail "Compose did not create the db-e2e container"

# Optionally start the real ClamAV container when available (for S13 Clean + EICAR scan checks).
SMOKE_CLAMAV_READY=0
if [[ "${SMOKE_ENABLE_CLAMAV:-auto}" != 0 ]]; then
  clamav_before="$(compose ps --status running --quiet clamav 2>/dev/null || true)"
  if [[ -n "$clamav_before" ]]; then
    printf 'Using already-running ClamAV container for S13...\n'
  elif "$DOCKER_COMMAND" image inspect clamav/clamav:1.4.3@sha256:d39ad368e587cc204f71675c3982adbc6717b8c4cb309a7ee9a3213f7e684c50 </dev/null >/dev/null 2>&1; then
    printf 'Starting real ClamAV container (cached image) for S13...\n'
    CLAMAV_STARTED=1
    compose up --detach clamav >/dev/null 2>&1 || CLAMAV_STARTED=0
  fi
  if [[ -n "$(compose ps --status running --quiet clamav 2>/dev/null || true)" ]]; then
    printf 'Waiting for ClamAV daemon readiness (clamdcheck.sh)...\n'
    for _ in $(seq 1 120); do
      if compose exec --no-TTY clamav clamdcheck.sh >/dev/null 2>&1; then
        SMOKE_CLAMAV_READY=1
        printf 'ClamAV daemon is ready on 127.0.0.1:3310.\n'
        break
      fi
      sleep 2
    done
  fi
fi

db_ready=0
for _ in $(seq 1 60); do
  if compose exec --no-TTY db-e2e pg_isready -U talentflow_e2e -d talentflow_e2e >/dev/null 2>&1; then db_ready=1; break; fi
  sleep 1
done
(( db_ready == 1 )) || fail "db-e2e did not become ready on published port 127.0.0.1:55432"

mail_ready=0
for _ in $(seq 1 60); do
  if "$CURL_HOST" --silent --fail --max-time 3 http://127.0.0.1:8025/api/v1/messages </dev/null >/dev/null 2>&1; then mail_ready=1; break; fi
  sleep 1
done
(( mail_ready == 1 )) || fail "Mailpit HTTP API did not become ready on 127.0.0.1:8025"

# Strict Staging configuration (no Development/Testing relaxation, no Seed:PlatformAdmin, empty CORS).
export ASPNETCORE_ENVIRONMENT=Staging
export DOTNET_ENVIRONMENT=Staging
export ConnectionStrings__DefaultConnection="$DB_CONNECTION"
export Jwt__Issuer="TalentFlow.Staging.Local"
export Jwt__Audience="TalentFlow.Api"
export Jwt__SigningKey="$SMOKE_JWT_SIGNING_KEY"
export AllowedHosts="127.0.0.1;localhost"
export Proxy__Mode=Direct
export Storage__Root="$STORAGE_ROOT"
export Storage__Encryption__KeyId="$SMOKE_STORAGE_KEY_ID"
export Storage__Encryption__Key="$SMOKE_STORAGE_KEY"
export Email__Provider=Smtp
export Email__RequireConfirmation=true
export Email__PublicBaseUrl="https://staging.localhost.test"
export Email__From="smoke@localhost.test"
export Email__Smtp__Host=127.0.0.1
export Email__Smtp__Port=1025
export Email__Smtp__Username="$SMOKE_SMTP_USER"
export Email__Smtp__Password="$SMOKE_SMTP_PASS"
export Email__Smtp__StartTls=true
export Scanner__Mode=ClamAv
export Scanner__ClamAv__Host=127.0.0.1
export Scanner__ClamAv__Port=3310
mkdir -p "$TMP_DIR/storage"

MIGRATION_SQL="$TMP_DIR/migrations.sql"
printf 'Generating idempotent EF migration script...\n'
"$DOTNET_COMMAND" ef migrations script --idempotent --no-build \
  --project "$INFRASTRUCTURE_PROJECT" \
  --startup-project "$API_PROJECT" \
  --output "$MIGRATION_SQL_ARG" </dev/null
[[ -s "$MIGRATION_SQL" ]] || fail "EF did not write the idempotent SQL script"
sed -i '1s/^\xEF\xBB\xBF//; s/\r$//' "$MIGRATION_SQL"
printf 'Applying migrations to disposable db-e2e...\n'
"$DOCKER_COMMAND" cp "$MIGRATION_SQL_ARG" "$DB_CONTAINER:/tmp/smoke-migrations.sql" </dev/null
"$DOCKER_COMMAND" exec "$DB_CONTAINER" sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -f /tmp/smoke-migrations.sql' </dev/null >/dev/null

printf 'Starting prebuilt API in Staging mode on %s...\n' "$SMOKE_BASE_URL"
cd "$ROOT_DIR"
"$DOTNET_COMMAND" run --no-build --no-launch-profile --project "$API_PROJECT" \
  --urls "$SMOKE_BASE_URL" </dev/null >"$API_LOG" 2>&1 &
API_PID=$!
api_ready=0
for _ in $(seq 1 90); do
  if "$CURL_HOST" --silent --fail --max-time 4 "${SMOKE_BASE_URL}/health/ready" </dev/null >/dev/null 2>&1; then api_ready=1; break; fi
  if ! kill -0 "$API_PID" 2>/dev/null; then break; fi
  sleep 1
done
(( api_ready == 1 )) || fail "Staging API did not become ready at ${SMOKE_BASE_URL}/health/ready"

# Optionally serve prebuilt production SPA static files for static-only S12 checks.
SMOKE_WEB_URL_ARG=""
DIST_BROWSER="$ROOT_DIR/web/dist/talentflow-web/browser"
if [[ -f "$DIST_BROWSER/index.html" ]] && ! port_open "$SMOKE_WEB_PORT"; then
  python3 -m http.server "$SMOKE_WEB_PORT" --bind 127.0.0.1 --directory "$DIST_BROWSER" </dev/null >"$WEB_LOG" 2>&1 &
  WEB_PID=$!
  for _ in $(seq 1 15); do
    if curl --silent --fail --max-time 2 "http://127.0.0.1:${SMOKE_WEB_PORT}/" >/dev/null 2>&1; then
      SMOKE_WEB_URL_ARG="http://127.0.0.1:${SMOKE_WEB_PORT}"
      break
    fi
    sleep 1
  done
fi

# Seed minimal disposable fixtures through the real API.
# Note: Staging enforces Email:Smtp:StartTls=true with OS-trusted TLS CA validation; local Mailpit
# does not present an OS-trusted CA cert, so only the 5 disposable fixture accounts are confirmed in
# ephemeral db-e2e (and recruiter membership is inserted for Org A). Real STARTTLS e-mail delivery
# in S3 is NOT faked and remains honestly reported as NOT RUN.
SEED_DIR="$TMP_DIR/seed"
mkdir -p "$SEED_DIR"

api_json() {
  local method="$1" path="$2" body="${3:-}" token="${4:-}" org_hdr="${5:-}" extra_hdr="${6:-}"
  local hdr_file="$SEED_DIR/headers" body_file="$SEED_DIR/body" req_file="$SEED_DIR/req.json"
  local args=(--silent --show-error --max-time 15 --request "$method"
    --dump-header "$(curl_host_path "$hdr_file")"
    --output "$(curl_host_path "$body_file")"
    --write-out '%{http_code}')
  [[ -z "$token" ]] || args+=(--header "Authorization: Bearer $token")
  [[ -z "$org_hdr" ]] || args+=(--header "X-Organization-Id: $org_hdr")
  [[ -z "$extra_hdr" ]] || args+=(--header "$extra_hdr")
  if [[ -n "$body" ]]; then
    printf '%s' "$body" > "$req_file"
    args+=(--header 'Content-Type: application/json' --data-binary "@$(curl_host_path "$req_file")")
  fi
  "$CURL_HOST" "${args[@]}" "${SMOKE_BASE_URL}${path}" </dev/null
}

api_upload_pdf() {
  local file_path="$1" filename="$2" token="$3"
  local hdr_file="$SEED_DIR/headers" body_file="$SEED_DIR/body"
  "$CURL_HOST" --silent --show-error --max-time 20 --request POST \
    --dump-header "$(curl_host_path "$hdr_file")" \
    --output "$(curl_host_path "$body_file")" \
    --write-out '%{http_code}' \
    --header "Authorization: Bearer $token" \
    --form "file=@$(curl_host_path "$file_path");filename=${filename};type=application/pdf" \
    "${SMOKE_BASE_URL}/api/candidates/me/resumes" </dev/null
}

read_seed_etag() {
  python3 - "$SEED_DIR/headers" <<'PY'
import sys
for line in open(sys.argv[1], encoding="latin1").read().splitlines():
    if line.lower().startswith("etag:"):
        print(line.split(":", 1)[1].strip())
        break
PY
}

read_seed_json_field() {
  python3 - "$SEED_DIR/body" "$1" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
cur = data
for part in sys.argv[2].split("."):
    cur = cur[part]
print(cur)
PY
}

SEED_CREDS="$(python3 - <<'PY'
import secrets
print(' '.join(secrets.token_urlsafe(18) for _ in range(5)))
PY
)"
read -r PASS_ADMIN_A PASS_ADMIN_B PASS_RECRUITER PASS_CANDIDATE PASS_S3 <<<"$SEED_CREDS"
unset SEED_CREDS

EMAIL_ADMIN_A="smoke-admin-a-${RUN_ID}@example.test"
EMAIL_ADMIN_B="smoke-admin-b-${RUN_ID}@example.test"
EMAIL_RECRUITER="smoke-recruiter-${RUN_ID}@example.test"
EMAIL_CANDIDATE="smoke-candidate-${RUN_ID}@example.test"
EMAIL_S3="smoke-s3-${RUN_ID}@example.test"

printf 'Seeding disposable Staging fixtures (5 accounts, 2 organizations, jobs, profile, resume, application)...\n'
register_fixture() {
  local email="$1" password="$2" name="$3"
  local payload status
  payload="$(python3 - "$email" "$password" "$name" <<'PY'
import json, sys
print(json.dumps({"email": sys.argv[1], "password": sys.argv[2], "displayName": sys.argv[3]}))
PY
)"
  status="$(api_json POST /api/auth/register "$payload")"
  [[ "$status" == 201 ]] || fail "register fixture ${name} failed with HTTP ${status}"
  read_seed_json_field id
}

UID_ADMIN_A="$(register_fixture "$EMAIL_ADMIN_A" "$PASS_ADMIN_A" "Smoke Admin A")"
UID_ADMIN_B="$(register_fixture "$EMAIL_ADMIN_B" "$PASS_ADMIN_B" "Smoke Admin B")"
UID_RECRUITER="$(register_fixture "$EMAIL_RECRUITER" "$PASS_RECRUITER" "Smoke Recruiter A")"
UID_CANDIDATE="$(register_fixture "$EMAIL_CANDIDATE" "$PASS_CANDIDATE" "Smoke Candidate A")"
UID_S3="$(register_fixture "$EMAIL_S3" "$PASS_S3" "Smoke Auth S3")"

# Confirm only these 5 disposable fixture users in the ephemeral tmpfs database.
python3 - "$SEED_DIR/confirm.sql" "$UID_ADMIN_A" "$UID_ADMIN_B" "$UID_RECRUITER" "$UID_CANDIDATE" "$UID_S3" <<'PY'
import sys, uuid
ids = [str(uuid.UUID(x)) for x in sys.argv[2:]]
with open(sys.argv[1], "w", encoding="utf-8", newline="\n") as out:
    quoted = ", ".join(f"'{i}'" for i in ids)
    out.write(f'UPDATE "AspNetUsers" SET "EmailConfirmed" = TRUE WHERE "Id" IN ({quoted});\n')
PY
"$DOCKER_COMMAND" cp "$(curl_host_path "$SEED_DIR/confirm.sql")" "$DB_CONTAINER:/tmp/smoke-confirm.sql" </dev/null
"$DOCKER_COMMAND" exec "$DB_CONTAINER" sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -f /tmp/smoke-confirm.sql' </dev/null >/dev/null

login_fixture() {
  local email="$1" password="$2" label="$3"
  local payload status
  payload="$(python3 - "$email" "$password" <<'PY'
import json, sys
print(json.dumps({"email": sys.argv[1], "password": sys.argv[2]}))
PY
)"
  status="$(api_json POST /api/auth/login "$payload")"
  [[ "$status" == 200 ]] || fail "login fixture ${label} failed with HTTP ${status}"
  read_seed_json_field tokens.accessToken
}

# Only 4 logins during seeding (preserving auth-login 10/min budget for S2 + S3 + S10).
TOKEN_ADMIN_A="$(login_fixture "$EMAIL_ADMIN_A" "$PASS_ADMIN_A" "Admin A")"
TOKEN_ADMIN_B="$(login_fixture "$EMAIL_ADMIN_B" "$PASS_ADMIN_B" "Admin B")"
TOKEN_CANDIDATE="$(login_fixture "$EMAIL_CANDIDATE" "$PASS_CANDIDATE" "Candidate A")"

status="$(api_json POST /api/organizations "{\"name\":\"Smoke Org A\",\"slug\":\"smoke-org-a-${RUN_ID}\"}" "$TOKEN_ADMIN_A")"
[[ "$status" == 201 ]] || fail "create Org A failed with HTTP ${status}"
ORG_A_ID="$(read_seed_json_field id)"

python3 - "$SEED_DIR/membership.sql" "$UID_RECRUITER" "$ORG_A_ID" <<'PY'
import sys, uuid
mid = str(uuid.uuid4())
uid = str(uuid.UUID(sys.argv[2]))
oid = str(uuid.UUID(sys.argv[3]))
with open(sys.argv[1], "w", encoding="utf-8", newline="\n") as out:
    out.write(
        f'INSERT INTO "Memberships" ("Id", "UserId", "OrganizationId", "Role", "CreatedAt", "RemovedAt") '
        f"VALUES ('{mid}', '{uid}', '{oid}', 'Recruiter', NOW(), NULL);\n"
    )
PY
"$DOCKER_COMMAND" cp "$(curl_host_path "$SEED_DIR/membership.sql")" "$DB_CONTAINER:/tmp/smoke-membership.sql" </dev/null
"$DOCKER_COMMAND" exec "$DB_CONTAINER" sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -f /tmp/smoke-membership.sql' </dev/null >/dev/null

TOKEN_RECRUITER="$(login_fixture "$EMAIL_RECRUITER" "$PASS_RECRUITER" "Recruiter A")"

# Create and publish Job A1 + create draft Job A2 in Org A via real API.
status="$(api_json POST "/api/organizations/${ORG_A_ID}/jobs" '{"title":"Smoke Published Job","description":"Disposable published job for M11 smoke.","location":"Remote","workMode":"Remote","employmentType":"FullTime","seniority":"Mid","showSalary":false}' "$TOKEN_ADMIN_A" "$ORG_A_ID")"
[[ "$status" == 201 ]] || fail "create published job draft failed with HTTP ${status}"
PUBLISHED_JOB_ID="$(read_seed_json_field id)"
JOB_ETAG="$(read_seed_etag)"
[[ -n "$JOB_ETAG" ]] || fail "create published job did not return ETag"

status="$(api_json POST "/api/organizations/${ORG_A_ID}/jobs/${PUBLISHED_JOB_ID}/requirements" '{"kind":"Skill","text":"Security smoke fixture requirement","isRequired":true,"minYears":null}' "$TOKEN_ADMIN_A" "$ORG_A_ID" "If-Match: ${JOB_ETAG}")"
[[ "$status" == 201 ]] || fail "add requirement to published job failed with HTTP ${status}"
NEW_ETAG="$(read_seed_etag)"
[[ -z "$NEW_ETAG" ]] || JOB_ETAG="$NEW_ETAG"

status="$(api_json POST "/api/organizations/${ORG_A_ID}/jobs/${PUBLISHED_JOB_ID}/publish" '{"reason":null}' "$TOKEN_ADMIN_A" "$ORG_A_ID" "If-Match: ${JOB_ETAG}")"
[[ "$status" == 200 ]] || fail "publish job failed with HTTP ${status}"

status="$(api_json POST "/api/organizations/${ORG_A_ID}/jobs" '{"title":"Smoke Draft Job","description":"Disposable draft job for M11 smoke.","location":"Remote","workMode":"Remote","employmentType":"FullTime","seniority":"Mid","showSalary":false}' "$TOKEN_ADMIN_A" "$ORG_A_ID")"
[[ "$status" == 201 ]] || fail "create draft job failed with HTTP ${status}"
DRAFT_JOB_ID="$(read_seed_json_field id)"

# Create Org B, Job B1, and read a stage ID from Job B1 (for S5/S6 cross-tenant and cross-stage checks).
status="$(api_json POST /api/organizations "{\"name\":\"Smoke Org B\",\"slug\":\"smoke-org-b-${RUN_ID}\"}" "$TOKEN_ADMIN_B")"
[[ "$status" == 201 ]] || fail "create Org B failed with HTTP ${status}"
ORG_B_ID="$(read_seed_json_field id)"

status="$(api_json POST "/api/organizations/${ORG_B_ID}/jobs" '{"title":"Smoke Org B Job","description":"Disposable second-tenant job for M11 smoke.","location":"Remote","workMode":"Remote","employmentType":"FullTime","seniority":"Mid","showSalary":false}' "$TOKEN_ADMIN_B" "$ORG_B_ID")"
[[ "$status" == 201 ]] || fail "create Org B job failed with HTTP ${status}"
ORG_B_JOB_ID="$(read_seed_json_field id)"

status="$(api_json GET "/api/organizations/${ORG_B_ID}/jobs/${ORG_B_JOB_ID}/stages" '' "$TOKEN_ADMIN_B" "$ORG_B_ID")"
[[ "$status" == 200 ]] || fail "list Org B job stages failed with HTTP ${status}"
ORG_B_STAGE_ID="$(python3 - "$SEED_DIR/body" <<'PY'
import json, sys
stages = json.load(open(sys.argv[1], encoding="utf-8"))
print(stages[1]["id"] if len(stages) > 1 else stages[0]["id"])
PY
)"

# Seed Candidate A profile, clean PDF resume, and application to Org A's published job via real API.
status="$(api_json PUT /api/candidates/me/profile '{"fullName":"Smoke Candidate A","headline":"Smoke QA","summary":"Disposable smoke profile.","phone":null,"city":"Sao Paulo","state":"SP","country":"BR","visibility":"VisibleToApplied"}' "$TOKEN_CANDIDATE")"
[[ "$status" == 201 ]] || fail "create Candidate A profile failed with HTTP ${status}"

SEED_PDF="$SEED_DIR/seed-resume.pdf"
printf '%%PDF-1.4\n%% TalentFlow smoke fixture resume\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%%%EOF\n' > "$SEED_PDF"
status="$(api_upload_pdf "$SEED_PDF" 'smoke-fixture.pdf' "$TOKEN_CANDIDATE")"
[[ "$status" == 201 ]] || fail "upload Candidate A fixture resume failed with HTTP ${status}"
SEED_RESUME_ID="$(read_seed_json_field id)"

if (( SMOKE_CLAMAV_READY == 1 )); then
  printf 'Waiting for ClamAV to scan Candidate A fixture resume...\n'
  for _ in $(seq 1 35); do
    status="$(api_json GET /api/candidates/me/resumes '' "$TOKEN_CANDIDATE")"
    if [[ "$status" == 200 ]]; then
      scan_state="$(python3 - "$SEED_DIR/body" "$SEED_RESUME_ID" <<'PY'
import json, sys
for row in json.load(open(sys.argv[1], encoding="utf-8")):
    if row.get("id") == sys.argv[2]:
        print(row.get("scanStatus", ""))
        break
PY
)"
      [[ "$scan_state" == Clean ]] && break
    fi
    sleep 1
  done
fi

APPLY_KEY="$(python3 -c 'import uuid; print(uuid.uuid4())')"
status="$(api_json POST "/api/jobs/${PUBLISHED_JOB_ID}/applications" '{"coverLetter":"Disposable smoke application.","shareContact":true,"shareProfileDetails":true}' "$TOKEN_CANDIDATE" '' "Idempotency-Key: ${APPLY_KEY}")"
[[ "$status" == 201 ]] || fail "Candidate A apply to published job failed with HTTP ${status}"
APPLICATION_ID="$(read_seed_json_field id)"

status="$(api_json GET "/api/organizations/${ORG_A_ID}/jobs/${PUBLISHED_JOB_ID}/applications/${APPLICATION_ID}" '' "$TOKEN_RECRUITER" "$ORG_A_ID")"
[[ "$status" == 200 ]] || fail "read seeded application ETag failed with HTTP ${status}"
APPLICATION_ETAG="$(read_seed_etag)"
[[ -n "$APPLICATION_ETAG" ]] || fail "seeded application did not return ETag"

# Select curl binary for smoke.sh: prefer Linux curl if it reaches the Staging API, otherwise Windows curl.exe.
SMOKE_CURL_ARG=""
SMOKE_WORK_ARG=""
EFFECTIVE_CURL="curl"
if (( WINDOWS_DOTNET )); then
  if ! curl --silent --fail --max-time 2 "${SMOKE_BASE_URL}/health/live" >/dev/null 2>&1; then
    SMOKE_CURL_ARG="$CURL_HOST"
    SMOKE_WORK_ARG="$TMP_DIR/smoke-work"
    EFFECTIVE_CURL="$CURL_HOST"
  fi
fi

# Confirm the effective curl binary used by smoke.sh can reach the local static SPA server (if started).
if [[ -n "$SMOKE_WEB_URL_ARG" ]]; then
  if ! "$EFFECTIVE_CURL" --silent --fail --max-time 2 "${SMOKE_WEB_URL_ARG}/" </dev/null >/dev/null 2>&1; then
    SMOKE_WEB_URL_ARG=""
  fi
fi

printf '\nRunning scripts/smoke/smoke.sh against local Staging API (%s)...\n\n' "$SMOKE_BASE_URL"
env \
  SMOKE_REPORT="$SMOKE_REPORT_OUT" \
  SMOKE_CURL="$SMOKE_CURL_ARG" \
  SMOKE_WORK_DIR="$SMOKE_WORK_ARG" \
  SMOKE_WEB_URL="$SMOKE_WEB_URL_ARG" \
  SMOKE_CLAMAV_READY="$SMOKE_CLAMAV_READY" \
  SMOKE_PUBLISHED_JOB_ID="$PUBLISHED_JOB_ID" \
  SMOKE_DRAFT_JOB_ID="$DRAFT_JOB_ID" \
  SMOKE_ORG_ID="$ORG_A_ID" \
  SMOKE_JOB_ID="$PUBLISHED_JOB_ID" \
  SMOKE_OTHER_JOB_ID="$ORG_B_JOB_ID" \
  SMOKE_OTHER_STAGE_ID="$ORG_B_STAGE_ID" \
  SMOKE_ORG_A_ID="$ORG_A_ID" \
  SMOKE_ORG_B_ID="$ORG_B_ID" \
  SMOKE_ORG_B_TOKEN="$TOKEN_ADMIN_B" \
  SMOKE_ADMIN_TOKEN="$TOKEN_ADMIN_A" \
  SMOKE_RECRUITER_TOKEN="$TOKEN_RECRUITER" \
  SMOKE_CANDIDATE_TOKEN="$TOKEN_CANDIDATE" \
  SMOKE_CANDIDATE_B_TOKEN="$TOKEN_ADMIN_B" \
  SMOKE_RESUME_ID="$SEED_RESUME_ID" \
  SMOKE_APPLICATION_ID="$APPLICATION_ID" \
  SMOKE_APPLICATION_ETAG="$APPLICATION_ETAG" \
  SMOKE_S3_EMAIL="$EMAIL_S3" \
  SMOKE_S3_PASSWORD="$PASS_S3" \
  "$ROOT_DIR/scripts/smoke/smoke.sh" "$SMOKE_BASE_URL"
