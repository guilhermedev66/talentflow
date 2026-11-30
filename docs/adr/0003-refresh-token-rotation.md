# ADR 0003: strict refresh-token rotation

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

The M1 review identified a race in which two simultaneous refresh requests can consume one token. Issuing a successor before determining whether the old token was already consumed can leave an ambiguous session state. Refresh secrets also need revocation on reuse and immediate access-token revocation.

## Decision

Refresh tokens are random, opaque JSON body credentials; PostgreSQL stores only their SHA-256 hashes. Each token belongs to a family with one absolute 14-day expiry. Refresh runs in a database transaction, locks the presented token row with `SELECT ... FOR UPDATE`, then consumes it with an atomic update guarded by `UsedAt IS NULL`, `RevokedAt IS NULL`, and a future expiry. Only after successful consumption does it insert a successor in the same family.

The first request to consume a token may succeed. A request that later observes the same token as used or revoked is treated strictly as replay and revokes the entire family. Therefore, simultaneous refresh calls can invalidate the winning response's session; clients must implement single-flight refresh and may need to authenticate again after a collision. No grace window or idempotent replay response is provided.

Every authenticated request also checks that the account remains active, its Identity security stamp is unchanged, and the `sid` family has an unrevoked, unexpired refresh row. Refresh rows bind the family to the security stamp present at login. A password change therefore invalidates existing access and refresh credentials. Logout revokes the family; logout-all revokes every family for the account. This intentionally adds database lookups per authenticated request in M1.

## Consequences

- Concurrent refresh processing is serialized by PostgreSQL; at most one request consumes the old row.
- Reuse and collision handling favors revocation over preserving availability.
- Refresh credentials are sent in JSON rather than cookies to avoid ambient-cookie CSRF. Browser clients must account for JavaScript-accessible storage and XSS risk.
- Rate limiting is process-local and the deployment is single-instance until a shared limiter is added.
- Access-token signing key rotation with `kid` and an overlap period remains future work.
