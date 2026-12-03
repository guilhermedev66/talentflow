M11_PRODUCTION_SECURITY_SMOKE
Target: http://127.0.0.1:5036
Date UTC: 2026-12-03T07:49:49Z

## Cenários

| ID | Estado | Evidência |
|---|---|---|
| S1 | PASS | 5 unauthenticated routes; expected 401 + no-store; mismatches=0 sensitive_body_matches=0 |
| S2 | PASS | public auth routes register/login/refresh/confirm/resend=400/401/401/400/202; jobs list/detail published/draft=200/200/404; unknown subroute=401; health=200 |
| S3 | NOT RUN | requires SMOKE_MAILPIT_URL to confirm the automatically created disposable account |
| S4 | NOT RUN | Recruiter archive=404 (expected 404); Candidate org jobs=404 (expected 404/403); role matrix only partially exercised |
| S5 | NOT RUN | Org B token + Org B header against Org A route=404 (expected uniform 404); full resource matrix not exercised |
| S6 | NOT RUN | job ID under supplied organization route=404 (expected 404); ETag and conflict-of-interest cases need additional fixture IDs |
| S7 | NOT RUN | invalid query=400; missing resource=404; wrong method (DELETE /api/jobs)=405; sensitive-pattern matches=0; remaining 412/413/controlled-exception cases not exercised |
| S8 | PASS | evil Origin GET=200; null Origin preflight=204; allowed-origin header absent and credentials not true |
| S9 | NOT RUN | status=401 nosniff=nosniff referrer=no-referrer csp_present=yes HSTS=NOT CHECKED (HTTP target) no-store=no-store forwarded-host-reflected=no; XFF/XFP proxy checks and SPA CSP host check require configured reverse-proxy HTTPS |
| S10 | PASS | invalid login requests sent=6; final status=429; Retry-After=60 |
| S11 | PASS | OpenAPI/Swagger paths checked=3; unexpected responses=0 (each must be 404/401) |
| S12 | NOT RUN | requires SMOKE_WEB_URL and a browser session to verify served bundles, browser storage, and CSP console |
| S13 | NOT RUN | requires a confirmed disposable candidate, clean scanner, disposable recruiter/second candidate, and upload fixture; no file was uploaded |

## Totais

- PASS: 5
- FAIL: 0
- NOT RUN: 8

O relatório registra apenas status e evidência HTTP; não inclui tokens, senhas ou corpos completos.
