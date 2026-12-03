#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

usage() {
  cat <<'EOF'
Usage: scripts/smoke/smoke.sh BASE_URL

Run the M11 S1-S13 production security smoke checks against an owned TalentFlow
Staging API. Supply credentials and disposable fixture IDs through SMOKE_* env
variables for authenticated scenarios. See docs/SMOKE.md.
EOF
}

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then usage; exit 0; fi
if [[ $# -ne 1 ]]; then usage >&2; exit 2; fi

BASE_URL="${1%/}"
if [[ ! "$BASE_URL" =~ ^https?://[^/]+$ ]]; then
  printf 'Smoke: BASE_URL must be an absolute http(s) origin without a path.\n' >&2
  exit 2
fi

CURL_CMD="${SMOKE_CURL:-curl}"
CURL_IS_WINDOWS=0
if [[ "$CURL_CMD" == *.exe ]]; then CURL_IS_WINDOWS=1; fi

for command in "$CURL_CMD" python3; do
  command -v "$command" >/dev/null 2>&1 || { printf 'Smoke: required executable missing: %s\n' "$command" >&2; exit 2; }
done

curl_path() {
  if (( ! CURL_IS_WINDOWS )); then printf '%s' "$1"; return; fi
  python3 - "$1" <<'PY'
import re, sys
m = re.match(r'^/mnt/([a-zA-Z])/(.*)$', sys.argv[1])
if not m:
    raise SystemExit('Smoke: Windows curl.exe requires SMOKE_WORK_DIR under /mnt/<drive>')
print(m.group(1).upper() + ':\\' + m.group(2).replace('/', '\\'))
PY
}

NULL_OUT='/dev/null'
if (( CURL_IS_WINDOWS )); then NULL_OUT='NUL'; fi

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
REPORT="${SMOKE_REPORT:-${TMPDIR:-/tmp}/talentflow-smoke-$(date -u +%Y%m%dT%H%M%SZ).md}"
if [[ -n "${SMOKE_WORK_DIR:-}" ]]; then
  mkdir -p "$SMOKE_WORK_DIR"
  WORK_DIR="$(mktemp -d "$SMOKE_WORK_DIR/work.XXXXXX")"
else
  WORK_DIR="$(mktemp -d)"
fi
trap 'rm -rf -- "$WORK_DIR"' EXIT
RESULTS="$WORK_DIR/results.tsv"
touch "$RESULTS"
CURRENT_ID=""
CURRENT_STATUS=""
CURRENT_EVIDENCE=""

request() {
  local method="$1" path="$2" body="${3:-}" auth="${4:-}" origin="${5:-}" extra_header="${6:-}"
  local hdr_arg body_arg
  hdr_arg="$(curl_path "$WORK_DIR/headers")"
  body_arg="$(curl_path "$WORK_DIR/body")"
  local args=(--silent --show-error --max-time 12 --request "$method" --dump-header "$hdr_arg" --output "$body_arg" --write-out '%{http_code}')
  [[ -z "$auth" ]] || args+=(--header "Authorization: Bearer $auth")
  [[ -z "$origin" ]] || args+=(--header "Origin: $origin")
  [[ -z "$extra_header" ]] || args+=(--header "$extra_header")
  [[ -z "$body" ]] || args+=(--header 'Content-Type: application/json' --data "$body")
  local status
  status="$("$CURL_CMD" "${args[@]}" "$BASE_URL$path" </dev/null 2>/dev/null)" || status=000
  printf '%s' "$status"
}

header_value() {
  local name="$1"
  python3 - "$WORK_DIR/headers" "$name" <<'PY'
import sys
path, wanted = sys.argv[1:]
try:
    lines = open(path, encoding="latin1").read().splitlines()
except OSError:
    print("")
    raise SystemExit
values = [line.split(":", 1)[1].strip() for line in lines
          if ":" in line and line.split(":", 1)[0].lower() == wanted.lower()]
print(values[-1] if values else "")
PY
}

body_has_sensitive_detail() {
  python3 - "$WORK_DIR/body" <<'PY'
import re, sys
try:
    body = open(sys.argv[1], encoding="utf-8", errors="replace").read()
except OSError:
    raise SystemExit(1)
patterns = [r" at [\w.]+\(.*\) in .*:line \d+", r"Npgsql\.", r"Microsoft\.EntityFrameworkCore", r"SELECT .* FROM", r"stacktrace", r"password|refreshToken|signingKey"]
raise SystemExit(0 if any(re.search(p, body, re.I) for p in patterns) else 1)
PY
}

evidence() { CURRENT_EVIDENCE="$*"; }
pass() { CURRENT_STATUS=PASS; }
fail() { CURRENT_STATUS=FAIL; }
not_run() { CURRENT_STATUS='NOT RUN'; }

scenario() {
  local id="$1" title="$2" fn="$3"
  CURRENT_ID="$id"
  CURRENT_STATUS='NOT RUN'
  CURRENT_EVIDENCE='not executed'
  "$fn" || true
  printf '%s\t%s\t%s\n' "$CURRENT_ID" "$CURRENT_STATUS" "$CURRENT_EVIDENCE" >> "$RESULTS"
  printf '%s %-8s %s — %s\n' "$id" "$CURRENT_STATUS" "$title" "$CURRENT_EVIDENCE"
}

scenario_s1() {
  local p status cache failures=0 details=0
  for p in /api/auth/me /api/organizations /api/candidates/me/profile /api/notifications "/api/organizations/00000000-0000-0000-0000-000000000001/jobs"; do
    status="$(request GET "$p")"; cache="$(header_value Cache-Control)"
    [[ "$status" == 401 && "$cache" == *no-store* ]] || failures=$((failures + 1))
    body_has_sensitive_detail && details=$((details + 1)) || true
  done
  if (( failures == 0 && details == 0 )); then pass; else fail; fi
  evidence "5 unauthenticated routes; expected 401 + no-store; mismatches=$failures sensitive_body_matches=$details"
}

scenario_s2() {
  local jobs unknown health jobs_status detail_status unknown_status health_status register_status login_status refresh_status confirm_status resend_status
  jobs_status="$(request GET /api/jobs)"
  detail_status="$(request GET /api/jobs/00000000-0000-0000-0000-000000000001)"
  unknown_status="$(request GET /api/jobs/not-a-guid/unknown)"
  health_status="$(request GET /health/live)"
  register_status="$(request POST /api/auth/register '{}')"
  login_status="$(request POST /api/auth/login '{"email":"missing-smoke@example.test","password":"not-a-real-password"}')"
  refresh_status="$(request POST /api/auth/refresh '{"refreshToken":"invalid-smoke-refresh"}')"
  confirm_status="$(request POST /api/auth/confirm-email '{"token":"invalid-smoke-confirmation"}')"
  resend_status="$(request POST /api/auth/resend-confirmation '{"email":"missing-smoke@example.test"}')"
  jobs=0; unknown=0; health=0
  [[ "$jobs_status" == 200 ]] && jobs=1
  [[ "$detail_status" == 404 && ( "$unknown_status" == 401 || "$unknown_status" == 404 ) ]] && unknown=1
  [[ "$health_status" == 200 ]] && health=1
  if [[ "$register_status" != 400 || "$login_status" != 401 || "$refresh_status" != 401 || "$confirm_status" != 400 || "$resend_status" != 202 ]]; then
    fail; evidence "public jobs=$jobs_status; invalid detail=$detail_status; unknown subroute=$unknown_status; auth routes register/login/refresh/confirm/resend=$register_status/$login_status/$refresh_status/$confirm_status/$resend_status; health=$health_status"; return
  fi
  if (( jobs && unknown && health )); then
    if [[ -z "${SMOKE_PUBLISHED_JOB_ID:-}" || -z "${SMOKE_DRAFT_JOB_ID:-}" ]]; then
      not_run
    else
      local published draft
      published="$(request GET "/api/jobs/$SMOKE_PUBLISHED_JOB_ID")"; draft="$(request GET "/api/jobs/$SMOKE_DRAFT_JOB_ID")"
      if [[ "$published" == 200 && "$draft" == 404 ]]; then pass; else fail; fi
      evidence "public auth routes register/login/refresh/confirm/resend=$register_status/$login_status/$refresh_status/$confirm_status/$resend_status; jobs list/detail published/draft=$jobs_status/$published/$draft; unknown subroute=$unknown_status; health=$health_status"
      return
    fi
  else
    fail
  fi
  evidence "anonymous auth routes register/login/refresh/confirm/resend=$register_status/$login_status/$refresh_status/$confirm_status/$resend_status; jobs list/detail-invalid/unknown=$jobs_status/$detail_status/$unknown_status; health=$health_status; published+draft job fixtures missing"
}

scenario_s3() {
  if [[ -z "${SMOKE_MAILPIT_URL:-}" ]]; then
    not_run; evidence 'requires SMOKE_MAILPIT_URL to confirm the automatically created disposable account'; return
  fi
  local email password display register_status mail_search mail_id confirm_token confirm_status login_status
  local first_access first_refresh rotated_access rotated_refresh reuse_status rotated_reuse_status logout_status post_logout_me logout_refresh_status
  email="smoke-$(python3 -c 'import secrets; print(secrets.token_hex(8))')@example.test"
  password="$(python3 -c 'import secrets; print(secrets.token_urlsafe(24))')"
  SMOKE_MAILPIT_URL="${SMOKE_MAILPIT_URL%/}"
  display='M11 Disposable Smoke Account'
  python3 - "$WORK_DIR/register.json" "$email" "$password" "$display" <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": sys.argv[3], "displayName": sys.argv[4]}, open(sys.argv[1], "w"))
PY
  register_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/register.json")" --output "$(curl_path "$WORK_DIR/register-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/register" </dev/null 2>/dev/null || true)"
  if [[ "$register_status" != 201 ]]; then fail; evidence "disposable registration status=$register_status (expected 201); no tokens recorded"; return; fi
  local token='' attempt
  for attempt in $(seq 1 20); do
    mail_search="$("$CURL_CMD" --silent --show-error --max-time 5 --get --data-urlencode "query=to:$email" "$SMOKE_MAILPIT_URL/api/v1/search" </dev/null 2>/dev/null || true)"
    mail_id="$(python3 - "$email" "$mail_search" <<'PY'
import json, sys
try:
    data = json.loads(sys.argv[2])
    for message in data.get("messages", []):
        if any(x.get("Address", "").lower() == sys.argv[1].lower() for x in message.get("To", [])):
            print(message.get("ID", "")); break
except Exception:
    pass
PY
)"
    if [[ -n "$mail_id" ]]; then
      local message
      message="$("$CURL_CMD" --silent --show-error --max-time 5 "$SMOKE_MAILPIT_URL/api/v1/message/$mail_id" </dev/null 2>/dev/null || true)"
      token="$(python3 - "$message" <<'PY'
import json, re, sys
try:
    data = json.loads(sys.argv[1])
    text = "\n".join(str(data.get(k, "")) for k in ("Text", "HTML", "text", "html"))
    match = re.search(r"#token=([^\s\"'<>]+)", text)
    if match: print(match.group(1))
except Exception:
    pass
PY
)"
      [[ -n "$token" ]] && break
    fi
    sleep 1
  done
  if [[ -z "$token" ]]; then fail; evidence "registration=201; confirmation message/token not available from Mailpit after ${attempt}s"; return; fi
  python3 - "$WORK_DIR/confirm.json" "$token" <<'PY'
import json, sys
json.dump({"token": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  confirm_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/confirm.json")" --output "$(curl_path "$WORK_DIR/confirm-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/confirm-email" </dev/null 2>/dev/null || true)"
  if [[ "$confirm_status" != 200 ]]; then fail; evidence "registration=201; confirmation status=$confirm_status (expected 200)"; return; fi
  python3 - "$WORK_DIR/login.json" "$email" "$password" <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": sys.argv[3]}, open(sys.argv[1], "w"))
PY
  python3 - "$WORK_DIR/login-invalid.json" "$email" <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": "definitely-wrong-smoke-password"}, open(sys.argv[1], "w"))
PY
  local invalid_login_status
  invalid_login_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/login-invalid.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/login" </dev/null 2>/dev/null || true)"
  login_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/login.json")" --output "$(curl_path "$WORK_DIR/login-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/login" </dev/null 2>/dev/null || true)"
  if [[ "$login_status" != 200 ]]; then fail; evidence "registration=201; confirmation=200; login=$login_status (expected 200)"; return; fi
  read -r first_access first_refresh < <(python3 - "$WORK_DIR/login-body" <<'PY'
import json, sys
try:
    t = json.load(open(sys.argv[1]))["tokens"]
    print(t.get("accessToken", ""), t.get("refreshToken", ""))
except Exception:
    print(" ")
PY
)
  if [[ -z "$first_access" || -z "$first_refresh" ]]; then fail; evidence 'login returned no token pair'; return; fi
  python3 - "$WORK_DIR/refresh.json" "$first_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  local refresh_status
  refresh_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/refresh.json")" --output "$(curl_path "$WORK_DIR/refresh-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/refresh" </dev/null 2>/dev/null || true)"
  if [[ "$refresh_status" != 200 ]]; then fail; evidence "registration/confirmation/login=PASS; refresh=$refresh_status (expected 200)"; return; fi
  read -r rotated_access rotated_refresh < <(python3 - "$WORK_DIR/refresh-body" <<'PY'
import json, sys
try:
    t = json.load(open(sys.argv[1]))["tokens"]
    print(t.get("accessToken", ""), t.get("refreshToken", ""))
except Exception:
    print(" ")
PY
)
  reuse_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/refresh.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/refresh" </dev/null 2>/dev/null || true)"
  python3 - "$WORK_DIR/refresh-rotated.json" "$rotated_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  rotated_reuse_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/refresh-rotated.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/refresh" </dev/null 2>/dev/null || true)"
  # Use a fresh family to verify logout, because replay above revokes its entire family.
  local second_login_status second_access second_refresh logout_all_status all_refresh_status
  second_login_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/login.json")" --output "$(curl_path "$WORK_DIR/login2-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/login" </dev/null 2>/dev/null || true)"
  read -r second_access second_refresh < <(python3 - "$WORK_DIR/login2-body" <<'PY'
import json, sys
try:
    t = json.load(open(sys.argv[1]))["tokens"]
    print(t.get("accessToken", ""), t.get("refreshToken", ""))
except Exception:
    print(" ")
PY
)
  python3 - "$WORK_DIR/logout.json" "$second_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  logout_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --header "Authorization: Bearer $second_access" --data-binary "@$(curl_path "$WORK_DIR/logout.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/logout" </dev/null 2>/dev/null || true)"
  post_logout_me="$("$CURL_CMD" --silent --show-error --max-time 12 --header "Authorization: Bearer $second_access" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/me" </dev/null 2>/dev/null || true)"
  logout_refresh_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/logout.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/refresh" </dev/null 2>/dev/null || true)"
  # A third fresh family verifies logout-all without the previous logout invalidating its access token.
  local third_login_status third_access third_refresh
  third_login_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/login.json")" --output "$(curl_path "$WORK_DIR/login3-body")" --write-out '%{http_code}' "$BASE_URL/api/auth/login" </dev/null 2>/dev/null || true)"
  read -r third_access third_refresh < <(python3 - "$WORK_DIR/login3-body" <<'PY'
import json, sys
try:
    t = json.load(open(sys.argv[1]))["tokens"]
    print(t.get("accessToken", ""), t.get("refreshToken", ""))
except Exception:
    print(" ")
PY
)
  logout_all_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header "Authorization: Bearer $third_access" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/logout-all" </dev/null 2>/dev/null || true)"
  python3 - "$WORK_DIR/second-refresh.json" "$third_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  all_refresh_status="$("$CURL_CMD" --silent --show-error --max-time 12 --request POST --header 'Content-Type: application/json' --data-binary "@$(curl_path "$WORK_DIR/second-refresh.json")" --output "$NULL_OUT" --write-out '%{http_code}' "$BASE_URL/api/auth/refresh" </dev/null 2>/dev/null || true)"
  if [[ "$invalid_login_status" == 401 && "$reuse_status" == 401 && "$rotated_reuse_status" == 401 && "$second_login_status" == 200 && "$logout_status" == 204 && "$post_logout_me" == 401 && "$logout_refresh_status" == 401 && "$third_login_status" == 200 && "$logout_all_status" == 204 && "$all_refresh_status" == 401 ]]; then pass; else fail; fi
  evidence "registration/confirmation/invalid-login/login/refresh=$register_status/$confirm_status/$invalid_login_status/$login_status/$refresh_status; old+rotated refresh after reuse=$reuse_status/$rotated_reuse_status; fresh-family logout=$logout_status; access+refresh after logout=$post_logout_me/$logout_refresh_status; third-family logout-all=$logout_all_status; refresh after logout-all=$all_refresh_status"
}

scenario_s4() {
  if [[ -z "${SMOKE_RECRUITER_TOKEN:-}" || -z "${SMOKE_CANDIDATE_TOKEN:-}" || -z "${SMOKE_ORG_ID:-}" || -z "${SMOKE_JOB_ID:-}" ]]; then
    not_run; evidence 'requires disposable recruiter/candidate tokens, SMOKE_ORG_ID, and SMOKE_JOB_ID'; return
  fi
  local recruiter candidate
  recruiter="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_JOB_ID/archive" '{}' "$SMOKE_RECRUITER_TOKEN" "" "X-Organization-Id: $SMOKE_ORG_ID")"
  candidate="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs" '' "$SMOKE_CANDIDATE_TOKEN" "" "X-Organization-Id: $SMOKE_ORG_ID")"
  if [[ "$recruiter" != 404 || ( "$candidate" != 404 && "$candidate" != 403 ) ]]; then fail; else not_run; fi
  evidence "Recruiter archive=$recruiter (expected 404); Candidate org jobs=$candidate (expected 404/403); role matrix only partially exercised"
}

scenario_s5() {
  if [[ -z "${SMOKE_ORG_A_ID:-}" || -z "${SMOKE_ORG_B_ID:-}" || -z "${SMOKE_ORG_B_TOKEN:-}" ]]; then
    not_run; evidence 'requires disposable Org A/B IDs and a member token scoped to Org B'; return
  fi
  local status
  status="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/jobs" '' "$SMOKE_ORG_B_TOKEN" "" "X-Organization-Id: $SMOKE_ORG_B_ID")"
  if [[ "$status" != 404 ]]; then fail; else not_run; fi
  evidence "Org B token + Org B header against Org A route=$status (expected uniform 404); full resource matrix not exercised"
}

scenario_s6() {
  if [[ -z "${SMOKE_RECRUITER_TOKEN:-}" || -z "${SMOKE_ORG_ID:-}" || -z "${SMOKE_JOB_ID:-}" || -z "${SMOKE_OTHER_JOB_ID:-}" ]]; then
    not_run; evidence 'requires disposable recruiter token, Org ID, Job A ID, and Job B/stage fixture IDs'; return
  fi
  local status
  status="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_OTHER_JOB_ID" '' "$SMOKE_RECRUITER_TOKEN" "" "X-Organization-Id: $SMOKE_ORG_ID")"
  if [[ "$status" != 404 ]]; then fail; else not_run; fi
  evidence "job ID under supplied organization route=$status (expected 404); ETag and conflict-of-interest cases need additional fixture IDs"
}

scenario_s7() {
  local bad missing method detail=0
  bad="$(request GET '/api/jobs?page=not-a-number')"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  missing="$(request GET '/api/jobs/00000000-0000-0000-0000-000000000001')"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  method="$(request DELETE /api/jobs '' "${SMOKE_CANDIDATE_TOKEN:-}")"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  if [[ "$bad" != 400 || "$missing" != 404 || ( "$method" != 405 && "$method" != 404 && "$method" != 401 ) || $detail != 0 ]]; then fail; else not_run; fi
  evidence "invalid query=$bad; missing resource=$missing; wrong method (DELETE /api/jobs)=$method; sensitive-pattern matches=$detail; remaining 412/413/controlled-exception cases not exercised"
}

scenario_s8() {
  local get preflight allow credentials
  get="$(request GET /api/jobs '' '' https://evil.example)"; allow="$(header_value Access-Control-Allow-Origin)"; credentials="$(header_value Access-Control-Allow-Credentials)"
  local get_blocked=0; [[ -z "$allow" && "$credentials" != true ]] && get_blocked=1
  preflight="$(request OPTIONS /api/jobs '' '' null 'Access-Control-Request-Method: POST')"; allow="$(header_value Access-Control-Allow-Origin)"; credentials="$(header_value Access-Control-Allow-Credentials)"
  if (( get_blocked )) && [[ -z "$allow" && "$credentials" != true ]]; then pass; else fail; fi
  evidence "evil Origin GET=$get; null Origin preflight=$preflight; allowed-origin header absent and credentials not true"
}

scenario_s9() {
  local status nosniff referrer csp hsts cache forwarded_host
  status="$(request GET /api/auth/me '' '' '' 'X-Forwarded-Host: attacker.invalid')"
  nosniff="$(header_value X-Content-Type-Options)"; referrer="$(header_value Referrer-Policy)"; csp="$(header_value Content-Security-Policy)"
  hsts="$(header_value Strict-Transport-Security)"; cache="$(header_value Cache-Control)"; forwarded_host="$(header_value Location)"
  local ok=1
  [[ "$nosniff" == nosniff && "$referrer" == no-referrer && "$csp" == *"default-src 'none'"* && "$status" == 401 && "$cache" == *no-store* ]] || ok=0
  if [[ "$BASE_URL" == https://* ]]; then [[ "$hsts" == *max-age=* ]] || ok=0; else hsts='NOT CHECKED (HTTP target)'; fi
  [[ "$forwarded_host" != *attacker.invalid* ]] || ok=0
  if (( ok )); then not_run; else fail; fi
  evidence "status=$status nosniff=$nosniff referrer=$referrer csp_present=$([[ -n "$csp" ]] && echo yes || echo no) HSTS=$hsts no-store=$cache forwarded-host-reflected=$([[ "$forwarded_host" == *attacker.invalid* ]] && echo yes || echo no); XFF/XFP proxy checks and SPA CSP host check require configured reverse-proxy HTTPS"
}

scenario_s10() {
  local i status last=000 retry='' body='{"email":"smoke-invalid@example.test","password":"not-a-real-password"}'
  for i in $(seq 1 11); do status="$(request POST /api/auth/login "$body")"; last="$status"; [[ "$status" == 429 ]] && break; done
  retry="$(header_value Retry-After)"
  if [[ "$last" == 429 && "$retry" =~ ^[0-9]+$ ]]; then pass; else fail; fi
  evidence "invalid login requests sent=$i; final status=$last; Retry-After=${retry:-absent}"
}

scenario_s11() {
  local paths=('/openapi/v1.json' '/swagger' '/swagger/index.html') path status failures=0
  for path in "${paths[@]}"; do status="$(request GET "$path")"; [[ "$status" == 404 || "$status" == 401 ]] || failures=$((failures + 1)); done
  if (( failures == 0 )); then pass; else fail; fi
  evidence "OpenAPI/Swagger paths checked=3; unexpected responses=$failures (each must be 404/401)"
}

scenario_s12() {
  if [[ -z "${SMOKE_WEB_URL:-}" ]]; then not_run; evidence 'requires SMOKE_WEB_URL and a browser session to verify served bundles, browser storage, and CSP console'; return; fi
  local status
  status="$("$CURL_CMD" --silent --show-error --max-time 12 --output "$(curl_path "$WORK_DIR/web")" --write-out '%{http_code}' "${SMOKE_WEB_URL%/}/" </dev/null 2>/dev/null || true)"
  if [[ "$status" != 200 ]]; then fail; evidence "SPA root HTTP status=$status"; return; fi
  local internal
  internal="$(python3 - "$WORK_DIR/web" <<'PY'
import re, sys
s = open(sys.argv[1], encoding="utf-8", errors="replace").read()
print("yes" if re.search(r"(?:localhost|127\.0\.0\.1|postgres(?:ql)?://|Host=)[^\s\"']*", s, re.I) else "no")
PY
)"
  if [[ "$internal" == no ]]; then not_run; evidence 'SPA root served without obvious internal endpoint; bundle scan, browser storage, and console CSP checks still require browser automation'; else fail; evidence 'SPA root contains a likely internal endpoint'; fi
}

scenario_s13() {
  not_run
  evidence 'requires a confirmed disposable candidate, clean scanner, disposable recruiter/second candidate, and upload fixture; no file was uploaded'
}

printf 'M11_PRODUCTION_SECURITY_SMOKE\nTarget: %s\nDate UTC: %s\n\n' "$BASE_URL" "$(date -u +%FT%TZ)" > "$REPORT"
printf '## Cenários\n\n| ID | Estado | Evidência |\n|---|---|---|\n' >> "$REPORT"
if ! "$CURL_CMD" --silent --show-error --max-time 4 --output "$(curl_path "$WORK_DIR/preflight")" "$BASE_URL/health/live" </dev/null 2>"$WORK_DIR/preflight-error"; then
  preflight_error="$(tr '\n' ' ' < "$WORK_DIR/preflight-error" | sed 's/[|]//g')"
  for id in S1 S2 S3 S4 S5 S6 S7 S8 S9 S10 S11 S12 S13; do
    printf '%s\tNOT RUN\tTarget preflight failed; no scenario request sent.\n' "$id" >> "$RESULTS"
    printf '%s NOT RUN  Target unreachable; no scenario request sent.\n' "$id"
  done
  python3 - "$RESULTS" "$REPORT" "$preflight_error" <<'PY'
import sys
rows = [line.rstrip("\n").split("\t", 2) for line in open(sys.argv[1], encoding="utf-8")]
with open(sys.argv[2], "a", encoding="utf-8") as out:
    for row in rows:
        out.write("| " + " | ".join(x.replace("|", "\\|") for x in row) + " |\n")
    out.write("\n## Totais\n\n- PASS: 0\n- FAIL: 0\n- NOT RUN: 13\n\n")
    out.write("Preflight: " + sys.argv[3].strip() + "\n")
PY
  printf '\nRelatório: %s\n' "$REPORT"
  exit 2
fi
scenario S1 'Rotas protegidas sem login' scenario_s1
scenario S2 'API anônima permitida' scenario_s2
scenario S3 'Login, confirmação, refresh e logout' scenario_s3
scenario S4 'RBAC' scenario_s4
scenario S5 'Isolamento cross-user/cross-tenant' scenario_s5
scenario S6 'IDs manipulados e conflitos' scenario_s6
scenario S7 'Erros sem detalhes sensíveis' scenario_s7
scenario S8 'CORS' scenario_s8
scenario S9 'Security headers, CSP, HSTS e proxy' scenario_s9
scenario S10 'Rate limiting' scenario_s10
scenario S11 'Swagger/OpenAPI desligado' scenario_s11
scenario S12 'Frontend bundle e armazenamento de tokens' scenario_s12
scenario S13 'Uploads: validação, scan e autorização' scenario_s13

python3 - "$RESULTS" "$REPORT" <<'PY'
import sys
rows = [line.rstrip("\n").split("\t", 2) for line in open(sys.argv[1], encoding="utf-8")]
with open(sys.argv[2], "a", encoding="utf-8") as out:
    for row in rows:
        out.write("| " + " | ".join(x.replace("|", "\\|").replace("\n", " ") for x in row) + " |\n")
    out.write("\n## Totais\n\n")
    for state in ("PASS", "FAIL", "NOT RUN"):
        out.write(f"- {state}: {sum(row[1] == state for row in rows)}\n")
    out.write("\nO relatório registra apenas status e evidência HTTP; não inclui tokens, senhas ou corpos completos.\n")
PY
printf '\nRelatório: %s\n' "$REPORT"
