#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

SOURCE_CONTAINER="talentflow-db-1"
DOCKER_BIN="${DOCKER_BIN:-docker.exe}"
REPO_ROOT="$(git -C "$(dirname "${BASH_SOURCE[0]}")/../.." rev-parse --show-toplevel)"
BUNDLE_ARG="${1:-${BACKUP_PATH:-}}"
POSTGRES_IMAGE="${POSTGRES_IMAGE:-postgres:17-alpine}"
cd "$REPO_ROOT"

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }
for bin in "$DOCKER_BIN" python3 sha256sum dotnet git; do command -v "$bin" >/dev/null 2>&1 || fail "Required command unavailable: $bin"; done
[[ -n "$BUNDLE_ARG" ]] || fail 'Usage: restore-check.sh BACKUP_DIRECTORY (or set BACKUP_PATH).'
[[ -d "$BUNDLE_ARG" && ! -L "$BUNDLE_ARG" ]] || fail 'Backup directory must exist and must not be a symlink.'
BUNDLE="$(cd "$BUNDLE_ARG" && pwd -P)"
case "$BUNDLE/" in "$REPO_ROOT/"*) fail 'Backup data must be outside the repository worktree.' ;; esac
[[ -f "$BUNDLE/database.dump" && -f "$BUNDLE/manifest.json" && -d "$BUNDLE/storage" ]] || fail 'Backup is incomplete.'

source_name="$("$DOCKER_BIN" inspect --format '{{.Name}}' "$SOURCE_CONTAINER" 2>/dev/null | sed 's#^/##')"
[[ "$source_name" == "$SOURCE_CONTAINER" ]] || fail 'The principal PostgreSQL source container is not running.'
source_image="$("$DOCKER_BIN" inspect --format '{{.Config.Image}}' "$SOURCE_CONTAINER")"
[[ "$source_image" == postgres:17* ]] || fail 'Source container is not PostgreSQL 17.'
source_volumes="$("$DOCKER_BIN" inspect --format '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Name}}{{end}}{{end}}' "$SOURCE_CONTAINER")"
[[ -n "$source_volumes" ]] || fail 'Could not identify the principal PostgreSQL volume.'

python3 - "$BUNDLE" "$SOURCE_CONTAINER" <<'PY'
import hashlib, json, pathlib, re, sys

bundle = pathlib.Path(sys.argv[1])
manifest = json.loads((bundle / "manifest.json").read_text(encoding="utf-8"))
if manifest.get("format_version") != 1 or manifest.get("source_container") != sys.argv[2]:
    raise SystemExit("Backup manifest version or source container is invalid.")
dump = bundle / "database.dump"
entry = manifest.get("database_dump", {})
if entry.get("format") != "pg_dump -Fc" or entry.get("size_bytes") != dump.stat().st_size:
    raise SystemExit("Database dump metadata does not match the backup.")
digest = hashlib.sha256()
with dump.open("rb") as stream:
    for chunk in iter(lambda: stream.read(1024 * 1024), b""):
        digest.update(chunk)
if digest.hexdigest() != entry.get("sha256"):
    raise SystemExit("Database dump SHA-256 validation failed.")
storage = manifest.get("storage", {})
files = storage.get("files", [])
if storage.get("file_count") != len(files):
    raise SystemExit("Storage file count does not match the manifest.")
seen = set()
key_ids = set()
for row in files:
    name = row.get("path", "")
    if not re.fullmatch(r"[0-9a-fA-F]{32}", name) or name in seen:
        raise SystemExit("Storage manifest contains an unsafe or duplicate filename.")
    seen.add(name)
    path = bundle / "storage" / name
    if path.is_symlink() or not path.is_file():
        raise SystemExit(f"Storage object is missing or unsafe: {name}.")
    data = path.read_bytes()
    if len(data) != row.get("size_bytes") or hashlib.sha256(data).hexdigest() != row.get("sha256"):
        raise SystemExit(f"Storage SHA-256 validation failed: {name}.")
    if len(data) < 34 or data[:4] != b"TFEN" or data[4] != 1:
        raise SystemExit(f"Storage encrypted envelope validation failed: {name}.")
    key_len = data[5]
    try:
        key_id = data[6:6 + key_len].decode("ascii")
    except UnicodeDecodeError:
        raise SystemExit(f"Storage KeyId validation failed: {name}.")
    if not 1 <= key_len <= 32 or key_id != row.get("key_id") or not re.fullmatch(r"[A-Za-z0-9_-]{1,32}", key_id):
        raise SystemExit(f"Storage KeyId validation failed: {name}.")
    key_ids.add(key_id)
actual = {p.name for p in (bundle / "storage").iterdir()}
if actual != seen:
    raise SystemExit("Storage directory contents differ from the manifest.")
if sorted(key_ids) != storage.get("key_ids", []):
    raise SystemExit("Storage KeyId inventory differs from the manifest.")
PY

mapfile -t db_identity < <("$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'printf "%s\n%s\n" "$POSTGRES_DB" "$POSTGRES_USER"')
[[ ${#db_identity[@]} -eq 2 ]] || fail 'Could not read the principal PostgreSQL identity.'
SOURCE_DB="${db_identity[0]}"
SOURCE_USER="${db_identity[1]}"
manifest_identity="$(python3 -c 'import json,sys; m=json.load(open(sys.argv[1])); print(m["database_name"]+"\n"+m["database_user"])' "$BUNDLE/manifest.json")"
[[ "$manifest_identity" == "$SOURCE_DB"$'\n'"$SOURCE_USER" ]] || fail 'Backup database identity differs from the configured principal database.'

nonce="$(python3 -c 'import uuid; print(uuid.uuid4().hex)')"
TARGET_CONTAINER="talentflow-restore-check-$nonce"
TARGET_NETWORK="talentflow-restore-net-$nonce"
[[ "$TARGET_CONTAINER" != "$SOURCE_CONTAINER" && "$TARGET_CONTAINER" != talentflow-db-1 ]] || fail 'Unsafe restore destination name.'
if "$DOCKER_BIN" inspect "$TARGET_CONTAINER" >/dev/null 2>&1; then fail 'Unique restore container name already exists.'; fi
if "$DOCKER_BIN" network inspect "$TARGET_NETWORK" >/dev/null 2>&1; then fail 'Unique restore network name already exists.'; fi

WORK="$(mktemp -d "${TMPDIR:-/tmp}/tf-restore-check.XXXXXXXX")"
chmod 700 "$WORK"
target_created=0
network_created=0
cleanup() {
    if [[ "$target_created" == 1 ]]; then
        # Refuse cleanup if labels or mounts no longer identify our disposable isolated container.
        local label mounts name
        label="$("$DOCKER_BIN" inspect --format '{{index .Config.Labels "com.talentflow.restore-check"}}' "$TARGET_CONTAINER" 2>/dev/null || true)"
        name="$("$DOCKER_BIN" inspect --format '{{.Name}}' "$TARGET_CONTAINER" 2>/dev/null | sed 's#^/##' || true)"
        mounts="$("$DOCKER_BIN" inspect --format '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Name}}{{end}}{{end}}' "$TARGET_CONTAINER" 2>/dev/null || true)"
        if [[ "$label" == true && "$name" == "$TARGET_CONTAINER" && -z "$mounts" && "$name" != "$SOURCE_CONTAINER" ]]; then
            "$DOCKER_BIN" rm -f "$TARGET_CONTAINER" >/dev/null 2>&1 || true
        else
            printf 'ERROR: refusing automatic cleanup because restore destination identity changed. Container: %s\n' "$TARGET_CONTAINER" >&2
        fi
    fi
    if [[ "$network_created" == 1 ]]; then
        local network_label
        network_label="$("$DOCKER_BIN" network inspect --format '{{index .Labels "com.talentflow.restore-check"}}' "$TARGET_NETWORK" 2>/dev/null || true)"
        if [[ "$network_label" == true ]]; then "$DOCKER_BIN" network rm "$TARGET_NETWORK" >/dev/null 2>&1 || true; fi
    fi
    rm -rf -- "$WORK"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

started_epoch="$(date +%s)"
backup_epoch="$(python3 -c 'import datetime,json,sys; x=json.load(open(sys.argv[1]))["created_at_utc"]; print(int(datetime.datetime.fromisoformat(x.replace("Z","+00:00")).timestamp()))' "$BUNDLE/manifest.json")"
(( backup_epoch <= started_epoch )) || fail 'Backup timestamp is in the future.'
rpo_seconds=$((started_epoch - backup_epoch))
POSTGRES_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_urlsafe(36))')"
export POSTGRES_PASSWORD

"$DOCKER_BIN" network create --label com.talentflow.restore-check=true "$TARGET_NETWORK" >/dev/null
network_created=1
target_created=1
"$DOCKER_BIN" run --detach --name "$TARGET_CONTAINER" \
    --label com.talentflow.restore-check=true \
    --network "$TARGET_NETWORK" \
    --publish 127.0.0.1::5432 \
    --tmpfs /var/lib/postgresql/data:rw,noexec,nosuid,size=2g \
    --shm-size=256m --memory=2g --cpus=2 \
    --health-cmd 'pg_isready -U restorecheck -d restorecheck' --health-interval 2s --health-timeout 2s --health-retries 45 \
    --env POSTGRES_DB=restorecheck --env POSTGRES_USER=restorecheck --env "POSTGRES_PASSWORD=$POSTGRES_PASSWORD" \
    "$POSTGRES_IMAGE" >/dev/null

target_name="$("$DOCKER_BIN" inspect --format '{{.Name}}' "$TARGET_CONTAINER" | sed 's#^/##')"
target_image="$("$DOCKER_BIN" inspect --format '{{.Config.Image}}' "$TARGET_CONTAINER")"
target_networks="$("$DOCKER_BIN" inspect --format '{{range $name, $_ := .NetworkSettings.Networks}}{{println $name}}{{end}}' "$TARGET_CONTAINER" | sed '/^$/d')"
target_mounts="$("$DOCKER_BIN" inspect --format '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Name}}{{end}}{{end}}' "$TARGET_CONTAINER")"
[[ "$target_name" == "$TARGET_CONTAINER" && "$target_name" != "$SOURCE_CONTAINER" ]] || fail 'Restore target resolved to the principal container.'
[[ "$target_image" == postgres:17* ]] || fail 'Restore target is not PostgreSQL 17.'
[[ "$target_networks" == "$TARGET_NETWORK" ]] || fail 'Restore target is not isolated on its dedicated network.'
[[ -z "$target_mounts" ]] || fail 'Restore target unexpectedly uses a Docker volume; refusing to touch any persistent volume.'
while IFS= read -r volume; do
    [[ -z "$volume" || "$target_mounts" != *"$volume"* ]] || fail 'Restore target references the principal PostgreSQL volume.'
done <<< "$source_volumes"

health=0
for _ in $(seq 1 60); do
    state="$("$DOCKER_BIN" inspect --format '{{.State.Health.Status}}' "$TARGET_CONTAINER" 2>/dev/null || true)"
    if [[ "$state" == healthy ]]; then health=1; break; fi
    if [[ "$state" == unhealthy ]]; then
        printf 'Disposable PostgreSQL startup log (no application credentials):\n' >&2
        "$DOCKER_BIN" logs "$TARGET_CONTAINER" 2>&1 | tail -n 20 >&2 || true
        fail 'Disposable PostgreSQL 17 container became unhealthy.'
    fi
    sleep 1
done
[[ "$health" == 1 ]] || fail 'Timed out waiting for the disposable PostgreSQL 17 container.'

published="$("$DOCKER_BIN" port "$TARGET_CONTAINER" 5432/tcp | head -n 1)"
port="${published##*:}"
[[ "$port" =~ ^[0-9]+$ ]] || fail 'Could not resolve the disposable PostgreSQL ephemeral port.'
"$DOCKER_BIN" exec -i "$TARGET_CONTAINER" sh -c 'cat > /tmp/restore.dump' < "$BUNDLE/database.dump"
"$DOCKER_BIN" exec "$TARGET_CONTAINER" pg_restore --exit-on-error --no-owner --no-acl -U restorecheck -d restorecheck /tmp/restore.dump

restore_connection="Host=127.0.0.1;Port=$port;Database=restorecheck;Username=restorecheck;Password=$POSTGRES_PASSWORD;Timeout=5;Command Timeout=60"
if ! dotnet ef database update --project src/TalentFlow.Infrastructure/TalentFlow.Infrastructure.csproj --startup-project src/TalentFlow.Infrastructure/TalentFlow.Infrastructure.csproj --connection "$restore_connection" > "$WORK/migrations.log" 2>&1; then
    sed "s/$POSTGRES_PASSWORD/[redacted]/g" "$WORK/migrations.log" | tail -n 40 >&2
    fail 'EF migrations failed in the isolated restore database.'
fi
unset restore_connection POSTGRES_PASSWORD

"$DOCKER_BIN" exec "$TARGET_CONTAINER" psql -XAt -U restorecheck -d restorecheck -c 'SELECT 1' | grep -qx 1 || fail 'Restore sanity query failed.'
migration_count="$("$DOCKER_BIN" exec "$TARGET_CONTAINER" psql -XAt -U restorecheck -d restorecheck -c 'SELECT count(*) FROM "__EFMigrationsHistory"')"
[[ "$migration_count" =~ ^[0-9]+$ && "$migration_count" -gt 0 ]] || fail 'No EF migrations were applied to the isolated restore.'

list_tables() {
    local container="$1" user="$2" db="$3"
    "$DOCKER_BIN" exec "$container" psql -XAt -F $'\t' -U "$user" -d "$db" \
        -c "SELECT schemaname, tablename FROM pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema') AND tablename <> '__EFMigrationsHistory' ORDER BY 1,2"
}
quote_ident() { local value="${1//\"/\"\"}"; printf '"%s"' "$value"; }
write_counts() {
    local container="$1" user="$2" db="$3" out="$4" schema table qschema qtable count
    local tables
    tables="$(list_tables "$container" "$user" "$db")" || fail 'Could not enumerate database tables.'
    : > "$out"
    while IFS=$'\t' read -r schema table; do
        [[ -n "$schema" && -n "$table" ]] || continue
        qschema="$(quote_ident "$schema")"; qtable="$(quote_ident "$table")"
        count="$("$DOCKER_BIN" exec "$container" psql -XAt -U "$user" -d "$db" -c "SELECT count(*) FROM $qschema.$qtable" </dev/null)"
        [[ "$count" =~ ^[0-9]+$ ]] || fail 'Could not query a table count.'
        printf '%s\t%s\t%s\n' "$schema" "$table" "$count" >> "$out"
    done <<< "$tables"
}

write_counts "$SOURCE_CONTAINER" "$SOURCE_USER" "$SOURCE_DB" "$WORK/source-counts.tsv"
write_counts "$TARGET_CONTAINER" restorecheck restorecheck "$WORK/restore-counts.tsv"
table_compare_result="$(python3 - "$WORK/source-counts.tsv" "$WORK/restore-counts.tsv" <<'PY'
import sys
def load(path):
    rows = {}
    for line in open(path, encoding="utf-8"):
        schema, table, count = line.rstrip("\n").split("\t")
        rows[(schema, table)] = int(count)
    return rows
source, restored = map(load, sys.argv[1:])
for key in source.keys() | restored.keys():
    if source.get(key, 0) != restored.get(key, 0):
        raise SystemExit(f"Table row-count mismatch: {key[0]}.{key[1]} (source={source.get(key, 0)}, restore={restored.get(key, 0)}).")
print(len(source.keys() | restored.keys()))
PY
)"
[[ "$table_compare_result" =~ ^[0-9]+$ ]] || fail 'Table count comparison did not produce a valid table total.'

critical_tables=(Organizations AspNetUsers CandidateProfiles ResumeFiles Applications ApplicationMovements Interviews AuditEvents DataRequests Notifications EmailConfirmationTokens EmailOutbox)
checksum_table() {
    local container="$1" user="$2" db="$3" table="$4" schema="public" qtable sql
    qtable="$(quote_ident "$schema").$(quote_ident "$table")"
    if ! list_tables "$container" "$user" "$db" | awk -F '\t' -v s="$schema" -v t="$table" '$1 == s && $2 == t { found=1 } END { exit !found }'; then
        printf '' | sha256sum | awk '{print $1}'
        return
    fi
    sql="COPY (SELECT to_jsonb(t)::text FROM $qtable AS t ORDER BY to_jsonb(t)::text) TO STDOUT"
    "$DOCKER_BIN" exec "$container" psql -X -q -U "$user" -d "$db" -c "$sql" | sha256sum | awk '{print $1}'
}
checksums=0
for table in "${critical_tables[@]}"; do
    source_hash="$(checksum_table "$SOURCE_CONTAINER" "$SOURCE_USER" "$SOURCE_DB" "$table")"
    restored_hash="$(checksum_table "$TARGET_CONTAINER" restorecheck restorecheck "$table")"
    [[ "$source_hash" == "$restored_hash" ]] || fail "Critical table checksum mismatch: $table."
    checksums=$((checksums + 1))
done

mkdir -m 700 "$WORK/storage-restored"
cp -a "$BUNDLE/storage"/. "$WORK/storage-restored/"
python3 - "$BUNDLE/manifest.json" "$WORK/storage-restored" <<'PY'
import hashlib, json, pathlib, re, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
root = pathlib.Path(sys.argv[2])
rows = m["storage"]["files"]
if {p.name for p in root.iterdir()} != {r["path"] for r in rows}:
    raise SystemExit("Restored storage inventory differs from the manifest.")
for row in rows:
    p = root / row["path"]
    data = p.read_bytes()
    if p.is_symlink() or len(data) != row["size_bytes"] or hashlib.sha256(data).hexdigest() != row["sha256"]:
        raise SystemExit(f"Restored storage checksum failed: {row['path']}.")
    key_len = data[5]
    if not 1 <= key_len <= 32 or len(data) < 6 + key_len + 12 + 16:
        raise SystemExit(f"Restored storage header is truncated: {row['path']}.")
    key_id = data[6:6 + key_len].decode("ascii")
    if data[:4] != b"TFEN" or data[4] != 1 or not re.fullmatch(r"[A-Za-z0-9_-]{1,32}", key_id) or key_id != row["key_id"]:
        raise SystemExit(f"Restored storage envelope/KeyId failed: {row['path']}.")
PY

finished_epoch="$(date +%s)"
rto_seconds=$((finished_epoch - started_epoch))
storage_count="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["storage"]["file_count"])' "$BUNDLE/manifest.json")"
key_id_count="$(python3 -c 'import json,sys; print(len(json.load(open(sys.argv[1]))["storage"]["key_ids"]))' "$BUNDLE/manifest.json")"
postgres_version="$("$DOCKER_BIN" exec "$TARGET_CONTAINER" psql -XAt -U restorecheck -d restorecheck -c 'SHOW server_version_num' | cut -c1-2)"
[[ "$postgres_version" == 17 ]] || fail 'Restored PostgreSQL server version is not 17.'

printf 'RESTORE_CHECK_REPORT\n'
printf 'result=PASS\nsource=talentflow-db-1\nrestore_target=PostgreSQL-17-isolated-ephemeral\nmigrations_applied=%s\nsanity_query=PASS\ntable_counts=PASS (tables=%s)\ncritical_table_checksums=PASS (tables=%s)\nstorage_manifest=PASS (files=%s, KeyIds=%s)\nRPO_observed_seconds=%s\nRTO_seconds=%s\nPII_or_key_material=not_printed\n' \
    "$migration_count" "$table_compare_result" "$checksums" "$storage_count" "$key_id_count" "$rpo_seconds" "$rto_seconds"
