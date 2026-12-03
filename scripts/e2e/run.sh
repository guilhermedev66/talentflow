#!/usr/bin/env bash
set -Eeuo pipefail
set -m
umask 077

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WEB_DIR="$ROOT_DIR/web"
RUN_ID="$(python3 -c 'import secrets; print(secrets.token_hex(6))')"
TMP_DIR="$(mktemp -d "$ROOT_DIR/.e2e-run-${RUN_ID}.XXXXXX")"

to_windows_path() {
  python3 - "$1" <<'PY'
import re, sys
m = re.match(r'^/mnt/([a-zA-Z])/(.*)$', sys.argv[1])
if not m:
    raise SystemExit('E2E runner: Windows tools require files under /mnt/<drive>')
print(m.group(1).upper() + ':\\' + m.group(2).replace('/', '\\'))
PY
}

DOTNET_COMMAND="${DOTNET_COMMAND:-dotnet}"
# Docker CLI: honour an explicit override; otherwise prefer Docker Desktop's docker.exe (WSL) and fall back to
# the native `docker` (Linux, including GitHub Actions runners).
if [[ -z "${DOCKER_COMMAND:-}" ]]; then
  if command -v docker.exe >/dev/null 2>&1; then DOCKER_COMMAND=docker.exe; else DOCKER_COMMAND=docker; fi
fi
# Keep the Compose project (and thus the e2e network name) stable regardless of the checkout directory name.
export COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-talentflow}"
API_PID=""
WEB_PID=""
DB_STARTED=0
MAILPIT_STARTED=0
E2E_NETWORK_STARTED=0
API_LOG="$TMP_DIR/api.log"
WEB_LOG="$TMP_DIR/web.log"
RUN_SECRETS="$(python3 - <<'PY'
import base64, secrets
print(' '.join((secrets.token_hex(32), secrets.token_urlsafe(24), secrets.token_hex(48),
                base64.b64encode(secrets.token_bytes(32)).decode(), 'e2e-' + secrets.token_hex(6))))
PY
)"
read -r E2E_POSTGRES_PASSWORD E2E_ADMIN_PASSWORD E2E_JWT_SIGNING_KEY E2E_STORAGE_KEY E2E_STORAGE_KEY_ID <<<"$RUN_SECRETS"
unset RUN_SECRETS
E2E_ADMIN_EMAIL="e2e-admin-${RUN_ID}@example.test"
DB_CONNECTION="Host=127.0.0.1;Port=55432;Database=talentflow_e2e;Username=talentflow_e2e;Password=${E2E_POSTGRES_PASSWORD};Include Error Detail=false"
DB_CONTAINER=""

export E2E_POSTGRES_PASSWORD
export POSTGRES_PASSWORD="${POSTGRES_PASSWORD:-e2e-compose-parse-${RUN_ID}}"

compose() { "$DOCKER_COMMAND" compose --profile e2e --profile mail "$@"; }
fail() { printf 'E2E runner: %s\n' "$*" >&2; exit 1; }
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
  if (( E2E_NETWORK_STARTED )); then "$DOCKER_COMMAND" network rm talentflow_e2e-database >/dev/null 2>&1 || true; fi
  if (( MAILPIT_STARTED )); then compose stop mailpit >/dev/null 2>&1 || true; fi
  if (( status != 0 )); then
    printf '\n--- E2E API log (last 80 lines) ---\n' >&2
    tail -n 80 "$API_LOG" 2>/dev/null || true
    printf '\n--- E2E Angular log (last 80 lines) ---\n' >&2
    tail -n 80 "$WEB_LOG" 2>/dev/null || true
  fi
  rm -rf -- "$TMP_DIR"
  exit "$status"
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

for command in "$DOCKER_COMMAND" "$DOTNET_COMMAND" python3 curl sed grep node npm; do
  command -v "$command" >/dev/null 2>&1 || fail "required executable not found: $command"
done

DOTNET_INFO="$("$DOTNET_COMMAND" --info 2>&1)" || fail "dotnet --info failed"
WINDOWS_DOTNET=0
if printf '%s\n' "$DOTNET_INFO" | grep -E 'OS Name:[[:space:]]+Windows' >/dev/null; then WINDOWS_DOTNET=1; fi

API_PROJECT_LINUX="$ROOT_DIR/src/TalentFlow.Api/TalentFlow.Api.csproj"
INFRASTRUCTURE_PROJECT_LINUX="$ROOT_DIR/src/TalentFlow.Infrastructure/TalentFlow.Infrastructure.csproj"
if (( WINDOWS_DOTNET )); then
  API_PROJECT="$(to_windows_path "$API_PROJECT_LINUX")"
  INFRASTRUCTURE_PROJECT="$(to_windows_path "$INFRASTRUCTURE_PROJECT_LINUX")"
  WINDOWS_NODE="$(python3 -c 'import shutil; print(shutil.which("node.exe") or "")')"
  [[ -n "$WINDOWS_NODE" ]] || fail "Windows node.exe is required with Windows .NET"
  WINDOWS_NODE_WIN="$(to_windows_path "$WINDOWS_NODE")"
  WINDOWS_NPM_CLI="$(python3 - "$WINDOWS_NODE_WIN" <<'PY'
import ntpath, sys
print(ntpath.join(ntpath.dirname(sys.argv[1]), 'node_modules', 'npm', 'bin', 'npm-cli.js'))
PY
)"
  WINDOWS_NG_CLI="$(to_windows_path "$WEB_DIR/node_modules/@angular/cli/bin/ng.js")"
  WINDOWS_OUTPUT_DIR="$(to_windows_path "$TMP_DIR/playwright-results")"
  STORAGE_ROOT="$(to_windows_path "$TMP_DIR/storage")"
  MIGRATION_SQL_ARG="$(to_windows_path "$TMP_DIR/migrations.sql")"
  CURL_HOST="$(python3 -c 'import shutil; print(shutil.which("curl.exe") or "")')"
  [[ -n "$CURL_HOST" ]] || fail "Windows curl.exe is required for local Windows endpoints"
else
  API_PROJECT="$API_PROJECT_LINUX"
  INFRASTRUCTURE_PROJECT="$INFRASTRUCTURE_PROJECT_LINUX"
  WINDOWS_NODE=""
  WINDOWS_NPM_CLI=""
  WINDOWS_NG_CLI=""
  # E2E_OUTPUT_DIR (optional) keeps traces/screenshots outside the temporary dir so CI can upload them on failure.
  WINDOWS_OUTPUT_DIR="${E2E_OUTPUT_DIR:-$TMP_DIR/playwright-results}"
  STORAGE_ROOT="$TMP_DIR/storage"
  MIGRATION_SQL_ARG="$TMP_DIR/migrations.sql"
  CURL_HOST=curl
fi

[[ -f "$ROOT_DIR/src/TalentFlow.Api/bin/Debug/net10.0/TalentFlow.Api.dll" ]] \
  || fail "prebuilt API Debug/net10.0 output is missing; runner will not build the .NET solution"
[[ -f "$WEB_DIR/node_modules/@playwright/test/cli.js" ]] \
  || fail "Playwright dependency is missing; install web dependencies first"

if (( WINDOWS_DOTNET )); then
  WINDOWS_ENV_NAMES="E2E_POSTGRES_PASSWORD:POSTGRES_PASSWORD:ASPNETCORE_ENVIRONMENT:DOTNET_ENVIRONMENT:ConnectionStrings__DefaultConnection:Jwt__SigningKey:Storage__Root:Storage__Encryption__KeyId:Storage__Encryption__Key:Email__Provider:Email__RequireConfirmation:Email__PublicBaseUrl:Email__From:Email__Smtp__Host:Email__Smtp__Port:Email__Smtp__StartTls:Cors__AllowedOrigins__0:Scanner__Mode:Seed__PlatformAdmin__Email:Seed__PlatformAdmin__Password:E2E_API_URL:E2E_MAILPIT_URL:E2E_WEB_URL:E2E_ADMIN_EMAIL:E2E_ADMIN_PASSWORD:PLAYWRIGHT_OUTPUT_DIR"
  export WSLENV="${WSLENV:+$WSLENV:}${WINDOWS_ENV_NAMES}"
fi

existing_e2e="$(compose ps --all --quiet db-e2e 2>/dev/null || true)"
[[ -z "$existing_e2e" ]] || fail "a db-e2e container already exists; refusing to reuse a container not created by this run"
if "$DOCKER_COMMAND" network inspect talentflow_e2e-database >/dev/null 2>&1; then
  fail "the talentflow_e2e-database network already exists; refusing to reuse a network not created by this run"
fi
for port in 4200 5026 55432; do
  if (( WINDOWS_DOTNET )) && [[ "$port" != 55432 ]]; then
    if "$CURL_HOST" --silent --max-time 1 --output NUL "http://127.0.0.1:$port/" >/dev/null 2>&1; then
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

db_ready=0
for _ in $(seq 1 60); do
  if compose exec --no-TTY db-e2e pg_isready -U talentflow_e2e -d talentflow_e2e >/dev/null 2>&1; then db_ready=1; break; fi
  sleep 1
done
(( db_ready == 1 )) || fail "db-e2e did not become ready on published port 127.0.0.1:55432"

mail_ready=0
for _ in $(seq 1 60); do
  if "$CURL_HOST" --silent --fail --max-time 3 http://127.0.0.1:8025/api/v1/messages >/dev/null 2>&1; then mail_ready=1; break; fi
  sleep 1
done
(( mail_ready == 1 )) || fail "Mailpit HTTP API did not become ready on 127.0.0.1:8025"

export ASPNETCORE_ENVIRONMENT=Development
export DOTNET_ENVIRONMENT=Development
export ConnectionStrings__DefaultConnection="$DB_CONNECTION"
export Jwt__SigningKey="$E2E_JWT_SIGNING_KEY"
export Storage__Root="$STORAGE_ROOT"
export Storage__Encryption__KeyId="$E2E_STORAGE_KEY_ID"
export Storage__Encryption__Key="$E2E_STORAGE_KEY"
export Email__Provider=Smtp
export Email__RequireConfirmation=true
export Email__PublicBaseUrl=http://localhost:4200
export Email__From=e2e@localhost.test
export Email__Smtp__Host=127.0.0.1
export Email__Smtp__Port=1025
export Email__Smtp__StartTls=false
export Cors__AllowedOrigins__0=http://localhost:4200
export Scanner__Mode=Skipped
export Seed__PlatformAdmin__Email="$E2E_ADMIN_EMAIL"
export Seed__PlatformAdmin__Password="$E2E_ADMIN_PASSWORD"
mkdir -p "$TMP_DIR/storage"

MIGRATION_SQL="$TMP_DIR/migrations.sql"
printf 'Generating an idempotent EF migration script...\n'
"$DOTNET_COMMAND" ef migrations script --idempotent --no-build \
  --project "$INFRASTRUCTURE_PROJECT" \
  --startup-project "$API_PROJECT" \
  --output "$MIGRATION_SQL_ARG"
[[ -s "$MIGRATION_SQL" ]] || fail "EF did not write the idempotent SQL script"
sed -i '1s/^\xEF\xBB\xBF//; s/\r$//' "$MIGRATION_SQL"
printf 'Copying the SQL script into db-e2e and applying it with psql...\n'
"$DOCKER_COMMAND" cp "$MIGRATION_SQL_ARG" "$DB_CONTAINER:/tmp/e2e-migrations.sql"
"$DOCKER_COMMAND" exec "$DB_CONTAINER" sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -f /tmp/e2e-migrations.sql'

printf 'Starting the prebuilt API with dotnet run --no-build on 127.0.0.1:5026...\n'
cd "$ROOT_DIR"
"$DOTNET_COMMAND" run --no-build --no-launch-profile --project "$API_PROJECT" \
  --urls http://127.0.0.1:5026 >"$API_LOG" 2>&1 &
API_PID=$!
api_ready=0
for _ in $(seq 1 90); do
  if "$CURL_HOST" --silent --fail --max-time 4 http://127.0.0.1:5026/health/ready >/dev/null 2>&1; then api_ready=1; break; fi
  if ! kill -0 "$API_PID" 2>/dev/null; then break; fi
  sleep 1
done
(( api_ready == 1 )) || fail "API did not become ready; verify Windows-to-PostgreSQL access at 127.0.0.1:55432"

printf 'Starting Angular with its configured /api proxy on 127.0.0.1:4200...\n'
if (( WINDOWS_DOTNET )); then
  "$WINDOWS_NODE" "$WINDOWS_NG_CLI" serve --host 127.0.0.1 --port 4200 --configuration development >"$WEB_LOG" 2>&1 &
else
  cd "$WEB_DIR"
  npm run start -- --host 127.0.0.1 --port 4200 --configuration development >"$WEB_LOG" 2>&1 &
fi
WEB_PID=$!
web_ready=0
for _ in $(seq 1 90); do
  if "$CURL_HOST" --silent --fail --max-time 4 http://127.0.0.1:4200/ >/dev/null 2>&1; then web_ready=1; break; fi
  if ! kill -0 "$WEB_PID" 2>/dev/null; then break; fi
  sleep 1
done
(( web_ready == 1 )) || fail "Angular did not become ready on 127.0.0.1:4200"

export E2E_API_URL=http://127.0.0.1:5026
export E2E_MAILPIT_URL=http://127.0.0.1:8025
export E2E_WEB_URL=http://localhost:4200
export E2E_ADMIN_EMAIL="$E2E_ADMIN_EMAIL"
export E2E_ADMIN_PASSWORD="$E2E_ADMIN_PASSWORD"
export PLAYWRIGHT_OUTPUT_DIR="$WINDOWS_OUTPUT_DIR"
printf '\nRunning Playwright against the real Angular, API, PostgreSQL and Mailpit services...\n'
if (( WINDOWS_DOTNET )); then
  cd "$WEB_DIR"
  "$WINDOWS_NODE" "$WINDOWS_NPM_CLI" run e2e
else
  cd "$WEB_DIR"
  npm run e2e
fi
