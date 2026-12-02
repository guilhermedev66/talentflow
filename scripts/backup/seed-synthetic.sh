#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

SOURCE_CONTAINER="talentflow-db-1"
DOCKER_BIN="${DOCKER_BIN:-docker.exe}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(git -C "$SCRIPT_DIR/../.." rev-parse --show-toplevel)"
SQL_FILE="$SCRIPT_DIR/seed-synthetic.sql"
STORAGE_ROOT="${STORAGE_ROOT:-/tmp/tf-storage-seed}"
ENV_FILE="${ENV_FILE:-$REPO_ROOT/.env}"
STORAGE_ONLY=0

if [[ "${1:-}" == "--storage-only" ]]; then
    STORAGE_ONLY=1
fi

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

[[ -f "$SQL_FILE" ]] || fail "Missing seed SQL file: $SQL_FILE"
command -v python3 >/dev/null 2>&1 || fail 'Required command unavailable: python3'

# 1. Validate and populate STORAGE_ROOT (outside repo, no symlinks) with 10 TFEN v1 files
if [[ -L "$STORAGE_ROOT" ]]; then
    fail 'STORAGE_ROOT must not be a symbolic link.'
fi
mkdir -p -m 700 "$STORAGE_ROOT"
chmod 700 "$STORAGE_ROOT"
STORAGE_ROOT="$(cd "$STORAGE_ROOT" && pwd -P)"
case "$STORAGE_ROOT/" in
    "$REPO_ROOT/"*) fail 'STORAGE_ROOT must be outside the repository worktree.' ;;
esac
[[ -z "$(find "$STORAGE_ROOT" -type l -print -quit)" ]] || fail 'STORAGE_ROOT contains a symbolic link.'

python3 - "$STORAGE_ROOT" <<'PY'
import hashlib, os, pathlib, re, sys

root = pathlib.Path(sys.argv[1])
guid_re = re.compile(r"^[0-9a-fA-F]{32}$")
key_id_re = re.compile(r"^[A-Za-z0-9_-]{1,32}$")

# Matches ResumeFiles.StorageKey UUIDs in seed-synthetic.sql (10000000-0000-4000-8000-000000000001..0a)
specs = [
    (f"100000000000400080000000000000{idx:02x}", "seed-k1" if idx <= 7 else "seed-k2", 512 + idx * 64)
    for idx in range(1, 11)
]

def valid_tfen(path: pathlib.Path, expected_key_id: str) -> bool:
    if path.is_symlink() or not path.is_file():
        return False
    data = path.read_bytes()
    if len(data) < 34 or data[:4] != b"TFEN" or data[4] != 1:
        return False
    klen = data[5]
    if not 1 <= klen <= 32 or len(data) < 6 + klen + 12 + 16:
        return False
    try:
        kid = data[6:6 + klen].decode("ascii")
    except UnicodeDecodeError:
        return False
    return kid == expected_key_id and bool(key_id_re.fullmatch(kid))

for name, key_id, ct_len in specs:
    assert guid_re.fullmatch(name)
    target = root / name
    if target.exists():
        if not valid_tfen(target, key_id):
            raise SystemExit(f"Existing file in STORAGE_ROOT failed TFEN v1 check: {name}")
        target.chmod(0o600)
        continue
    key_bytes = key_id.encode("ascii")
    envelope = (
        b"TFEN"
        + bytes([1, len(key_bytes)])
        + key_bytes
        + os.urandom(12)      # AES-GCM nonce (12 bytes)
        + os.urandom(16)      # AES-GCM tag (16 bytes)
        + os.urandom(ct_len)  # synthetic random ciphertext
    )
    tmp = root / f".tmp-{name}"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    try:
        os.write(fd, envelope)
        os.fsync(fd)
    finally:
        os.close(fd)
    os.replace(tmp, target)
    assert valid_tfen(target, key_id), f"Generated file failed validation: {name}"

# Verify flat directory contains valid TFEN v1 files only
files = sorted(root.iterdir(), key=lambda p: p.name)
if len(files) != 10:
    raise SystemExit(f"Expected 10 files in STORAGE_ROOT, found {len(files)}.")
for p in files:
    if p.is_symlink() or not p.is_file() or not guid_re.fullmatch(p.name):
        raise SystemExit(f"Unexpected entry in STORAGE_ROOT: {p.name!r}")
    data = p.read_bytes()
    _ = hashlib.sha256(data).hexdigest()
PY

if [[ "$STORAGE_ONLY" == 1 ]]; then
    printf 'SEED_STORAGE_RESULT=PASS\nSTORAGE_ROOT=%s\nSTORAGE_FILES=10\n' "$STORAGE_ROOT"
    exit 0
fi

# 2. Verify Docker and source PostgreSQL 17 container
command -v "$DOCKER_BIN" >/dev/null 2>&1 || fail "Required command unavailable: $DOCKER_BIN"

source_name="$("$DOCKER_BIN" inspect --format '{{.Name}}' "$SOURCE_CONTAINER" 2>/dev/null | tr -d '\r' | sed 's#^/##')"
[[ "$source_name" == "$SOURCE_CONTAINER" ]] || fail 'The required source PostgreSQL container is not running.'
source_image="$("$DOCKER_BIN" inspect --format '{{.Config.Image}}' "$SOURCE_CONTAINER" | tr -d '\r')"
[[ "$source_image" == postgres:17* ]] || fail 'Source container is not PostgreSQL 17.'

# 3. Read POSTGRES_DB / POSTGRES_USER from .env without printing secrets (fallback: container env)
DB_NAME=""
DB_USER=""
if [[ -f "$ENV_FILE" ]]; then
    mapfile -t env_identity < <(python3 - "$ENV_FILE" <<'PY'
import pathlib, sys
vals = {}
for raw in pathlib.Path(sys.argv[1]).read_text(encoding="utf-8").splitlines():
    line = raw.strip()
    if not line or line.startswith("#") or "=" not in line:
        continue
    k, v = line.split("=", 1)
    k = k.strip()
    if k in ("POSTGRES_DB", "POSTGRES_USER"):
        v = v.strip()
        if len(v) >= 2 and v[0] == v[-1] and v[0] in ("'", '"'):
            v = v[1:-1]
        vals[k] = v
print(vals.get("POSTGRES_DB", ""))
print(vals.get("POSTGRES_USER", ""))
PY
    )
    DB_NAME="${env_identity[0]:-}"
    DB_USER="${env_identity[1]:-}"
fi

if [[ -z "$DB_NAME" || -z "$DB_USER" ]]; then
    mapfile -t db_identity < <("$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'printf "%s\n%s\n" "$POSTGRES_DB" "$POSTGRES_USER"' | tr -d '\r')
    [[ ${#db_identity[@]} -eq 2 && -n "${db_identity[0]}" && -n "${db_identity[1]}" ]] || fail 'Could not resolve PostgreSQL database identity.'
    DB_NAME="${db_identity[0]}"
    DB_USER="${db_identity[1]}"
fi

# 4. Pre-flight: verify migrations applied & inspect information_schema NOT NULL columns (read-only)
migration_count="$("$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'PGPASSWORD="${POSTGRES_PASSWORD:-}" exec psql -XAt -U "$1" -d "$2" -c "SELECT count(*) FROM \"__EFMigrationsHistory\""' _ "$DB_USER" "$DB_NAME" | tr -d '\r')"
[[ "$migration_count" =~ ^[0-9]+$ && "$migration_count" -ge 13 ]] || fail "Expected at least 13 applied migrations in $SOURCE_CONTAINER (found: ${migration_count:-0})."

not_null_cols="$("$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'PGPASSWORD="${POSTGRES_PASSWORD:-}" exec psql -XAt -U "$1" -d "$2" -c "SELECT count(*) FROM information_schema.columns WHERE table_schema = '\''public'\'' AND is_nullable = '\''NO'\''"' _ "$DB_USER" "$DB_NAME" | tr -d '\r')"
[[ "$not_null_cols" =~ ^[0-9]+$ && "$not_null_cols" -gt 0 ]] || fail 'Could not query information_schema.columns.'

# 5. Apply synthetic seed SQL (INSERT ... ON CONFLICT DO NOTHING only; no DROP/TRUNCATE/DELETE)
"$DOCKER_BIN" exec -i "$SOURCE_CONTAINER" sh -c 'PGPASSWORD="${POSTGRES_PASSWORD:-}" exec psql -v ON_ERROR_STOP=1 -X -q -U "$1" -d "$2"' _ "$DB_USER" "$DB_NAME" < "$SQL_FILE"

# 6. Print deterministic table count summary (no PII, no secrets)
printf 'SEED_RESULT=PASS\nCONTAINER=%s\nMIGRATIONS=%s\nNOT_NULL_COLUMNS_CHECKED=%s\nSTORAGE_ROOT=%s\nSTORAGE_FILES=10\n' \
    "$SOURCE_CONTAINER" "$migration_count" "$not_null_cols" "$STORAGE_ROOT"
printf 'TABLE_COUNTS:\n'
"$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c '
PGPASSWORD="${POSTGRES_PASSWORD:-}" psql -XAt -U "$1" -d "$2" -c "
SELECT tablename
FROM pg_tables
WHERE schemaname = '\''public'\'' AND tablename <> '\''__EFMigrationsHistory'\''
ORDER BY tablename;
" | while IFS= read -r tbl; do
    [ -n "$tbl" ] || continue
    cnt=$(PGPASSWORD="${POSTGRES_PASSWORD:-}" psql -XAt -U "$1" -d "$2" -c "SELECT count(*) FROM \"public\".\"$tbl\"")
    [ "$cnt" != "0" ] && printf "  %-28s %s\n" "$tbl" "$cnt"
done
' _ "$DB_USER" "$DB_NAME" | tr -d '\r'
