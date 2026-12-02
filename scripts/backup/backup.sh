#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

SOURCE_CONTAINER="talentflow-db-1"
DOCKER_BIN="${DOCKER_BIN:-docker.exe}"
REPO_ROOT="$(git -C "$(dirname "${BASH_SOURCE[0]}")/../.." rev-parse --show-toplevel)"
STORAGE_ROOT="${STORAGE_ROOT:-${Storage__Root:-}}"
BACKUP_DIR="${BACKUP_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/talentflow/backups}"
cd "$REPO_ROOT"

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }
for bin in "$DOCKER_BIN" python3 sha256sum git; do command -v "$bin" >/dev/null 2>&1 || fail "Required command unavailable: $bin"; done
[[ -n "$STORAGE_ROOT" ]] || fail 'Set STORAGE_ROOT (Storage:Root) to the live private storage directory.'
[[ -d "$STORAGE_ROOT" && ! -L "$STORAGE_ROOT" ]] || fail 'STORAGE_ROOT must be an existing directory, not a symlink.'
STORAGE_ROOT="$(cd "$STORAGE_ROOT" && pwd -P)"
[[ -z "$(find "$STORAGE_ROOT" -type l -print -quit)" ]] || fail 'Storage contains a symbolic link; refusing an ambiguous or unsafe copy.'

mkdir -p "$BACKUP_DIR"
BACKUP_DIR="$(cd "$BACKUP_DIR" && pwd -P)"
case "$BACKUP_DIR/" in "$REPO_ROOT/"*) fail 'BACKUP_DIR must be outside the repository worktree.' ;; esac
chmod 700 "$BACKUP_DIR"

source_name="$("$DOCKER_BIN" inspect --format '{{.Name}}' "$SOURCE_CONTAINER" 2>/dev/null | sed 's#^/##')"
[[ "$source_name" == "$SOURCE_CONTAINER" ]] || fail 'The required source PostgreSQL container is not running.'
source_image="$("$DOCKER_BIN" inspect --format '{{.Config.Image}}' "$SOURCE_CONTAINER")"
[[ "$source_image" == postgres:17* ]] || fail 'Source container is not PostgreSQL 17.'
source_mounts="$("$DOCKER_BIN" inspect --format '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Name}}{{end}}{{end}}' "$SOURCE_CONTAINER")"
[[ -n "$source_mounts" ]] || fail 'Expected the compose PostgreSQL data volume; refusing an unrecognized source.'

mapfile -t db_identity < <("$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'printf "%s\n%s\n" "$POSTGRES_DB" "$POSTGRES_USER"')
[[ ${#db_identity[@]} -eq 2 && -n "${db_identity[0]}" && -n "${db_identity[1]}" ]] || fail 'Could not read PostgreSQL database identity.'
DB_NAME="${db_identity[0]}"
DB_USER="${db_identity[1]}"

nonce="$(python3 -c 'import uuid; print(uuid.uuid4().hex[:10])')"
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
bundle="$BACKUP_DIR/talentflow-$stamp-$nonce"
mkdir -m 700 "$bundle"
ok=0
cleanup() { if [[ "$ok" != 1 ]]; then rm -rf -- "$bundle"; fi; }
trap cleanup EXIT
mkdir -m 700 "$bundle/storage"

# pg_dump's custom format is streamed directly from the compose container to a private host file.
"$DOCKER_BIN" exec "$SOURCE_CONTAINER" sh -c 'exec pg_dump -Fc -U "$POSTGRES_USER" "$POSTGRES_DB"' > "$bundle/database.dump"
chmod 600 "$bundle/database.dump"
cp -a "$STORAGE_ROOT"/. "$bundle/storage/"
chmod -R go-rwx "$bundle/storage"

python3 - "$bundle" "$SOURCE_CONTAINER" "$DB_NAME" "$DB_USER" <<'PY'
import datetime, hashlib, json, pathlib, re, sys

bundle = pathlib.Path(sys.argv[1])
source_container, db_name, db_user = sys.argv[2:]
storage = bundle / "storage"
files = []
key_ids = set()
guid_name = re.compile(r"^[0-9a-fA-F]{32}$")
def sha256_file(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()
for path in sorted(storage.iterdir(), key=lambda p: p.name):
    if path.is_symlink() or not path.is_file() or not guid_name.fullmatch(path.name):
        raise SystemExit(f"Storage must contain only flat GUID-named encrypted files; refusing {path.name!r}.")
    data = path.read_bytes()
    if len(data) < 34 or data[:4] != b"TFEN" or data[4] != 1:
        raise SystemExit(f"Storage file is not a supported encrypted envelope: {path.name}.")
    key_len = data[5]
    if not 1 <= key_len <= 32 or len(data) < 6 + key_len + 12 + 16:
        raise SystemExit(f"Storage file has an invalid encrypted header: {path.name}.")
    try:
        key_id = data[6:6 + key_len].decode("ascii")
    except UnicodeDecodeError:
        raise SystemExit(f"Storage file has a non-ASCII KeyId: {path.name}.")
    if not re.fullmatch(r"[A-Za-z0-9_-]{1,32}", key_id):
        raise SystemExit(f"Storage file has an invalid KeyId: {path.name}.")
    key_ids.add(key_id)
    files.append({"path": path.name, "key_id": key_id, "size_bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()})

dump = bundle / "database.dump"
manifest = {
    "format_version": 1,
    "created_at_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "source_container": source_container,
    "database_name": db_name,
    "database_user": db_user,
    "database_dump": {"format": "pg_dump -Fc", "size_bytes": dump.stat().st_size, "sha256": sha256_file(dump)},
    "storage": {"encrypted_envelope": "TFEN v1 / AES-GCM", "file_count": len(files), "key_ids": sorted(key_ids), "files": files},
}
(bundle / "manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
(bundle / "manifest.json").chmod(0o600)
PY

ok=1
printf 'BACKUP_RESULT=PASS\nBACKUP_ID=%s\nDATABASE_FORMAT=pg_dump-Fc\nSTORAGE_FILES=%s\n' \
    "$(basename "$bundle")" "$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["storage"]["file_count"])' "$bundle/manifest.json")"
printf 'BACKUP_PATH=%s\n' "$bundle"
