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
  local method="$1" path="$2" body="${3:-}" auth="${4:-}" origin="${5:-}"
  shift 5 2>/dev/null || shift $#
  local hdr_arg body_arg
  hdr_arg="$(curl_path "$WORK_DIR/headers")"
  body_arg="$(curl_path "$WORK_DIR/body")"
  local args=(--silent --show-error --max-time 15 --request "$method" --dump-header "$hdr_arg" --output "$body_arg" --write-out '%{http_code}')
  [[ -z "$auth" ]] || args+=(--header "Authorization: Bearer $auth")
  [[ -z "$origin" ]] || args+=(--header "Origin: $origin")
  local extra
  for extra in "$@"; do
    [[ -z "$extra" ]] || args+=(--header "$extra")
  done
  if [[ -n "$body" ]]; then
    if [[ "$body" == @* ]]; then
      args+=(--header 'Content-Type: application/json' --data-binary "@$(curl_path "${body#@}")")
    else
      args+=(--header 'Content-Type: application/json' --data "$body")
    fi
  fi
  local status
  status="$("$CURL_CMD" "${args[@]}" "$BASE_URL$path" </dev/null 2>/dev/null)" || status=000
  printf '%s' "$status"
}

request_multipart() {
  local path="$1" file_path="$2" filename="$3" mime="$4" auth="${5:-}"
  local hdr_arg body_arg file_arg status
  hdr_arg="$(curl_path "$WORK_DIR/headers")"
  body_arg="$(curl_path "$WORK_DIR/body")"
  file_arg="$(curl_path "$file_path")"
  local args=(--silent --show-error --max-time 20 --request POST --dump-header "$hdr_arg" --output "$body_arg" --write-out '%{http_code}'
    --form "file=@${file_arg};filename=${filename};type=${mime}")
  [[ -z "$auth" ]] || args+=(--header "Authorization: Bearer $auth")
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

body_has_trace_id() {
  python3 - "$WORK_DIR/body" <<'PY'
import json, sys
try:
    data = json.load(open(sys.argv[1], encoding="utf-8"))
    raise SystemExit(0 if isinstance(data, dict) and "traceId" in data else 1)
except Exception:
    raise SystemExit(1)
PY
}

json_field() {
  local file="$1" field="$2"
  python3 - "$file" "$field" <<'PY'
import json, sys
try:
    cur = json.load(open(sys.argv[1], encoding="utf-8"))
    for part in sys.argv[2].split("."):
        cur = cur[part]
    print("" if cur is None else cur)
except Exception:
    print("")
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
  local mode='none'
  if [[ -n "${SMOKE_MAILPIT_URL:-}" ]]; then
    mode='mailpit'
  elif [[ -n "${SMOKE_S3_EMAIL:-}" && -n "${SMOKE_S3_PASSWORD:-}" ]]; then
    mode='seeded'
  else
    not_run; evidence 'requires SMOKE_MAILPIT_URL (with trusted STARTTLS SMTP in Staging) or SMOKE_S3_EMAIL/SMOKE_S3_PASSWORD'; return
  fi

  local unconfirmed_email unconfirmed_password register_status unconfirmed_login_status confirm_status='NOT_RUN'
  unconfirmed_email="smoke-$(python3 -c 'import secrets; print(secrets.token_hex(8))')@example.test"
  unconfirmed_password="$(python3 -c 'import secrets; print(secrets.token_urlsafe(24))')"
  python3 - "$WORK_DIR/register.json" "$unconfirmed_email" "$unconfirmed_password" 'M11 Disposable Smoke Account' <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": sys.argv[3], "displayName": sys.argv[4]}, open(sys.argv[1], "w"))
PY
  register_status="$(request POST /api/auth/register "@$WORK_DIR/register.json")"
  if [[ "$register_status" != 201 ]]; then
    fail; evidence "disposable registration status=$register_status (expected 201); no tokens recorded"; return
  fi

  python3 - "$WORK_DIR/unconfirmed-login.json" "$unconfirmed_email" "$unconfirmed_password" <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": sys.argv[3]}, open(sys.argv[1], "w"))
PY
  unconfirmed_login_status="$(request POST /api/auth/login "@$WORK_DIR/unconfirmed-login.json")"

  local login_email login_password
  if [[ "$mode" == mailpit ]]; then
    SMOKE_MAILPIT_URL="${SMOKE_MAILPIT_URL%/}"
    local token='' attempt mail_search mail_id message
    for attempt in $(seq 1 20); do
      mail_search="$("$CURL_CMD" --silent --show-error --max-time 5 --get --data-urlencode "query=to:$unconfirmed_email" "$SMOKE_MAILPIT_URL/api/v1/search" </dev/null 2>/dev/null || true)"
      mail_id="$(python3 - "$unconfirmed_email" "$mail_search" <<'PY'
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
    if [[ -z "$token" ]]; then
      fail; evidence "registration=201; unconfirmed-login=$unconfirmed_login_status; confirmation message/token not available from Mailpit after ${attempt}s"; return
    fi
    python3 - "$WORK_DIR/confirm.json" "$token" <<'PY'
import json, sys
json.dump({"token": sys.argv[2]}, open(sys.argv[1], "w"))
PY
    confirm_status="$(request POST /api/auth/confirm-email "@$WORK_DIR/confirm.json")"
    if [[ "$confirm_status" != 200 ]]; then
      fail; evidence "registration=201; unconfirmed-login=$unconfirmed_login_status; confirmation status=$confirm_status (expected 200)"; return
    fi
    login_email="$unconfirmed_email"
    login_password="$unconfirmed_password"
  else
    login_email="$SMOKE_S3_EMAIL"
    login_password="$SMOKE_S3_PASSWORD"
  fi

  python3 - "$WORK_DIR/login.json" "$login_email" "$login_password" <<'PY'
import json, sys
json.dump({"email": sys.argv[2], "password": sys.argv[3]}, open(sys.argv[1], "w"))
PY
  local login_status first_access first_refresh refresh_status rotated_access rotated_refresh reuse_status rotated_reuse_status
  local second_login_status second_access second_refresh logout_status post_logout_me logout_refresh_status
  local third_login_status third_access third_refresh logout_all_status all_refresh_status

  login_status="$(request POST /api/auth/login "@$WORK_DIR/login.json")"
  if [[ "$login_status" != 200 ]]; then
    fail; evidence "registration=$register_status; unconfirmed-login=$unconfirmed_login_status; confirmation=$confirm_status; login=$login_status (expected 200)"; return
  fi
  first_access="$(json_field "$WORK_DIR/body" tokens.accessToken)"
  first_refresh="$(json_field "$WORK_DIR/body" tokens.refreshToken)"
  if [[ -z "$first_access" || -z "$first_refresh" ]]; then fail; evidence 'login returned no token pair'; return; fi

  python3 - "$WORK_DIR/refresh.json" "$first_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  refresh_status="$(request POST /api/auth/refresh "@$WORK_DIR/refresh.json")"
  if [[ "$refresh_status" != 200 ]]; then
    fail; evidence "login=200; refresh=$refresh_status (expected 200)"; return
  fi
  rotated_access="$(json_field "$WORK_DIR/body" tokens.accessToken)"
  rotated_refresh="$(json_field "$WORK_DIR/body" tokens.refreshToken)"
  reuse_status="$(request POST /api/auth/refresh "@$WORK_DIR/refresh.json")"
  python3 - "$WORK_DIR/refresh-rotated.json" "$rotated_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  rotated_reuse_status="$(request POST /api/auth/refresh "@$WORK_DIR/refresh-rotated.json")"

  # Fresh session family for logout (replay above revoked the first family).
  second_login_status="$(request POST /api/auth/login "@$WORK_DIR/login.json")"
  second_access="$(json_field "$WORK_DIR/body" tokens.accessToken)"
  second_refresh="$(json_field "$WORK_DIR/body" tokens.refreshToken)"
  python3 - "$WORK_DIR/logout.json" "$second_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  logout_status="$(request POST /api/auth/logout "@$WORK_DIR/logout.json" "$second_access")"
  post_logout_me="$(request GET /api/auth/me '' "$second_access")"
  logout_refresh_status="$(request POST /api/auth/refresh "@$WORK_DIR/logout.json")"

  # Third session family for logout-all.
  third_login_status="$(request POST /api/auth/login "@$WORK_DIR/login.json")"
  third_access="$(json_field "$WORK_DIR/body" tokens.accessToken)"
  third_refresh="$(json_field "$WORK_DIR/body" tokens.refreshToken)"
  logout_all_status="$(request POST /api/auth/logout-all '' "$third_access")"
  python3 - "$WORK_DIR/third-refresh.json" "$third_refresh" <<'PY'
import json, sys
json.dump({"refreshToken": sys.argv[2]}, open(sys.argv[1], "w"))
PY
  all_refresh_status="$(request POST /api/auth/refresh "@$WORK_DIR/third-refresh.json")"

  if [[ "$unconfirmed_login_status" == 401 && "$reuse_status" == 401 && "$rotated_reuse_status" == 401 \
     && "$second_login_status" == 200 && "$logout_status" == 204 && "$post_logout_me" == 401 && "$logout_refresh_status" == 401 \
     && "$third_login_status" == 200 && "$logout_all_status" == 204 && "$all_refresh_status" == 401 ]]; then
    if [[ "$mode" == mailpit ]]; then
      pass
    else
      not_run
    fi
  else
    fail
  fi
  if [[ "$mode" == mailpit ]]; then
    evidence "register/unconfirmed-login/confirm/login/refresh=$register_status/$unconfirmed_login_status/$confirm_status/$login_status/$refresh_status; replay old/rotated=$reuse_status/$rotated_reuse_status; logout=$logout_status (me/refresh=$post_logout_me/$logout_refresh_status); logout-all=$logout_all_status (refresh=$all_refresh_status)"
  else
    evidence "register/unconfirmed-login/login/refresh=$register_status/$unconfirmed_login_status/$login_status/$refresh_status; replay old/rotated=$reuse_status/$rotated_reuse_status; logout=$logout_status (me/refresh=$post_logout_me/$logout_refresh_status); logout-all=$logout_all_status (refresh=$all_refresh_status); real STARTTLS confirmation e-mail delivery NOT RUN against local plaintext Mailpit"
  fi
}

scenario_s4() {
  if [[ -z "${SMOKE_RECRUITER_TOKEN:-}" || -z "${SMOKE_CANDIDATE_TOKEN:-}" || -z "${SMOKE_ORG_ID:-}" || -z "${SMOKE_JOB_ID:-}" ]]; then
    not_run; evidence 'requires disposable recruiter/candidate tokens, SMOKE_ORG_ID, and SMOKE_JOB_ID'; return
  fi
  local hdr="X-Organization-Id: $SMOKE_ORG_ID"
  local rec_archive rec_members rec_invites rec_audit rec_jobs_ok
  rec_archive="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_JOB_ID/archive" '{}' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"
  rec_members="$(request GET "/api/organizations/$SMOKE_ORG_ID/members" '' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"
  rec_invites="$(request GET "/api/organizations/$SMOKE_ORG_ID/invitations" '' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"
  rec_audit="$(request GET "/api/organizations/$SMOKE_ORG_ID/audit-events" '' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"
  rec_jobs_ok="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs" '' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"

  local cand_jobs cand_members cand_analytics
  cand_jobs="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs" '' "$SMOKE_CANDIDATE_TOKEN" '' "$hdr")"
  cand_members="$(request GET "/api/organizations/$SMOKE_ORG_ID/members" '' "$SMOKE_CANDIDATE_TOKEN" '' "$hdr")"
  cand_analytics="$(request GET "/api/organizations/$SMOKE_ORG_ID/analytics/overview?period=30d" '' "$SMOKE_CANDIDATE_TOKEN" '' "$hdr")"

  local admin_members_ok='SKIP'
  if [[ -n "${SMOKE_ADMIN_TOKEN:-}" ]]; then
    admin_members_ok="$(request GET "/api/organizations/$SMOKE_ORG_ID/members" '' "$SMOKE_ADMIN_TOKEN" '' "$hdr")"
  fi

  local ok=1
  [[ "$rec_archive" == 404 && "$rec_members" == 404 && "$rec_invites" == 404 && "$rec_audit" == 404 && "$rec_jobs_ok" == 200 ]] || ok=0
  [[ ( "$cand_jobs" == 404 || "$cand_jobs" == 403 ) && ( "$cand_members" == 404 || "$cand_members" == 403 ) && ( "$cand_analytics" == 404 || "$cand_analytics" == 403 ) ]] || ok=0
  if [[ "$admin_members_ok" != SKIP && "$admin_members_ok" != 200 ]]; then ok=0; fi

  if (( ! ok )); then
    fail
  elif [[ "$admin_members_ok" == 200 ]]; then
    pass
  else
    not_run
  fi
  evidence "Recruiter admin-only archive/members/invitations/audit=$rec_archive/$rec_members/$rec_invites/$rec_audit (positive jobs=$rec_jobs_ok); Candidate jobs/members/analytics=$cand_jobs/$cand_members/$cand_analytics; Admin positive members=$admin_members_ok (PlatformAdmin seed forbidden in Staging)"
}

scenario_s5() {
  if [[ -z "${SMOKE_ORG_A_ID:-}" || -z "${SMOKE_ORG_B_ID:-}" || -z "${SMOKE_ORG_B_TOKEN:-}" ]]; then
    not_run; evidence 'requires disposable Org A/B IDs and a member token scoped to Org B'; return
  fi
  local hdr_b="X-Organization-Id: $SMOKE_ORG_B_ID"
  local hdr_a="X-Organization-Id: $SMOKE_ORG_A_ID"
  local ct_jobs_b ct_jobs_a ct_members ct_analytics ct_audit ct_own_ok
  ct_jobs_b="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/jobs" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
  ct_jobs_a="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/jobs" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_a")"
  ct_members="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/members" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
  ct_analytics="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/analytics/overview?period=30d" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
  ct_audit="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/audit-events" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
  ct_own_ok="$(request GET "/api/organizations/$SMOKE_ORG_B_ID/jobs" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"

  local ok=1 full_cross_user=0
  [[ "$ct_jobs_b" == 404 && "$ct_jobs_a" == 404 && "$ct_members" == 404 && "$ct_analytics" == 404 && "$ct_audit" == 404 && "$ct_own_ok" == 200 ]] || ok=0

  local ct_job='SKIP' ct_app='SKIP' cu_res_dl='SKIP' cu_res_del='SKIP' cu_app='SKIP'
  if [[ -n "${SMOKE_JOB_ID:-}" ]]; then
    ct_job="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/jobs/$SMOKE_JOB_ID" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
    [[ "$ct_job" == 404 ]] || ok=0
  fi
  if [[ -n "${SMOKE_JOB_ID:-}" && -n "${SMOKE_APPLICATION_ID:-}" ]]; then
    ct_app="$(request GET "/api/organizations/$SMOKE_ORG_A_ID/jobs/$SMOKE_JOB_ID/applications/$SMOKE_APPLICATION_ID" '' "$SMOKE_ORG_B_TOKEN" '' "$hdr_b")"
    [[ "$ct_app" == 404 ]] || ok=0
  fi

  local cand_b_token="${SMOKE_CANDIDATE_B_TOKEN:-$SMOKE_ORG_B_TOKEN}"
  if [[ -n "${SMOKE_RESUME_ID:-}" && -n "${SMOKE_APPLICATION_ID:-}" ]]; then
    full_cross_user=1
    cu_res_dl="$(request GET "/api/candidates/me/resumes/$SMOKE_RESUME_ID/download" '' "$cand_b_token")"
    cu_res_del="$(request DELETE "/api/candidates/me/resumes/$SMOKE_RESUME_ID" '' "$cand_b_token")"
    cu_app="$(request GET "/api/candidates/me/applications/$SMOKE_APPLICATION_ID" '' "$cand_b_token")"
    [[ "$cu_res_dl" == 404 && "$cu_res_del" == 404 && "$cu_app" == 404 ]] || ok=0
  fi

  if (( ! ok )); then
    fail
  elif (( full_cross_user )); then
    pass
  else
    not_run
  fi
  evidence "Org B -> Org A jobs(hdrB/hdrA)/members/analytics/audit/job/app=$ct_jobs_b/$ct_jobs_a/$ct_members/$ct_analytics/$ct_audit/$ct_job/$ct_app (own Org B=$ct_own_ok); Candidate B -> Candidate A resume(dl/del)/app=$cu_res_dl/$cu_res_del/$cu_app"
}

scenario_s6() {
  if [[ -z "${SMOKE_RECRUITER_TOKEN:-}" || -z "${SMOKE_ORG_ID:-}" || -z "${SMOKE_JOB_ID:-}" || -z "${SMOKE_OTHER_JOB_ID:-}" ]]; then
    not_run; evidence 'requires disposable recruiter token, Org ID, Job A ID, and Job B/stage fixture IDs'; return
  fi
  local hdr="X-Organization-Id: $SMOKE_ORG_ID"
  local cross_job missing_etag='SKIP' stale_etag='SKIP' self_apply='SKIP' cross_stage='SKIP'
  local ok=1 full=1

  cross_job="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_OTHER_JOB_ID" '' "$SMOKE_RECRUITER_TOKEN" '' "$hdr")"
  [[ "$cross_job" == 404 ]] || ok=0

  if [[ -n "${SMOKE_ADMIN_TOKEN:-}" && -n "${SMOKE_DRAFT_JOB_ID:-}" ]]; then
    missing_etag="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_DRAFT_JOB_ID/publish" '{"reason":null}' "$SMOKE_ADMIN_TOKEN" '' "$hdr")"
    stale_etag="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_DRAFT_JOB_ID/publish" '{"reason":null}' "$SMOKE_ADMIN_TOKEN" '' "$hdr" 'If-Match: "999999"')"
    [[ "$missing_etag" == 428 && "$stale_etag" == 412 ]] || ok=0
  else
    full=0
  fi

  if [[ -n "${SMOKE_PUBLISHED_JOB_ID:-}" ]]; then
    local idem
    idem="$(python3 -c 'import uuid; print(uuid.uuid4())')"
    self_apply="$(request POST "/api/jobs/$SMOKE_PUBLISHED_JOB_ID/applications" '{"coverLetter":"smoke self-apply","shareContact":false,"shareProfileDetails":false}' "$SMOKE_RECRUITER_TOKEN" '' "Idempotency-Key: $idem")"
    [[ "$self_apply" == 409 ]] || ok=0
  else
    full=0
  fi

  if [[ -n "${SMOKE_APPLICATION_ID:-}" && -n "${SMOKE_OTHER_STAGE_ID:-}" && -n "${SMOKE_APPLICATION_ETAG:-}" ]]; then
    cross_stage="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_JOB_ID/applications/$SMOKE_APPLICATION_ID/move" "{\"targetStageId\":\"$SMOKE_OTHER_STAGE_ID\",\"reasonCode\":\"FastTrack\",\"note\":null}" "$SMOKE_RECRUITER_TOKEN" '' "$hdr" "If-Match: $SMOKE_APPLICATION_ETAG")"
    [[ "$cross_stage" == 404 ]] || ok=0
  else
    full=0
  fi

  if (( ! ok )); then
    fail
  elif (( full )); then
    pass
  else
    not_run
  fi
  evidence "cross-org job=$cross_job; missing/stale If-Match=$missing_etag/$stale_etag; self-application=$self_apply (expected 409); cross-job stageId move=$cross_stage (expected 404)"
}

scenario_s7() {
  local bad missing method precond='SKIP' too_large detail=0 traces=0 ct_bad ct_missing
  bad="$(request GET '/api/jobs?page=not-a-number')"
  ct_bad="$(header_value Content-Type)"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  body_has_trace_id && traces=$((traces + 1)) || true

  missing="$(request GET '/api/jobs/00000000-0000-0000-0000-000000000001')"
  ct_missing="$(header_value Content-Type)"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  body_has_trace_id && traces=$((traces + 1)) || true

  method="$(request DELETE /api/jobs '' "${SMOKE_CANDIDATE_TOKEN:-}")"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  body_has_trace_id && traces=$((traces + 1)) || true

  local full=1
  if [[ -n "${SMOKE_ADMIN_TOKEN:-}" && -n "${SMOKE_ORG_ID:-}" && -n "${SMOKE_DRAFT_JOB_ID:-}" ]]; then
    precond="$(request POST "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_DRAFT_JOB_ID/publish" '{"reason":null}' "$SMOKE_ADMIN_TOKEN" '' "X-Organization-Id: $SMOKE_ORG_ID" 'If-Match: "999999"')"
    body_has_sensitive_detail && detail=$((detail + 1)) || true
    body_has_trace_id && traces=$((traces + 1)) || true
  else
    full=0
  fi

  # Exceed confirm-email's 4096-byte BodyLimit to trigger HTTP 413 cleanly.
  python3 - "$WORK_DIR/oversize-confirm.json" <<'PY'
import json, sys
json.dump({"token": "a" * 5000}, open(sys.argv[1], "w"))
PY
  too_large="$(request POST /api/auth/confirm-email "@$WORK_DIR/oversize-confirm.json")"
  body_has_sensitive_detail && detail=$((detail + 1)) || true
  body_has_trace_id && traces=$((traces + 1)) || true

  local ok=1
  [[ "$bad" == 400 && "$missing" == 404 && ( "$method" == 405 || "$method" == 404 || "$method" == 401 ) && "$too_large" == 413 ]] || ok=0
  [[ "$ct_bad" == *problem+json* && "$ct_missing" == *problem+json* ]] || ok=0
  if [[ "$precond" != SKIP && "$precond" != 412 ]]; then ok=0; fi
  (( detail == 0 && traces == 0 )) || ok=0

  if (( ! ok )); then
    fail
  elif (( full )); then
    pass
  else
    not_run
  fi
  evidence "400/404/405/412/413=$bad/$missing/$method/$precond/$too_large; problem+json(400/404)=$([[ "$ct_bad" == *problem+json* ]] && echo yes || echo no)/$([[ "$ct_missing" == *problem+json* ]] && echo yes || echo no); sensitive_matches=$detail traceId_leaks=$traces"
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
  status="$(request GET /api/auth/me '' '' '' 'X-Forwarded-Host: attacker.invalid' 'X-Forwarded-Proto: https' 'X-Forwarded-For: 203.0.113.99')"
  nosniff="$(header_value X-Content-Type-Options)"; referrer="$(header_value Referrer-Policy)"; csp="$(header_value Content-Security-Policy)"
  hsts="$(header_value Strict-Transport-Security)"; cache="$(header_value Cache-Control)"; forwarded_host="$(header_value Location)"
  local ok=1 forged_proto_ignored='yes'
  [[ "$nosniff" == nosniff && "$referrer" == no-referrer && "$csp" == *"default-src 'none'"* && "$csp" == *"frame-ancestors 'none'"* && "$status" == 401 && "$cache" == *no-store* ]] || ok=0
  if [[ "$BASE_URL" == https://* ]]; then
    [[ "$hsts" == *max-age=* ]] || ok=0
  else
    # Under Proxy:Mode=Direct over HTTP, forged X-Forwarded-Proto: https MUST NOT make IsHttps=true or emit HSTS.
    if [[ -n "$hsts" ]]; then ok=0; forged_proto_ignored='no'; fi
    hsts='absent_over_http'
  fi
  [[ "$forwarded_host" != *attacker.invalid* ]] || ok=0
  if (( ok )); then not_run; else fail; fi
  evidence "status=$status nosniff=$nosniff referrer=$referrer csp_strict=$([[ "$csp" == *"default-src 'none'"* && "$csp" == *"frame-ancestors 'none'"* ]] && echo yes || echo no) no-store=$cache HSTS=$hsts forged_xfp_ignored=$forged_proto_ignored forged_xfh_reflected=$([[ "$forwarded_host" == *attacker.invalid* ]] && echo yes || echo no); real HTTPS HSTS, ReverseProxy CIDR trust, and static SPA CSP host require deployed reverse proxy"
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
  local web_base="${SMOKE_WEB_URL%/}" status
  status="$("$CURL_CMD" --silent --show-error --max-time 12 --output "$(curl_path "$WORK_DIR/web-index.html")" --write-out '%{http_code}' "$web_base/" </dev/null 2>/dev/null || true)"
  if [[ "$status" != 200 ]]; then fail; evidence "SPA root HTTP status=$status"; return; fi

  # Extract referenced JS scripts and fetch them from SMOKE_WEB_URL.
  local script_list="$WORK_DIR/web-scripts.txt"
  python3 - "$WORK_DIR/web-index.html" "$script_list" <<'PY'
import re, sys
html = open(sys.argv[1], encoding="utf-8", errors="replace").read()
scripts = re.findall(r'<script[^>]+src="([^"]+\.js)"', html, re.I)
with open(sys.argv[2], "w", encoding="utf-8") as out:
    for s in scripts:
        out.write(s + "\n")
PY
  local js_count=0 fetch_fail=0 script_src
  mkdir -p "$WORK_DIR/bundles"
  while IFS= read -r script_src; do
    [[ -n "$script_src" ]] || continue
    js_count=$((js_count + 1))
    local rel="${script_src#/}"
    local bstatus
    bstatus="$("$CURL_CMD" --silent --show-error --max-time 12 --output "$(curl_path "$WORK_DIR/bundles/bundle-${js_count}.js")" --write-out '%{http_code}' "$web_base/$rel" </dev/null 2>/dev/null || true)"
    [[ "$bstatus" == 200 ]] || fetch_fail=$((fetch_fail + 1))
  done < "$script_list"

  local scan_result
  scan_result="$(python3 - "$WORK_DIR/web-index.html" "$WORK_DIR/bundles" <<'PY'
import glob, os, re, sys
html = open(sys.argv[1], encoding="utf-8", errors="replace").read()
has_referrer = bool(re.search(r'<meta[^>]+name=["\']referrer["\'][^>]+content=["\']no-referrer["\']', html, re.I))
patterns = [
    ("internal_endpoint", r"(?:https?://(?:localhost|127\.0\.0\.1)|postgres(?:ql)?://|Host=127\.0\.0\.1)"),
    ("secret_config", r"(?:Jwt:SigningKey|Storage:Encryption:Key|E2E_POSTGRES_PASSWORD)"),
    ("token_web_storage", r"(?:localStorage|sessionStorage)\.setItem\([^)]*(?:token|refresh|jwt)"),
    ("unsafe_sanitize", r"bypassSecurityTrust(?:Html|Script|Style|Url|ResourceUrl)"),
]
hits = []
files = [sys.argv[1]] + sorted(glob.glob(os.path.join(sys.argv[2], "*.js")))
for path in files:
    content = open(path, encoding="utf-8", errors="replace").read()
    for name, rx in patterns:
        if re.search(rx, content, re.I):
            hits.append(name)
print(("ok" if (has_referrer and not hits) else "bad") + "|" + ("yes" if has_referrer else "no") + "|" + ",".join(sorted(set(hits))))
PY
)"
  local verdict="${scan_result%%|*}"
  local rest="${scan_result#*|}"
  local ref_meta="${rest%%|*}"
  local hits="${rest#*|}"
  if (( fetch_fail > 0 )) || [[ "$verdict" != ok ]]; then
    fail
    evidence "SPA index=200 bundles=$js_count fetch_failures=$fetch_fail referrer_meta=$ref_meta findings=${hits:-none}"
  else
    not_run
    evidence "SPA index=200 bundles_scanned=$js_count referrer_meta=$ref_meta findings=none; live browser localStorage/sessionStorage and console CSP checks require browser automation"
  fi
}

scenario_s13() {
  if [[ -z "${SMOKE_CANDIDATE_TOKEN:-}" ]]; then
    not_run; evidence 'requires a confirmed disposable candidate (SMOKE_CANDIDATE_TOKEN) with profile, optional ClamAV daemon, and recruiter/second-candidate fixtures'; return
  fi

  local invalid_file="$WORK_DIR/invalid.pdf"
  printf 'This is plain text pretending to be a PDF.\n' > "$invalid_file"
  local invalid_status
  invalid_status="$(request_multipart /api/candidates/me/resumes "$invalid_file" 'fake.pdf' 'application/pdf' "$SMOKE_CANDIDATE_TOKEN")"

  local oversize_file="$WORK_DIR/oversize.pdf"
  python3 - "$oversize_file" <<'PY'
import sys
with open(sys.argv[1], "wb") as out:
    out.write(b"%PDF-1.4\n")
    out.write(b"%" + b"A" * (5 * 1024 * 1024 + 100 * 1024) + b"\n%%EOF\n")
PY
  local oversize_status
  oversize_status="$(request_multipart /api/candidates/me/resumes "$oversize_file" 'oversize.pdf' 'application/pdf' "$SMOKE_CANDIDATE_TOKEN")"
  rm -f -- "$oversize_file"

  local clean_file="$WORK_DIR/clean.pdf"
  printf '%%PDF-1.4\n%% TalentFlow M11 smoke clean PDF\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%%%EOF\n' > "$clean_file"
  local clean_upload_status clean_resume_id clean_initial_scan
  clean_upload_status="$(request_multipart /api/candidates/me/resumes "$clean_file" 'smoke-clean.pdf' 'application/pdf' "$SMOKE_CANDIDATE_TOKEN")"
  clean_resume_id="$(json_field "$WORK_DIR/body" id)"
  clean_initial_scan="$(json_field "$WORK_DIR/body" scanStatus)"

  local ok=1
  [[ "$invalid_status" == 400 && "$oversize_status" == 413 && "$clean_upload_status" == 201 && -n "$clean_resume_id" ]] || ok=0

  local cand_b_token="${SMOKE_CANDIDATE_B_TOKEN:-${SMOKE_ORG_B_TOKEN:-}}"
  local cu_dl='SKIP'
  if [[ -n "$cand_b_token" && -n "$clean_resume_id" ]]; then
    cu_dl="$(request GET "/api/candidates/me/resumes/$clean_resume_id/download" '' "$cand_b_token")"
    [[ "$cu_dl" == 404 ]] || ok=0
  fi

  if [[ "${SMOKE_CLAMAV_READY:-0}" != 1 ]]; then
    if (( ! ok )); then fail; else not_run; fi
    evidence "invalid_pdf=$invalid_status oversize=$oversize_status clean_upload=$clean_upload_status(initial=$clean_initial_scan) cross_user_dl=$cu_dl; real ClamAV daemon unavailable (Clean/Infected EICAR scan and recruiter clean-only download NOT RUN)"
    return
  fi

  # Poll until real ClamAV marks the clean PDF as Clean.
  local clean_final_scan='' attempt
  for attempt in $(seq 1 35); do
    local list_status
    list_status="$(request GET /api/candidates/me/resumes '' "$SMOKE_CANDIDATE_TOKEN")"
    if [[ "$list_status" == 200 ]]; then
      clean_final_scan="$(python3 - "$WORK_DIR/body" "$clean_resume_id" <<'PY'
import json, sys
for row in json.load(open(sys.argv[1], encoding="utf-8")):
    if row.get("id") == sys.argv[2]:
        print(row.get("scanStatus", ""))
        break
PY
)"
      [[ "$clean_final_scan" == Clean || "$clean_final_scan" == Infected ]] && break
    fi
    sleep 1
  done
  [[ "$clean_final_scan" == Clean ]] || ok=0

  # Owner download security headers.
  local owner_dl disp nosniff csp cache owner_hdr_ok=0
  owner_dl="$(request GET "/api/candidates/me/resumes/$clean_resume_id/download" '' "$SMOKE_CANDIDATE_TOKEN")"
  disp="$(header_value Content-Disposition)"; nosniff="$(header_value X-Content-Type-Options)"
  csp="$(header_value Content-Security-Policy)"; cache="$(header_value Cache-Control)"
  [[ "$owner_dl" == 200 && "$disp" == *attachment* && "$nosniff" == nosniff && "$csp" == *sandbox* && "$cache" == *no-store* ]] && owner_hdr_ok=1
  (( owner_hdr_ok == 1 )) || ok=0

  # Recruiter download on application (Clean only) + cross-tenant Org B denial.
  local rec_dl='SKIP' rec_hdr_ok=1 org_b_dl='SKIP'
  if [[ -n "${SMOKE_RECRUITER_TOKEN:-}" && -n "${SMOKE_ORG_ID:-}" && -n "${SMOKE_JOB_ID:-}" && -n "${SMOKE_APPLICATION_ID:-}" ]]; then
    rec_dl="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_JOB_ID/applications/$SMOKE_APPLICATION_ID/resume" '' "$SMOKE_RECRUITER_TOKEN" '' "X-Organization-Id: $SMOKE_ORG_ID")"
    disp="$(header_value Content-Disposition)"; nosniff="$(header_value X-Content-Type-Options)"
    csp="$(header_value Content-Security-Policy)"; cache="$(header_value Cache-Control)"
    if [[ "$rec_dl" != 200 || "$disp" != *attachment* || "$nosniff" != nosniff || "$csp" != *sandbox* || "$cache" != *no-store* ]]; then
      rec_hdr_ok=0; ok=0
    fi
    if [[ -n "${SMOKE_ORG_B_TOKEN:-}" && -n "${SMOKE_ORG_B_ID:-}" ]]; then
      org_b_dl="$(request GET "/api/organizations/$SMOKE_ORG_ID/jobs/$SMOKE_JOB_ID/applications/$SMOKE_APPLICATION_ID/resume" '' "$SMOKE_ORG_B_TOKEN" '' "X-Organization-Id: $SMOKE_ORG_B_ID")"
      [[ "$org_b_dl" == 404 ]] || ok=0
    fi
  fi

  # Runtime-assembled EICAR inside a valid minimal DOCX (never stored literally on disk).
  local eicar_docx="$WORK_DIR/eicar-test.docx"
  python3 - "$eicar_docx" <<'PY'
import sys, zipfile
eicar = "".join([
    "X5O!P%@AP", "[4\\PZX54", "(P^)7CC)", "7}$EICAR",
    "-STANDARD-", "ANTIVIRUS-", "TEST-FILE!", "$H+H*",
]).encode("ascii")
content_types = (
    '<?xml version="1.0" encoding="UTF-8"?>'
    '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
    '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>'
    '</Types>'
).encode("utf-8")
doc_xml = b'<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body/></w:document>'
with zipfile.ZipFile(sys.argv[1], "w", compression=zipfile.ZIP_DEFLATED) as zf:
    zf.writestr("[Content_Types].xml", content_types)
    zf.writestr("word/document.xml", doc_xml)
    zf.writestr("word/eicar.txt", eicar)
PY
  local eicar_upload_status eicar_resume_id eicar_final_scan='' eicar_owner_dl='SKIP'
  eicar_upload_status="$(request_multipart /api/candidates/me/resumes "$eicar_docx" 'smoke-eicar.docx' 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' "$SMOKE_CANDIDATE_TOKEN")"
  rm -f -- "$eicar_docx"
  eicar_resume_id="$(json_field "$WORK_DIR/body" id)"
  [[ "$eicar_upload_status" == 201 && -n "$eicar_resume_id" ]] || ok=0

  if [[ -n "$eicar_resume_id" ]]; then
    for attempt in $(seq 1 35); do
      local list_status
      list_status="$(request GET /api/candidates/me/resumes '' "$SMOKE_CANDIDATE_TOKEN")"
      if [[ "$list_status" == 200 ]]; then
        eicar_final_scan="$(python3 - "$WORK_DIR/body" "$eicar_resume_id" <<'PY'
import json, sys
for row in json.load(open(sys.argv[1], encoding="utf-8")):
    if row.get("id") == sys.argv[2]:
        print(row.get("scanStatus", ""))
        break
PY
)"
        [[ "$eicar_final_scan" == Infected || "$eicar_final_scan" == Clean ]] && break
      fi
      sleep 1
    done
    [[ "$eicar_final_scan" == Infected ]] || ok=0
    eicar_owner_dl="$(request GET "/api/candidates/me/resumes/$eicar_resume_id/download" '' "$SMOKE_CANDIDATE_TOKEN")"
    [[ "$eicar_owner_dl" == 404 ]] || ok=0
  fi

  if (( ok )); then pass; else fail; fi
  evidence "invalid=$invalid_status oversize=$oversize_status; clean_pdf=$clean_upload_status->$clean_final_scan owner_dl=$owner_dl(headers_ok=$owner_hdr_ok) cross_user=$cu_dl recruiter_dl=$rec_dl(headers_ok=$rec_hdr_ok) cross_tenant=$org_b_dl; eicar_docx=$eicar_upload_status->$eicar_final_scan owner_quarantined_dl=$eicar_owner_dl"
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
