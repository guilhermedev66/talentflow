M11_PRODUCTION_SECURITY_SMOKE
Target: http://127.0.0.1:5036
Date UTC: 2026-12-03T08:03:43Z

## Cenários

| ID | Estado | Evidência |
|---|---|---|
| S1 | PASS | 5 unauthenticated routes; expected 401 + no-store; mismatches=0 sensitive_body_matches=0 |
| S2 | PASS | public auth routes register/login/refresh/confirm/resend=400/401/401/400/202; jobs list/detail published/draft=200/200/404; unknown subroute=401; health=200 |
| S3 | NOT RUN | register/unconfirmed-login/login/refresh=201/401/200/200; replay old/rotated=401/401; logout=204 (me/refresh=401/401); logout-all=204 (refresh=401); real STARTTLS confirmation e-mail delivery NOT RUN against local plaintext Mailpit |
| S4 | PASS | Recruiter admin-only archive/members/invitations/audit=404/404/404/404 (positive jobs=200); Candidate jobs/members/analytics=404/404/404; Admin positive members=200 (PlatformAdmin seed forbidden in Staging) |
| S5 | PASS | Org B -> Org A jobs(hdrB/hdrA)/members/analytics/audit/job/app=404/404/404/404/404/404/404 (own Org B=200); Candidate B -> Candidate A resume(dl/del)/app=404/404/404 |
| S6 | PASS | cross-org job=404; missing/stale If-Match=428/412; self-application=409 (expected 409); cross-job stageId move=404 (expected 404) |
| S7 | PASS | 400/404/405/412/413=400/404/405/412/413; problem+json(400/404)=yes/yes; sensitive_matches=0 traceId_leaks=0 |
| S8 | PASS | evil Origin GET=200; null Origin preflight=204; allowed-origin header absent and credentials not true |
| S9 | NOT RUN | status=401 nosniff=nosniff referrer=no-referrer csp_strict=yes no-store=no-store HSTS=absent_over_http forged_xfp_ignored=yes forged_xfh_reflected=no; real HTTPS HSTS, ReverseProxy CIDR trust, and static SPA CSP host require deployed reverse proxy |
| S10 | PASS | invalid login requests sent=2; final status=429; Retry-After=60 |
| S11 | PASS | OpenAPI/Swagger paths checked=3; unexpected responses=0 (each must be 404/401) |
| S12 | NOT RUN | SPA index=200 bundles_scanned=1 referrer_meta=yes findings=none; live browser localStorage/sessionStorage and console CSP checks require browser automation |
| S13 | PASS | invalid=400 oversize=413; clean_pdf=201->Clean owner_dl=200(headers_ok=1) cross_user=404 recruiter_dl=200(headers_ok=1) cross_tenant=404; eicar_docx=201->Infected owner_quarantined_dl=404 |

## Totais

- PASS: 10
- FAIL: 0
- NOT RUN: 3

O relatório registra apenas status e evidência HTTP; não inclui tokens, senhas ou corpos completos.
